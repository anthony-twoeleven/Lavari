using BenchmarkDotNet.Attributes;
using Lavari.Application.Abstractions;
using Lavari.Application.Security;
using Lavari.Contracts.Business;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Caching;
using Lavari.Infrastructure.Integrations;
using Lavari.Infrastructure.Locking;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Lavari.Infrastructure.Scheduling;
using Lavari.Infrastructure.Security;
using Lavari.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Lavari.Benchmarks;

[MemoryDiagnoser]
public class SupplierCaptureBenchmarks
{
    private SqliteConnection _connection = null!;
    private LavariDbContext _db = null!;
    private IntegrationService _service = null!;
    private SupplierCaptureRequest _request = null!;

    [Params(1000, 16000)]
    public int TextLength { get; set; }

    [IterationSetup]
    public void Setup()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var actor = new BenchmarkActor();
        var time = TimeProvider.System;
        var ids = new TimeOrderedIdGenerator(time);
        _db = new LavariDbContext(new DbContextOptionsBuilder<LavariDbContext>()
            .UseSqlite(_connection).Options, time, actor, ids);
        _db.Database.EnsureCreated();

        var client = new ClientEntity { Id = Guid.NewGuid(), Name = "Synthetic client" };
        var group = new JobGroupEntity { Id = Guid.NewGuid(), ClientId = client.Id, Client = client, Name = "Synthetic group" };
        var job = new JobEntity { Id = Guid.NewGuid(), ClientId = client.Id, Client = client, JobGroupId = group.Id, JobGroup = group, Name = "Synthetic job" };
        _db.AddRange(client, group, job);
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        var permissions = new PermissionEvaluator(actor);
        var notifier = new NullRealtimeNotifier();
        var editLocks = new EditLockService(_db, actor, permissions, time, ids, notifier);
        var cache = new AppCacheService(Options.Create(new AppCacheOptions()), time);
        var scheduler = new NullBackgroundJobScheduler(time);
        var products = new ProductAndLineItemService(
            _db, actor, permissions, editLocks, cache, time, ids, scheduler,
            NullLogger<ProductAndLineItemService>.Instance);
        var aiAuthorization = new SupplierAiAuthorization(_db, new AuthService(_db, new Pbkdf2PasswordHasher()));
        var spendReservations = new SupplierAiSpendReservations(
            _db, actor, permissions, aiAuthorization, time, ids);
        _service = new IntegrationService(
            _db, actor, permissions, Options.Create(new LavariIntegrationsOptions()), ids,
            products, aiAuthorization, spendReservations, new BenchmarkActorScope(),
            new ServiceCollection().BuildServiceProvider(), time, scheduler, NullLogger<IntegrationService>.Instance);
        _request = new SupplierCaptureRequest
        {
            ClientId = client.Id,
            JobId = job.Id,
            SourceUrl = "https://supplier.example/item",
            PageTextContent = "Sample chair\n$125.00\n" + new string('x', TextLength - 21),
            UserConfirmedConsent = true
        };
        _db.ChangeTracker.Clear();
    }

    [Benchmark]
    public Task<LlmExtractionDraftDto> CaptureAndAudit()
        => _service.ExtractSupplierPageDraftAsync(_request);

    [IterationCleanup]
    public void Cleanup()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private sealed class BenchmarkActor : ICurrentActorContext
    {
        public bool IsAuthenticated => true;
        public bool IsSystemPrincipal => false;
        public Guid? ActorId => Guid.Empty;
        public string ActorDisplayName => "Benchmark";
        public string CorrelationId => "benchmark";
        public string EditingSessionId => "benchmark";
        public bool IsFullAccess => false;
        public IReadOnlyDictionary<string, AccessLevel> EffectivePermissions { get; } =
            new Dictionary<string, AccessLevel>
            {
                [ModuleKeys.SupplierCapture] = AccessLevel.Alter,
                [ModuleKeys.Clients] = AccessLevel.Read,
                [ModuleKeys.Jobs] = AccessLevel.Read
            };
    }

    private sealed class BenchmarkActorScope : ICurrentActorContextScope
    {
        public IDisposable Use(ICurrentActorContext context) => EmptyScope.Instance;

        private sealed class EmptyScope : IDisposable
        {
            public static EmptyScope Instance { get; } = new();
            public void Dispose() { }
        }
    }
}
