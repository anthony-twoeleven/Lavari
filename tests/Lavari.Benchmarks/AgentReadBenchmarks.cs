using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using Lavari.Application.Abstractions;
using Lavari.Contracts.Agent;
using Lavari.Domain.Security;
using Lavari.Infrastructure;
using Lavari.Infrastructure.Locking;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lavari.Benchmarks;

[MemoryDiagnoser]
[Config(typeof(ReadBenchmarkConfig))]
public class AgentReadBenchmarks
{
    public sealed class ReadBenchmarkConfig : ManualConfig
    {
        public ReadBenchmarkConfig() => AddJob(Job.Default.DontEnforcePowerPlan().AsDefault());
    }

    private SqliteConnection _connection = null!;
    private ServiceProvider _provider = null!;
    private IServiceScope _scope = null!;
    private IAgentToolRegistry _tools = null!;
    private Guid _itemId;

    [Params(100, 1000)]
    public int ItemCount { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        var actor = new BenchmarkActor();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<ICurrentActorContext>(actor);
        services.AddSingleton<ICurrentActorContextScope>(actor);
        services.AddSingleton<IRealtimeNotifier, NullRealtimeNotifier>();
        services.AddLavariInfrastructure(configuration, enableTickerQ: false);
        services.RemoveAll<DbContextOptions<LavariDbContext>>();
        services.AddDbContext<LavariDbContext>(options => options.UseSqlite(_connection));
        _provider = services.BuildServiceProvider();
        _scope = _provider.CreateScope();
        var db = _scope.ServiceProvider.GetRequiredService<LavariDbContext>();
        await db.Database.EnsureCreatedAsync();
        var client = new ClientEntity { Id = Guid.NewGuid(), Name = "Synthetic client" };
        var group = new JobGroupEntity { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Synthetic group" };
        var job = new JobEntity { Id = Guid.NewGuid(), ClientId = client.Id, JobGroupId = group.Id, Name = "Synthetic job" };
        db.AddRange(client, group, job);
        for (var i = 0; i < ItemCount; i++)
        {
            var item = new JobLineItemEntity
            {
                Id = Guid.NewGuid(), JobId = job.Id, Title = $"Flowers {i}", QuantityMilli = 20000,
                CostCents = 1250, UnitSellPriceCents = 2000
            };
            db.JobLineItems.Add(item);
            _itemId = item.Id;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _tools = _scope.ServiceProvider.GetRequiredService<IAgentToolRegistry>();
    }

    [Benchmark]
    public Task<AgentEntityDto> HydrateAuthorizedChatItem()
        => _tools.HydrateAsync("job_line_item", _itemId);

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        _scope.Dispose();
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private sealed class BenchmarkActor : ICurrentActorContext, ICurrentActorContextScope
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
                [ModuleKeys.AgentAssistant] = AccessLevel.Read,
                [ModuleKeys.JobLineItems] = AccessLevel.Read,
                [ModuleKeys.Jobs] = AccessLevel.Read,
                [ModuleKeys.Clients] = AccessLevel.Read,
                [ModuleKeys.JobGroups] = AccessLevel.Read,
                [ModuleKeys.Procurement] = AccessLevel.Read
            };

        public IDisposable Use(ICurrentActorContext context)
            => throw new NotSupportedException("Read hydration must not replace the benchmark actor.");
    }
}
