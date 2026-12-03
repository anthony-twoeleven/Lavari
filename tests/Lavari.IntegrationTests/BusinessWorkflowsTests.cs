using System.Data.Common;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using Lavari.Application.Abstractions;
using Lavari.Application.Formatting;
using Lavari.Application.Locking;
using Lavari.Application.Security;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Lavari.Contracts.Locking;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Caching;
using Lavari.Infrastructure.Documents;
using Lavari.Infrastructure.Locking;
using Lavari.Infrastructure.Media;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Lavari.Infrastructure.Security;
using Lavari.Infrastructure.Services;
using Lavari.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class BusinessWorkflowsTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _tempDir;
    private readonly TestTime _time = new(new DateTimeOffset(2026, 11, 25, 1, 0, 0, TimeSpan.Zero));
    private readonly TestActor _actor = new();

    public BusinessWorkflowsTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _tempDir = Path.Combine(Path.GetTempPath(), $"lavari-biz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private async Task<TestHarness> CreateHarnessAsync(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<LavariDbContext>().UseSqlite(_connection);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        var opts = options.Options;
        var ids = new TimeOrderedIdGenerator(_time);
        var db = new LavariDbContext(opts, _time, _actor, ids);
        await db.Database.MigrateAsync();

        var fileStore = new LocalPrivateFileStore(Options.Create(new LavariStorageOptions { StorageRoot = _tempDir }), ids, _time);
        var hasher = new Pbkdf2PasswordHasher();
        var cache = new AppCacheService(Options.Create(new AppCacheOptions()), _time);
        var perms = new PermissionEvaluator(_actor);
        var formatting = new FormattingService();
        var wordSvc = new OpenXmlWordTemplateService();
        var pdfRenderer = new SkiaPdfRenderer(formatting);
        var imgProc = new SkiaImageProcessingService();

        var templatesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Templates"));
        var seeder = new DatabaseSeeder(db, hasher, fileStore, ids, NullLogger<DatabaseSeeder>.Instance);
        await seeder.SeedAsync(true, null, null, templatesDir);

        var adminUser = await db.Users.FirstAsync(u => u.Email == DatabaseSeeder.DefaultDevSuperAdminEmail);
        _actor.ActorId = adminUser.Id;
        _actor.ActorDisplayName = adminUser.DisplayName;

        var admin = new AdminService(db, _actor, perms, hasher, cache, _time, ids);
        var locks = new EditLockService(db, _actor, perms, _time, ids, new NullRealtimeNotifier());
        var clientsJobs = new ClientAndJobService(db, _actor, perms, locks, cache, _time, ids, new NullRealtimeNotifier());
        var timeSvc = new TimeTrackingService(db, _actor, perms, _time, ids);
        var images = new ImageLibraryService(db, _actor, perms, imgProc, fileStore, _time, ids);
        var moodBoards = new MoodBoardService(db, _actor, perms, admin, fileStore, images, pdfRenderer, _time, ids);
        var finance = new FinancialDocumentService(db, _actor, perms, locks, admin, formatting, wordSvc, pdfRenderer, fileStore, images, _time, ids);
        var forecast = new ForecastingService(db, perms);

        return new TestHarness(db, cache, locks, clientsJobs, timeSvc, images, moodBoards, finance, forecast, wordSvc);
    }

    [Fact]
    public async Task Suppliers_RetainAuditedProductLinksAndLegacySupplierDetails()
    {
        await using var h = await CreateHarnessAsync();
        var permissions = new PermissionEvaluator(_actor);
        var ids = new TimeOrderedIdGenerator(_time);
        var suppliers = new SupplierService(h.Db, _actor, permissions, h.Cache, _time, ids, new NullRealtimeNotifier());
        var products = new ProductAndLineItemService(h.Db, _actor, permissions, h.Locks, h.Cache, _time, ids);
        var supplier = await suppliers.CreateAsync(new UpsertSupplierRequest
        {
            Name = " Studio Supplier ", Address = "10 Example Street", Contacts = "Alex: 12345\nSam: sam@example.test",
            Links = "https://example.test/catalog", Notes = "Delivery by appointment"
        });
        var oldToken = supplier.ConcurrencyToken;
        supplier = await suppliers.UpdateAsync(supplier.Id, new UpsertSupplierRequest
        {
            Name = supplier.Name, Address = supplier.Address, Contacts = supplier.Contacts,
            Links = supplier.Links, Notes = "Updated notes", ConcurrencyToken = oldToken
        });
        Assert.Equal("Updated notes", supplier.Notes);
        await Assert.ThrowsAsync<ConflictServiceException>(() => suppliers.UpdateAsync(supplier.Id,
            new UpsertSupplierRequest { Name = "Stale", ConcurrencyToken = oldToken }));
        var product = await products.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Chair", SupplierName = "Original supplier name", SupplierUrl = "https://other.example.test/chair", Currency = "AUD"
        });
        await suppliers.SetProductSupplierAsync(product.Id, new SetProductSupplierRequest
        {
            SupplierId = supplier.Id, ConcurrencyToken = product.ConcurrencyToken
        });
        var linked = await products.GetProductAsync(product.Id);
        Assert.Equal(supplier.Id, linked.SupplierId);
        Assert.Equal("Original supplier name", linked.SupplierName);
        Assert.Equal("https://other.example.test/chair", linked.SupplierUrl);
        Assert.Single((await suppliers.ListProductsAsync(supplier.Id, new PagedRequest())).Items);
        await Assert.ThrowsAsync<ConflictServiceException>(() => suppliers.SetProductSupplierAsync(product.Id,
            new SetProductSupplierRequest { SupplierId = null, ConcurrencyToken = product.ConcurrencyToken }));

        var edited = await products.UpdateProductAsync(product.Id, new UpsertProductRequest
        {
            Name = "Edited chair", SupplierName = linked.SupplierName, SupplierUrl = linked.SupplierUrl,
            Currency = "AUD", ConcurrencyToken = linked.ConcurrencyToken
        });
        Assert.Equal(supplier.Id, edited.SupplierId);
        await suppliers.SoftDeleteAsync(supplier.Id, supplier.ConcurrencyToken);
        Assert.Empty((await suppliers.ListAsync(new PagedRequest())).Items);
        var deleted = Assert.Single((await suppliers.ListAsync(new PagedRequest { IncludeDeleted = true })).Items);
        Assert.True(deleted.IsDeleted);
        Assert.Equal(supplier.Id, (await products.GetProductAsync(product.Id)).SupplierId);
        await Assert.ThrowsAsync<ConflictServiceException>(() => suppliers.SetProductSupplierAsync(product.Id,
            new SetProductSupplierRequest { SupplierId = supplier.Id, ConcurrencyToken = edited.ConcurrencyToken }));
        await suppliers.RestoreAsync(supplier.Id, deleted.ConcurrencyToken);
        Assert.Single((await suppliers.ListProductsAsync(supplier.Id, new PagedRequest())).Items);
        Assert.Contains((await suppliers.HistoryAsync(supplier.Id, new PagedRequest())).Items, a => a.Operation == "SoftDelete");
        Assert.True(await h.Db.AuditEntries.AnyAsync(a => a.EntityType == nameof(ProductEntity) && a.EntityId == product.Id.ToString("D") && a.AfterJson!.Contains("SupplierId")));
        await suppliers.SetProductSupplierAsync(product.Id, new SetProductSupplierRequest { ConcurrencyToken = edited.ConcurrencyToken });
        Assert.Empty((await suppliers.ListProductsAsync(supplier.Id, new PagedRequest())).Items);
        Assert.Null((await products.GetProductAsync(product.Id)).SupplierId);
    }

    [Fact]
    public async Task Suppliers_MatchProductUrlsWithoutOverwritingLinksOrGuessingAmbiguousSuppliers()
    {
        await using var h = await CreateHarnessAsync();
        var ids = new TimeOrderedIdGenerator(_time);
        var permissions = new PermissionEvaluator(_actor);
        var suppliers = new SupplierService(h.Db, _actor, permissions, h.Cache, _time, ids, new NullRealtimeNotifier());
        var products = new ProductAndLineItemService(h.Db, _actor, permissions, h.Locks, h.Cache, _time, ids);
        var existing = await products.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Existing", Currency = "AUD", SupplierUrl = "https://example.test/shop/desk"
        });
        Assert.Null(existing.SupplierId);
        var supplier = await suppliers.CreateAsync(new UpsertSupplierRequest
        {
            Name = "First", Links = "https://www.example.test/shop"
        });
        Guid rolledBackId;
        await using (var transaction = await h.Db.Database.BeginTransactionAsync())
        {
            var rolledBack = await products.CreateProductAsync(new UpsertProductRequest
            {
                Name = "Transactional", Currency = "AUD", SupplierUrl = "https://example.test/shop/transaction"
            });
            rolledBackId = rolledBack.Id;
            Assert.Equal(supplier.Id, rolledBack.SupplierId);
            await transaction.RollbackAsync();
        }
        h.Db.ChangeTracker.Clear();
        Assert.False(await h.Db.Products.AnyAsync(p => p.Id == rolledBackId));
        Assert.False(await h.Db.AuditEntries.AnyAsync(a => a.EntityId == rolledBackId.ToString("D")));
        var linked = await products.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Matching", Currency = "AUD", SupplierUrl = "http://example.test/shop/chair?color=black"
        });
        Assert.Equal(supplier.Id, linked.SupplierId);
        Assert.True(await h.Db.AuditEntries.AnyAsync(a => a.EntityId == linked.Id.ToString("D") &&
            a.EntityType == nameof(ProductEntity) && a.AfterJson!.Contains(supplier.Id.ToString("D"))));
        var limited = new LimitedActor(_actor.ActorId!.Value, ModuleKeys.ProductCatalog);
        limited.GrantAlter(ModuleKeys.ProductCatalog);
        var limitedProducts = new ProductAndLineItemService(h.Db, limited, new PermissionEvaluator(limited), h.Locks, h.Cache, _time, ids);
        var withoutSupplierGrant = await limitedProducts.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Requires review", Currency = "AUD", SupplierUrl = "https://example.test/shop/item"
        });
        Assert.Null(withoutSupplierGrant.SupplierId);
        Assert.Null((await h.Db.Products.AsNoTracking().SingleAsync(p => p.Id == withoutSupplierGrant.Id)).SupplierId);
        var limitedSuppliers = new SupplierService(h.Db, limited, new PermissionEvaluator(limited), h.Cache, _time, ids, new NullRealtimeNotifier());
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => limitedSuppliers.ListProductMatchesAsync(supplier.Id, 0, 25));
        var wrongPath = await products.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Wrong path", Currency = "AUD", SupplierUrl = "https://example.test/shopping/chair"
        });
        var wrongHost = await products.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Wrong host", Currency = "AUD", SupplierUrl = "https://example.test.evil.test/shop/chair"
        });
        Assert.Null(wrongPath.SupplierId);
        Assert.Null(wrongHost.SupplierId);
        var changedUrl = await products.UpdateProductAsync(wrongPath.Id, new UpsertProductRequest
        {
            Name = wrongPath.Name, Currency = "AUD", SupplierUrl = "https://example.test/shop/chair",
            ConcurrencyToken = wrongPath.ConcurrencyToken
        });
        Assert.Equal(supplier.Id, changedUrl.SupplierId);
        await suppliers.SetProductSupplierAsync(changedUrl.Id, new SetProductSupplierRequest { ConcurrencyToken = changedUrl.ConcurrencyToken });
        var unlinked = await products.GetProductAsync(changedUrl.Id);
        var unchangedUrl = await products.UpdateProductAsync(unlinked.Id, new UpsertProductRequest
        {
            Name = "Renamed", Currency = "AUD", SupplierUrl = unlinked.SupplierUrl, ConcurrencyToken = unlinked.ConcurrencyToken
        });
        Assert.Null(unchangedUrl.SupplierId);
        var relinked = await products.UpdateProductAsync(unchangedUrl.Id, new UpsertProductRequest
        {
            Name = unchangedUrl.Name, Currency = "AUD", SupplierUrl = "https://example.test/shop/another",
            ConcurrencyToken = unchangedUrl.ConcurrencyToken
        });
        Assert.Equal(supplier.Id, relinked.SupplierId);

        var other = await suppliers.CreateAsync(new UpsertSupplierRequest
        {
            Name = "Second", Links = "https://example.test/shop/"
        });
        var ambiguous = await products.CreateProductAsync(new UpsertProductRequest
        {
            Name = "Ambiguous", Currency = "AUD", SupplierUrl = "https://www.example.test/shop/table"
        });
        Assert.Null(ambiguous.SupplierId);
        var suggestions = await suppliers.ListProductMatchesAsync(supplier.Id, 0, 1);
        Assert.Equal(ambiguous.Id, Assert.Single(suggestions.Items).Id);
        Assert.NotNull(suggestions.NextOffset);
        var next = await suppliers.ListProductMatchesAsync(supplier.Id, suggestions.NextOffset.Value, 1);
        Assert.Equal(existing.Id, Assert.Single(next.Items).Id);
        await suppliers.SetProductSupplierAsync(ambiguous.Id, new SetProductSupplierRequest
        {
            SupplierId = other.Id, ConcurrencyToken = ambiguous.ConcurrencyToken
        });
        Assert.Contains((await suppliers.ListProductMatchesAsync(supplier.Id, 0, 25)).Items, p => p.Id == existing.Id);
        Assert.Equal(other.Id, (await products.GetProductAsync(ambiguous.Id)).SupplierId);
    }

    [Fact]
    public async Task Suppliers_MatchSearchContinuesAcrossDatabaseBatches()
    {
        await using var h = await CreateHarnessAsync();
        var ids = new TimeOrderedIdGenerator(_time);
        var suppliers = new SupplierService(h.Db, _actor, new PermissionEvaluator(_actor), h.Cache, _time, ids, new NullRealtimeNotifier());
        var supplier = await suppliers.CreateAsync(new UpsertSupplierRequest { Name = "Supplier", Links = "https://example.test" });
        h.Db.Products.AddRange(Enumerable.Range(0, 205).Select(i => new ProductEntity
        {
            Id = Guid.NewGuid(), Name = $"Other {i:D4}", SupplierUrl = "https://other.test/product"
        }));
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        h.Db.Products.AddRange(
            new ProductEntity { Id = firstId, Name = "Z match 1", SupplierUrl = "https://example.test/one" },
            new ProductEntity { Id = secondId, Name = "Z match 2", SupplierUrl = "https://example.test/two" });
        await h.Db.SaveChangesAsync();
        var first = await suppliers.ListProductMatchesAsync(supplier.Id, 0, 1);
        Assert.Equal(firstId, Assert.Single(first.Items).Id);
        Assert.NotNull(first.NextOffset);
        var second = await suppliers.ListProductMatchesAsync(supplier.Id, first.NextOffset.Value, 1);
        Assert.Equal(secondId, Assert.Single(second.Items).Id);
        Assert.Null(second.NextOffset);
    }

    [Fact]
    public async Task Suppliers_EnforcePermissionsValidationAndAtomicAudit()
    {
        await using var h = await CreateHarnessAsync();
        var ids = new TimeOrderedIdGenerator(_time);
        var limited = new LimitedActor(_actor.ActorId!.Value, ModuleKeys.ProductCatalog);
        var permissions = new PermissionEvaluator(limited);
        var suppliers = new SupplierService(h.Db, limited, permissions, h.Cache, _time, ids, new NullRealtimeNotifier());
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => suppliers.ListAsync(new PagedRequest()));
        limited.Grant(ModuleKeys.Suppliers);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => suppliers.CreateAsync(new UpsertSupplierRequest { Name = "Denied" }));
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => suppliers.ListAsync(new PagedRequest { IncludeDeleted = true }));
        limited.GrantAlter(ModuleKeys.Suppliers);
        await Assert.ThrowsAsync<ValidationServiceException>(() => suppliers.CreateAsync(new UpsertSupplierRequest { Name = "Invalid", Links = "https://user:password@example.test/" }));
        h.Db.SimulateAuditWriteFailure = true;
        await Assert.ThrowsAnyAsync<Exception>(() => suppliers.CreateAsync(new UpsertSupplierRequest { Name = "Rolled back" }));
        h.Db.SimulateAuditWriteFailure = false;
        h.Db.ChangeTracker.Clear();
        Assert.False(await h.Db.Suppliers.AnyAsync(s => s.Name == "Rolled back"));
        Assert.False(await h.Db.AuditEntries.AnyAsync(a => a.EntityType == nameof(SupplierEntity)));
    }

    [Fact]
    public async Task JobSearch_BeyondLastPageReturnsEmptyWithoutOffsetOverflow()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Coastal Builders" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Display Homes" });
        await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = group.Id, Name = "Job Alpha", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });

        var result = await h.ClientsJobs.ListJobsAsync(client.Id, group.Id,
            new PagedRequest { Page = int.MaxValue, PageSize = 25, Search = "alpha" });
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(int.MaxValue, result.Page);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task LineItemCreate_RollsBackIfLeaseExpiresBeforeCommit()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Lease client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Lease group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Lease job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var lease = await h.Locks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var advancingLocks = new ExpiringLock(h.Locks, _time);
        var service = new ProductAndLineItemService(h.Db, _actor, new PermissionEvaluator(_actor),
            advancingLocks, h.Cache, _time, new TimeOrderedIdGenerator(_time));
        var error = await Assert.ThrowsAsync<ConflictServiceException>(() => service.AddJobLineItemAsync(job.Id,
            new UpsertJobLineItemRequest
            {
                ClientId = client.Id, Title = "Must roll back", Currency = "AUD",
                LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion
            }));
        Assert.Equal(ErrorCodes.EditLockExpired, error.ErrorCode);
        h.Db.ChangeTracker.Clear();
        Assert.False(await h.Db.JobLineItems.AnyAsync(i => i.Title == "Must roll back"));
        Assert.False(await h.Db.AuditEntries.AnyAsync(a => a.EntityType == "JobLineItemEntity"));
    }

    [Fact]
    public async Task LineItemProcurement_TracksIndependentStatesAndAuthorizedHistory()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Procurement client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var ids = new TimeOrderedIdGenerator(_time);
        var service = new ProductAndLineItemService(h.Db, _actor, new PermissionEvaluator(_actor), h.Locks, h.Cache, _time, ids);
        var lease = await h.Locks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var item = await service.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            Title = "Chair", Currency = "AUD", LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion
        });

        await Assert.ThrowsAsync<ValidationServiceException>(() => service.UpdateLineItemProcurementAsync(item.Id,
            new UpdateLineItemProcurementRequest { IsUnavailable = true, LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion }));
        await Assert.ThrowsAsync<ConflictServiceException>(() => service.UpdateLineItemProcurementAsync(item.Id,
            new UpdateLineItemProcurementRequest { IsProcured = true }));

        var procured = await service.UpdateLineItemProcurementAsync(item.Id, new UpdateLineItemProcurementRequest
        {
            IsProcured = true, ProcurementNotes = "Ordered", EstimatedArrivalDate = new DateOnly(2026, 12, 12),
            LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion
        });
        var unavailable = await service.UpdateLineItemProcurementAsync(item.Id, new UpdateLineItemProcurementRequest
        {
            IsProcured = true, ProcurementNotes = "Ordered", IsUnavailable = true, UnavailableReason = "Supplier out of stock",
            EstimatedArrivalDate = new DateOnly(2026, 12, 12), ConcurrencyToken = procured.ConcurrencyToken,
            LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion
        });
        Assert.True(unavailable.IsProcured);
        Assert.True(unavailable.IsUnavailable);
        Assert.Equal("Supplier out of stock", unavailable.UnavailableReason);
        Assert.Equal(new DateOnly(2026, 12, 12), Assert.Single(await service.ListLineItemProcurementAsync(job.Id)).EstimatedArrivalDate);
        await Assert.ThrowsAsync<ConflictServiceException>(() => service.UpdateLineItemProcurementAsync(item.Id,
            new UpdateLineItemProcurementRequest { ConcurrencyToken = procured.ConcurrencyToken, LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion }));
        var history = await service.GetLineItemTimelineAsync(item.Id);
        Assert.Equal(2, history.Count(x => x.EntityType == nameof(LineItemProcurementEntity)));
        Assert.Contains(history, x => x.AfterJson?.Contains("Supplier out of stock") == true);

        h.Db.SimulateAuditWriteFailure = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateLineItemProcurementAsync(item.Id,
            new UpdateLineItemProcurementRequest
            {
                IsProcured = false, ConcurrencyToken = unavailable.ConcurrencyToken,
                LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion
            }));
        h.Db.SimulateAuditWriteFailure = false;
        h.Db.ChangeTracker.Clear();
        Assert.True(Assert.Single(await service.ListLineItemProcurementAsync(job.Id)).IsProcured);

        var limited = new LimitedActor(_actor.ActorId!.Value, ModuleKeys.Jobs, ModuleKeys.JobLineItems);
        var limitedService = new ProductAndLineItemService(h.Db, limited, new PermissionEvaluator(limited), h.Locks, h.Cache, _time, ids);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => limitedService.ListLineItemProcurementAsync(job.Id));
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => limitedService.UpdateLineItemProcurementAsync(item.Id, new UpdateLineItemProcurementRequest()));
        Assert.DoesNotContain(await limitedService.GetLineItemTimelineAsync(item.Id), x => x.EntityType == nameof(LineItemProcurementEntity));
    }

    [Fact]
    public async Task LineItemProcurement_RollsBackWhenLeaseExpiresBeforeCommit()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var ids = new TimeOrderedIdGenerator(_time);
        var service = new ProductAndLineItemService(h.Db, _actor, new PermissionEvaluator(_actor), h.Locks, h.Cache, _time, ids);
        var lease = await h.Locks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var item = await service.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            Title = "Chair", Currency = "AUD", LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion
        });
        var expiringService = new ProductAndLineItemService(h.Db, _actor, new PermissionEvaluator(_actor), new ExpiringLock(h.Locks, _time), h.Cache, _time, ids);
        await Assert.ThrowsAsync<ConflictServiceException>(() => expiringService.UpdateLineItemProcurementAsync(item.Id,
            new UpdateLineItemProcurementRequest { IsProcured = true, LeaseId = lease.LeaseId, FencingVersion = lease.FencingVersion }));
        h.Db.ChangeTracker.Clear();
        Assert.False(await h.Db.LineItemProcurements.AnyAsync());
        Assert.False(await h.Db.AuditEntries.AnyAsync(a => a.EntityType == nameof(LineItemProcurementEntity)));
    }

    [Fact]
    public async Task TimeTracking_CancelDeleteStopAtResumeAtAndMultiTimerModal_WorkEndToEnd()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Coastal Builders" });
        var grp = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Display Homes" });
        var jobA = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = grp.Id, Name = "Job Alpha", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });
        var jobB = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = grp.Id, Name = "Job Beta", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });
        var jobC = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = grp.Id, Name = "Job Gamma", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });

        // 1. Start on Job A, advance 30m, pause, advance 20m, Resume At 10m ago (valid), advance 15m, Stop At 5m ago
        var startA = await h.Time.StartTimerAsync(new StartTimerRequest { JobId = jobA.Id, Description = "Concept board" });
        Assert.False(startA.RequiresMultiTimerChoice);
        var timerA = startA.StartedEntry!;

        _time.Advance(TimeSpan.FromMinutes(30));
        timerA = await h.Time.PauseTimerAsync(timerA.Id, timerA.ConcurrencyToken);
        Assert.Equal(1800, timerA.DurationSeconds);

        _time.Advance(TimeSpan.FromMinutes(20));
        var resumeAtTime = _time.GetUtcNow().AddMinutes(-10);

        // Future time rejected
        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            h.Time.PreviewResumeAtAsync(timerA.Id, _time.GetUtcNow().AddMinutes(5)));

        var resumePreview = await h.Time.PreviewResumeAtAsync(timerA.Id, resumeAtTime);
        Assert.Equal(2400, resumePreview.ResultingDurationSeconds); // 30m + 10m = 40m
        timerA = await h.Time.ResumeAtAsync(timerA.Id, new TimerAtTimeRequest
        {
            EffectiveTimeUtc = resumeAtTime,
            ConcurrencyToken = timerA.ConcurrencyToken,
            Confirmed = true
        });
        Assert.Equal("Running", timerA.State);

        _time.Advance(TimeSpan.FromMinutes(15)); // Now 25m since resumeAtTime
        var stopAtTime = _time.GetUtcNow().AddMinutes(-5); // 20m worked in 2nd interval -> total 50m = 3000s
        var stopPreview = await h.Time.PreviewStopAtAsync(timerA.Id, stopAtTime);
        Assert.Equal(3000, stopPreview.ResultingDurationSeconds);
        timerA = await h.Time.StopAtAsync(timerA.Id, new TimerAtTimeRequest
        {
            EffectiveTimeUtc = stopAtTime,
            ConcurrencyToken = timerA.ConcurrencyToken,
            Confirmed = true
        });
        Assert.Equal("Stopped", timerA.State);
        Assert.Equal(3000, timerA.DurationSeconds);

        // 2. Multi-timer modal: Start on Job A, then start on Job B -> requires choice
        var runA = (await h.Time.StartTimerAsync(new StartTimerRequest { JobId = jobA.Id })).StartedEntry!;
        _time.Advance(TimeSpan.FromMinutes(5));

        var conflictB = await h.Time.StartTimerAsync(new StartTimerRequest { JobId = jobB.Id });
        Assert.True(conflictB.RequiresMultiTimerChoice);
        Assert.Single(conflictB.RunningTimersOnOtherJobs);
        Assert.Equal(runA.Id, conflictB.RunningTimersOnOtherJobs[0].TimeEntryId);

        // Choose StopExisting -> stops runA and starts B atomically
        var startedB = await h.Time.StartTimerAsync(new StartTimerRequest
        {
            JobId = jobB.Id,
            ConflictResolution = "StopExisting",
            ObservedRunningTimers = [new ObservedRunningTimerRef { TimeEntryId = runA.Id, ConcurrencyToken = conflictB.RunningTimersOnOtherJobs[0].ConcurrencyToken }]
        });
        Assert.False(startedB.RequiresMultiTimerChoice);
        Assert.Contains(runA.Id, startedB.StoppedTimerIds);
        var runB = startedB.StartedEntry!;

        // Now start on Job C with KeepRunning -> both B and C run concurrently!
        var conflictC = await h.Time.StartTimerAsync(new StartTimerRequest { JobId = jobC.Id });
        Assert.True(conflictC.RequiresMultiTimerChoice);
        var startedC = await h.Time.StartTimerAsync(new StartTimerRequest
        {
            JobId = jobC.Id,
            ConflictResolution = "KeepRunning",
            ObservedRunningTimers = [new ObservedRunningTimerRef { TimeEntryId = runB.Id, ConcurrencyToken = conflictC.RunningTimersOnOtherJobs[0].ConcurrencyToken }]
        });
        Assert.True(startedC.StartedEntry!.HasIntentionalOverlap);

        // 3. Cancel running timer C -> Cancelled, 0 billable duration
        var cancelledC = await h.Time.CancelTimerAsync(startedC.StartedEntry.Id, startedC.StartedEntry.ConcurrencyToken);
        Assert.Equal("Cancelled", cancelledC.State);
        Assert.False(cancelledC.IsBillable);
        Assert.Equal(0, cancelledC.DurationSeconds);

        // 4. Delete running timer B -> atomically cancels & soft-deletes; restore does not restart
        var freshB = (await h.Time.ListActiveTimersForCurrentUserAsync()).First(x => x.Id == runB.Id);
        await h.Time.SoftDeleteAsync(freshB.Id, freshB.ConcurrencyToken);
        Assert.Empty(await h.Time.ListActiveTimersForCurrentUserAsync());

        var deletedList = await h.Time.ListForJobAsync(jobB.Id, includeDeleted: true);
        var deletedB = deletedList.First(x => x.Id == runB.Id);
        Assert.True(deletedB.IsDeleted);
        Assert.Equal("Cancelled", deletedB.State);
        await h.Time.RestoreAsync(deletedB.Id, deletedB.ConcurrencyToken);
        Assert.Empty(await h.Time.ListActiveTimersForCurrentUserAsync());
    }

    [Fact]
    public async Task ImageUpload_PostCommitReadFailurePreservesCommittedFiles()
    {
        var interceptor = new FailImageReadInterceptor();
        await using var h = await CreateHarnessAsync(interceptor);
        interceptor.Enabled = true;
        var bytes = CreateSyntheticImage(20, 20, SKEncodedImageFormat.Png);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Images.UploadAsync("Committed image", null, null, true, true, null, null, null, null, bytes, "image/png"));

        var asset = await h.Db.ImageAssets.AsNoTracking().SingleAsync(i => i.Title == "Committed image");
        Assert.NotEmpty((await h.Images.ReadImageBytesAsync(asset.Id, false)).Bytes);
        Assert.NotEmpty((await h.Images.ReadImageBytesAsync(asset.Id, true)).Bytes);
        Assert.True(await h.Db.AuditEntries.AnyAsync(a => a.EntityType == nameof(ImageAssetEntity) && a.EntityId == asset.Id.ToString("D")));
    }

    [Fact]
    public async Task ImageUpload_UncertainCommitPreservesReferencedFiles()
    {
        var interceptor = new FailAfterCommitInterceptor();
        await using var h = await CreateHarnessAsync(interceptor);
        interceptor.Enabled = true;
        var bytes = CreateSyntheticImage(20, 20, SKEncodedImageFormat.Png);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Images.UploadAsync("Uncertain image", null, null, true, true, null, null, null, null, bytes, "image/png"));

        h.Db.ChangeTracker.Clear();
        var asset = await h.Db.ImageAssets.AsNoTracking().SingleAsync(i => i.Title == "Uncertain image");
        Assert.NotEmpty((await h.Images.ReadImageBytesAsync(asset.Id, false)).Bytes);
        Assert.NotEmpty((await h.Images.ReadImageBytesAsync(asset.Id, true)).Bytes);
    }

    [Fact]
    public async Task ImageReads_FilterJobImagesAndRecheckActiveHierarchy()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Private client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Private job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var bytes = CreateSyntheticImage(20, 20, SKEncodedImageFormat.Png);
        var publicImage = await h.Images.UploadAsync("Global", null, null, true, true, null, null, null, null, bytes, "image/png");
        var jobImage = await h.Images.UploadAsync("Job image", null, null, true, false, client.Id, job.Id, null, null, bytes, "image/png");
        await h.Images.UploadAsync("Private orphan", null, null, true, false, null, null, null, null, bytes, "image/png");
        var derivedId = Guid.NewGuid();
        h.Db.ImageAssets.Add(new ImageAssetEntity
        {
            Id = derivedId, Title = "Derived", StorageKey = "future-derived", ThumbnailStorageKey = "future-derived-thumb",
            AiSourceImageAssetId = publicImage.Id, IsGlobalLibrary = true
        });
        await h.Db.SaveChangesAsync();
        var actor = new LimitedActor(Guid.NewGuid(), ModuleKeys.ImageLibrary);
        var images = CreateImageReader(h, actor);

        var visible = await images.ListAsync(new ImageLibraryFilterRequest());
        Assert.Equal(1, visible.TotalCount);
        Assert.Equal(publicImage.Id, Assert.Single(visible.Items).Id);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(derivedId, false));
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(jobImage.Id, false));
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(jobImage.Id, true));
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Images.SoftDeleteAsync(publicImage.Id, publicImage.ConcurrencyToken));
        actor.GrantDelete(ModuleKeys.ImageLibrary);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.SoftDeleteAsync(jobImage.Id, jobImage.ConcurrencyToken));

        actor.Grant(ModuleKeys.Clients, ModuleKeys.Jobs);
        Assert.Equal(2, (await images.ListAsync(new ImageLibraryFilterRequest())).TotalCount);
        Assert.NotEmpty((await images.ReadImageBytesAsync(jobImage.Id, false)).Bytes);
        Assert.NotEmpty((await images.ReadImageBytesAsync(jobImage.Id, true)).Bytes);

        actor.Revoke(ModuleKeys.Jobs);
        Assert.Equal(1, (await images.ListAsync(new ImageLibraryFilterRequest())).TotalCount);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(jobImage.Id, false));
        actor.Grant(ModuleKeys.Jobs);
        var storedClient = await h.Db.Clients.SingleAsync(c => c.Id == client.Id);
        storedClient.DeletedAtUtc = _time.GetUtcNow();
        await h.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(jobImage.Id, false));
    }

    [Fact]
    public async Task ImageRestore_RequiresActiveAssociationPermissions()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var bytes = CreateSyntheticImage(20, 20, SKEncodedImageFormat.Png);
        var image = await h.Images.UploadAsync("Linked", null, null, true, true, client.Id, job.Id, null, null, bytes, "image/png");
        await h.Images.SoftDeleteAsync(image.Id, image.ConcurrencyToken);
        var deleted = await h.Db.ImageAssets.IgnoreQueryFilters().SingleAsync(i => i.Id == image.Id);
        var actor = new LimitedActor(Guid.NewGuid());
        actor.GrantDelete(ModuleKeys.ImageLibrary);
        var images = CreateImageReader(h, actor);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.RestoreAsync(image.Id, deleted.ConcurrencyToken));
        actor.Grant(ModuleKeys.Clients, ModuleKeys.Jobs);
        await images.RestoreAsync(image.Id, deleted.ConcurrencyToken);

        var restored = await h.Db.ImageAssets.SingleAsync(i => i.Id == image.Id);
        await h.Images.SoftDeleteAsync(image.Id, restored.ConcurrencyToken);
        var association = await h.Db.ImageAssociations.SingleAsync(a => a.ImageAssetId == image.Id);
        association.DeletedAtUtc = _time.GetUtcNow();
        await h.Db.SaveChangesAsync();
        actor.Revoke(ModuleKeys.Jobs);
        actor.Revoke(ModuleKeys.Clients);
        deleted = await h.Db.ImageAssets.IgnoreQueryFilters().SingleAsync(i => i.Id == image.Id);
        await images.RestoreAsync(image.Id, deleted.ConcurrencyToken);
        Assert.NotEmpty((await images.ReadImageBytesAsync(image.Id, false)).Bytes);
    }

    [Fact]
    public async Task ImageWrites_RequireAccessToSourceAndConsistentRelatedRecords()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var bytes = CreateSyntheticImage(20, 20, SKEncodedImageFormat.Png);
        var jobImage = await h.Images.UploadAsync("Job image", null, null, true, false, client.Id, job.Id, null, null, bytes, "image/png");
        var actor = new LimitedActor(Guid.NewGuid());
        actor.GrantAlter(ModuleKeys.ImageLibrary);
        actor.Grant(ModuleKeys.Jobs);
        var images = CreateImageReader(h, actor);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() =>
            images.UploadAsync("New", null, null, true, false, null, job.Id, null, null, bytes, "image/png"));
        await Assert.ThrowsAsync<NotFoundServiceException>(() =>
            images.AddAssociationAsync(jobImage.Id, null, null, null, ImageAssociationType.Library));

        actor.Grant(ModuleKeys.Clients);
        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            images.UploadAsync("New", null, null, true, false, Guid.NewGuid(), job.Id, null, null, bytes, "image/png"));
        await Assert.ThrowsAsync<ForbiddenServiceException>(() =>
            images.AddAssociationAsync(jobImage.Id, null, null, Guid.NewGuid(), ImageAssociationType.Product));
        actor.Grant(ModuleKeys.ProductCatalog);
        await Assert.ThrowsAsync<NotFoundServiceException>(() =>
            images.AddAssociationAsync(jobImage.Id, null, null, Guid.NewGuid(), ImageAssociationType.Product));
    }

    [Fact]
    public async Task ImageReads_RequirePermissionsForDirectReferencesAndBoardExport()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var bytes = CreateSyntheticImage(20, 20, SKEncodedImageFormat.Png);
        var image = await h.Images.UploadAsync("Linked", null, null, true, true, null, null, null, null, bytes, "image/png");
        h.Db.Products.Add(new ProductEntity { Id = Guid.NewGuid(), Name = "Linked product", PrimaryImageAssetId = image.Id });
        h.Db.Receipts.Add(new ReceiptEntity
        {
            Id = Guid.NewGuid(), JobId = job.Id, ImageAssetId = image.Id, MerchantName = "Merchant",
            ReceiptDate = new DateOnly(2026, 11, 25), UploadedByUserId = _actor.ActorId!.Value
        });
        await h.Db.SaveChangesAsync();
        var board = await h.MoodBoards.CreateBoardAsync(job.Id, new UpsertMoodBoardRequest { Name = "Board" });
        var canvas = board.Canvases[0];
        await h.MoodBoards.SaveCanvasElementsAsync(canvas.Id, new SaveCanvasElementsRequest
        {
            ConcurrencyToken = canvas.ConcurrencyToken,
            Elements = [new MoodBoardElementDto
            {
                Id = Guid.Empty, ElementType = MoodBoardElementType.Image, ImageAssetId = image.Id,
                FontSizePx = 16, TextColorHex = "#000000", X = 0, Y = 0, Width = 100, Height = 100, ZIndex = 0
            }]
        });

        var actor = new LimitedActor(_actor.ActorId!.Value, ModuleKeys.ImageLibrary, ModuleKeys.Clients, ModuleKeys.Jobs);
        var images = CreateImageReader(h, actor);
        Assert.Equal(0, (await images.ListAsync(new ImageLibraryFilterRequest())).TotalCount);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(image.Id, false));
        actor.Grant(ModuleKeys.ProductCatalog);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(image.Id, false));
        actor.Grant(ModuleKeys.Receipts);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => images.ReadImageBytesAsync(image.Id, false));
        actor.Grant(ModuleKeys.MoodBoards);
        Assert.Single((await images.ListAsync(new ImageLibraryFilterRequest())).Items);
        Assert.NotEmpty((await images.ReadImageBytesAsync(image.Id, false)).Bytes);
        actor.Revoke(ModuleKeys.ImageLibrary);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => images.ReadImageBytesAsync(image.Id, false));
        actor.Grant(ModuleKeys.ImageLibrary);

        actor.Revoke(ModuleKeys.Receipts);
        var ids = new TimeOrderedIdGenerator(_time);
        var store = new LocalPrivateFileStore(Options.Create(new LavariStorageOptions { StorageRoot = _tempDir }), ids, _time);
        var permissions = new PermissionEvaluator(actor);
        var admin = new AdminService(h.Db, actor, permissions, new Pbkdf2PasswordHasher(), h.Cache, _time, ids);
        var boards = new MoodBoardService(h.Db, actor, permissions, admin, store, images,
            new SkiaPdfRenderer(new FormattingService()), _time, ids);
        await Assert.ThrowsAsync<NotFoundServiceException>(() => boards.SaveAsPdfAsync(board.Id, null));
    }

    private ImageLibraryService CreateImageReader(TestHarness h, LimitedActor actor)
    {
        var ids = new TimeOrderedIdGenerator(_time);
        return new ImageLibraryService(h.Db, actor, new PermissionEvaluator(actor), new SkiaImageProcessingService(),
            new LocalPrivateFileStore(Options.Create(new LavariStorageOptions { StorageRoot = _tempDir }), ids, _time),
            _time, ids);
    }

    [Fact]
    public void SkiaImageProcessing_RetainsFullSizeAndCleanlyDownscalesThumbnailsPreservingEdgesAndAlpha()
    {
        var processor = new SkiaImageProcessingService();

        // Build a 3600x2400 PNG with a transparent background and a crisp high-contrast dark vertical stripe
        // on a white card to verify both alpha preservation and sharp edge contrast after >4x downscaling.
        using var src = new SKBitmap(new SKImageInfo(3600, 2400, SKColorType.Rgba8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
        using (var canvas = new SKCanvas(src))
        {
            canvas.Clear(SKColors.Transparent);
            using var whitePaint = new SKPaint { Color = SKColors.White, IsAntialias = false };
            canvas.DrawRect(new SKRect(600, 400, 3000, 2000), whitePaint);
            using var darkPaint = new SKPaint { Color = new SKColor(15, 15, 15), IsAntialias = false };
            canvas.DrawRect(new SKRect(1800, 400, 3000, 2000), darkPaint);
        }
        using var srcImg = SKImage.FromBitmap(src);
        using var encodedPng = srcImg.Encode(SKEncodedImageFormat.Png, 100);

        var result = processor.ProcessForStorage(encodedPng.ToArray(), "image/png");

        Assert.Equal(3600, result.Width);
        Assert.Equal(2400, result.Height);
        Assert.False(result.WasDownscaled);
        Assert.Equal("image/png", result.ContentType);

        Assert.Equal(720, result.ThumbWidth);
        Assert.Equal(480, result.ThumbHeight);
        Assert.Equal("image/webp", result.ThumbnailContentType);
        Assert.Equal(".webp", result.ThumbnailExtension);

        using var decodedFull = SKBitmap.Decode(result.ProcessedBytes);
        Assert.NotNull(decodedFull);
        Assert.Equal(3600, decodedFull!.Width);
        Assert.Equal(2400, decodedFull.Height);

        using var decodedThumb = SKBitmap.Decode(result.ThumbnailBytes);
        Assert.NotNull(decodedThumb);
        Assert.Equal(720, decodedThumb!.Width);
        Assert.Equal(480, decodedThumb.Height);

        // Corner remains transparent (alpha preserved in WebP thumbnail).
        Assert.Equal(0, decodedThumb.GetPixel(10, 10).Alpha);

        // High-contrast vertical edge at x = 360 (1800 / 5) stays sharp within a 2px transition zone.
        var leftOfEdge = decodedThumb.GetPixel(358, 240);
        var rightOfEdge = decodedThumb.GetPixel(362, 240);
        Assert.True(leftOfEdge.Red >= 245, $"Expected crisp white left of edge, got R={leftOfEdge.Red}");
        Assert.True(rightOfEdge.Red <= 25, $"Expected crisp dark right of edge, got R={rightOfEdge.Red}");
    }

    [Fact]
    public async Task Image1080pProcessing_MoodBoardsAndPdfExport_WorkEndToEnd()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Harbour Living" });
        var grp = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Renovations" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = grp.Id, Name = "Penthouse", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });

        // Create real 4000x3000 landscape JPEG and 3000x4000 portrait PNG
        var landscapeBytes = CreateSyntheticImage(4000, 3000, SKEncodedImageFormat.Jpeg);
        var portraitBytes = CreateSyntheticImage(3000, 4000, SKEncodedImageFormat.Png);

        var uploadedLand = await h.Images.UploadAsync("Sofa Hero", "Living room sofa", "Supplier A", true, true, client.Id, job.Id, null, null, landscapeBytes, "image/jpeg");
        Assert.Equal(4000, uploadedLand.Width);
        Assert.Equal(3000, uploadedLand.Height);
        Assert.Equal(720, uploadedLand.ThumbWidth);
        Assert.Equal(540, uploadedLand.ThumbHeight);
        Assert.False(uploadedLand.WasDownscaledFromLargerOriginal);

        var uploadedPort = await h.Images.UploadAsync("Tall Lamp", null, "Upload", true, true, client.Id, job.Id, null, null, portraitBytes, "image/png");
        Assert.Equal(3000, uploadedPort.Width);
        Assert.Equal(4000, uploadedPort.Height);
        Assert.Equal(540, uploadedPort.ThumbWidth);
        Assert.Equal(720, uploadedPort.ThumbHeight);
        Assert.False(uploadedPort.WasDownscaledFromLargerOriginal);

        var (landThumbBytes, landThumbContentType) = await h.Images.ReadImageBytesAsync(uploadedLand.Id, thumbnail: true);
        Assert.Equal("image/jpeg", landThumbContentType);
        using (var decodedLandThumb = SKBitmap.Decode(landThumbBytes))
        {
            Assert.NotNull(decodedLandThumb);
            Assert.Equal(720, decodedLandThumb!.Width);
            Assert.Equal(540, decodedLandThumb.Height);
        }

        var (portThumbBytes, portThumbContentType) = await h.Images.ReadImageBytesAsync(uploadedPort.Id, thumbnail: true);
        Assert.Equal("image/webp", portThumbContentType);
        using (var decodedPortThumb = SKBitmap.Decode(portThumbBytes))
        {
            Assert.NotNull(decodedPortThumb);
            Assert.Equal(540, decodedPortThumb!.Width);
            Assert.Equal(720, decodedPortThumb.Height);
        }

        // Verify filter by job works
        var filtered = await h.Images.ListAsync(new ImageLibraryFilterRequest { JobId = job.Id });
        Assert.Equal(2, filtered.TotalCount);

        // Create mood board with 2 branded canvases, add image & text, export full board PDF
        var board = await h.MoodBoards.CreateBoardAsync(job.Id, new UpsertMoodBoardRequest { Name = "Living Concept" });
        Assert.Single(board.Canvases);
        var canvas1 = board.Canvases[0];
        var canvas2 = await h.MoodBoards.AddCanvasAsync(board.Id, new UpsertCanvasRequest { Name = "Bedroom Concept" });

        canvas1 = await h.MoodBoards.SaveCanvasElementsAsync(canvas1.Id, new SaveCanvasElementsRequest
        {
            ConcurrencyToken = canvas1.ConcurrencyToken,
            Elements =
            [
                new MoodBoardElementDto { Id = Guid.Empty, ElementType = MoodBoardElementType.Image, ImageAssetId = uploadedLand.Id, FontSizePx = 16, TextColorHex = "#1F1B16", X = 40, Y = 40, Width = 600, Height = 450, ZIndex = 1 },
                new MoodBoardElementDto { Id = Guid.Empty, ElementType = MoodBoardElementType.Text, TextContent = "Warm travertine & linen palette", FontSizePx = 28, TextColorHex = "#1F1B16", X = 700, Y = 60, Width = 500, Height = 80, ZIndex = 2 }
            ]
        });

        // Deleting an image referenced by the mood board must be blocked
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Images.SoftDeleteAsync(uploadedLand.Id, uploadedLand.ConcurrencyToken));

        var pdfArtifact = await h.MoodBoards.SaveAsPdfAsync(board.Id, singleCanvasId: null);
        var (pdfBytes, contentType, fileName) = await h.Finance.DownloadArtifactAsync(pdfArtifact.Id);
        Assert.Equal("application/pdf", contentType);
        Assert.EndsWith(".pdf", fileName);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));
        Assert.True(pdfBytes.Length > 1000);
        Assert.NotNull(canvas2);
    }

    [Fact]
    public async Task MoodBoard_ImageTransformsCropRichTextAndValidation_PersistAndRenderToPdf()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Atelier North" });
        var grp = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Interiors" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = grp.Id, Name = "Surry Hills Loft", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });

        var fullBytes = CreateSyntheticImage(1600, 1200, SKEncodedImageFormat.Png);
        var uploaded = await h.Images.UploadAsync("Oak Dining Table", null, "Upload", true, true, client.Id, job.Id, null, null, fullBytes, "image/png");
        Assert.Equal(1600, uploaded.Width);
        Assert.Equal(1200, uploaded.Height);
        Assert.Equal(720, uploaded.ThumbWidth);
        Assert.Equal(540, uploaded.ThumbHeight);

        var board = await h.MoodBoards.CreateBoardAsync(job.Id, new UpsertMoodBoardRequest { Name = "Dining Room" });
        var canvas = board.Canvases[0];

        var imgElId = Guid.NewGuid();
        var txtElId = Guid.NewGuid();
        canvas = await h.MoodBoards.SaveCanvasElementsAsync(canvas.Id, new SaveCanvasElementsRequest
        {
            ConcurrencyToken = canvas.ConcurrencyToken,
            Elements =
            [
                new MoodBoardElementDto
                {
                    Id = imgElId,
                    ElementType = MoodBoardElementType.Image,
                    ImageAssetId = uploaded.Id,
                    Caption = "Oak Dining Table",
                    FontSizePx = 16,
                    TextColorHex = "#1F1B16",
                    X = 120,
                    Y = 80,
                    Width = 720,
                    Height = 540,
                    ZIndex = 2,
                    RotationDeg = 22.5,
                    CropX = 0.1,
                    CropY = 0.15,
                    CropWidth = 0.7,
                    CropHeight = 0.65
                },
                new MoodBoardElementDto
                {
                    Id = txtElId,
                    ElementType = MoodBoardElementType.Text,
                    TextContent = "Warm oak\nwith brass accents",
                    FontSizePx = 36,
                    TextColorHex = "#1F1B16",
                    FontFamily = MoodBoardTypography.Serif,
                    IsBold = true,
                    IsItalic = true,
                    IsUnderline = true,
                    IsStrikethrough = false,
                    HighlightColorHex = "#FFF176",
                    BackgroundColorHex = "#FFFFFF",
                    TextAlign = MoodBoardTypography.AlignCenter,
                    LineHeight = 1.5,
                    X = 900,
                    Y = 120,
                    Width = 520,
                    Height = 220,
                    ZIndex = 5,
                    RotationDeg = 355,
                    RichTextRuns =
                    [
                        new MoodBoardTextRunDto { Text = "Warm oak\n", Bold = true, Underline = true, FontSizePx = 42, FontFamily = MoodBoardTypography.Display, TextColorHex = "#6750A4" },
                        new MoodBoardTextRunDto { Text = "with ", Italic = true, TextColorHex = "#1F1B16" },
                        new MoodBoardTextRunDto { Text = "brass accents", Bold = true, Italic = true, Strikethrough = true, HighlightColorHex = "#FFF176", TextColorHex = "#8D5B2D" }
                    ]
                }
            ]
        });

        // Reload from DB and verify every transform, crop and rich-text field persisted accurately
        var reloadedBoard = await h.MoodBoards.GetAsync(board.Id);
        var reloadedCanvas = reloadedBoard.Canvases[0];
        Assert.Equal(2, reloadedCanvas.Elements.Count);

        var loadedImg = reloadedCanvas.Elements.Single(e => e.Id == imgElId);
        Assert.Equal(22.5, loadedImg.RotationDeg, precision: 2);
        Assert.Equal(0.1, loadedImg.CropX, precision: 4);
        Assert.Equal(0.15, loadedImg.CropY, precision: 4);
        Assert.Equal(0.7, loadedImg.CropWidth, precision: 4);
        Assert.Equal(0.65, loadedImg.CropHeight, precision: 4);
        Assert.Equal(2, loadedImg.ZIndex);

        var loadedTxt = reloadedCanvas.Elements.Single(e => e.Id == txtElId);
        Assert.Equal("Warm oak\nwith brass accents", loadedTxt.TextContent);
        Assert.Equal(MoodBoardTypography.Serif, loadedTxt.FontFamily);
        Assert.True(loadedTxt.IsBold);
        Assert.True(loadedTxt.IsItalic);
        Assert.True(loadedTxt.IsUnderline);
        Assert.Equal("#FFF176", loadedTxt.HighlightColorHex);
        Assert.Equal("#FFFFFF", loadedTxt.BackgroundColorHex);
        Assert.Equal(MoodBoardTypography.AlignCenter, loadedTxt.TextAlign);
        Assert.Equal(1.5, loadedTxt.LineHeight, precision: 2);
        Assert.Equal(355.0, loadedTxt.RotationDeg, precision: 2);
        Assert.NotNull(loadedTxt.RichTextRuns);
        Assert.Equal(3, loadedTxt.RichTextRuns!.Count);
        Assert.Equal("#6750A4", loadedTxt.RichTextRuns[0].TextColorHex);
        Assert.Equal("#FFF176", loadedTxt.RichTextRuns[2].HighlightColorHex);
        Assert.True(loadedTxt.RichTextRuns[2].Strikethrough);

        // Export to PDF with rotated/cropped full-size image and rich multi-run text
        var pdfArtifact = await h.MoodBoards.SaveAsPdfAsync(board.Id, singleCanvasId: reloadedCanvas.Id);
        var (pdfBytes, contentType, _) = await h.Finance.DownloadArtifactAsync(pdfArtifact.Id);
        Assert.Equal("application/pdf", contentType);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));
        Assert.True(pdfBytes.Length > 1000);

        // Server-side validation rejects invalid CSS color and invalid crop bounds
        await Assert.ThrowsAsync<ValidationServiceException>(() => h.MoodBoards.SaveCanvasElementsAsync(reloadedCanvas.Id, new SaveCanvasElementsRequest
        {
            ConcurrencyToken = reloadedCanvas.ConcurrencyToken,
            Elements = [loadedTxt with { TextColorHex = "red;background:url(evil)" }]
        }));

        await Assert.ThrowsAsync<ValidationServiceException>(() => h.MoodBoards.SaveCanvasElementsAsync(reloadedCanvas.Id, new SaveCanvasElementsRequest
        {
            ConcurrencyToken = reloadedCanvas.ConcurrencyToken,
            Elements = [loadedImg with { CropX = 0.7, CropWidth = 0.5 }]
        }));

        // Removing the image element from the canvas must not delete the source ImageAsset
        var afterRemove = await h.MoodBoards.SaveCanvasElementsAsync(reloadedCanvas.Id, new SaveCanvasElementsRequest
        {
            ConcurrencyToken = reloadedCanvas.ConcurrencyToken,
            Elements = [loadedTxt]
        });
        Assert.Single(afterRemove.Elements);
        var (stillAvailableBytes, _) = await h.Images.ReadImageBytesAsync(uploaded.Id, thumbnail: false);
        Assert.NotEmpty(stillAvailableBytes);
    }

    [Fact]
    public async Task FinancialLinkMigration_BackfillsOnlySameJobIssuedItemsWithAudit()
    {
        var options = new DbContextOptionsBuilder<LavariDbContext>().UseSqlite(_connection).Options;
        await using var db = new LavariDbContext(options, _time, _actor, new TimeOrderedIdGenerator(_time));
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201093027_AddLineItemProcurement");
        // Seed historical data without the current audit writer, whose columns
        // only exist after the latest migration.
        await using var legacy = new DbContext(new DbContextOptionsBuilder()
            .UseSqlite(_connection).UseModel(db.Model).Options);
        var client = new ClientEntity { Id = Guid.NewGuid(), Name = "Client" };
        var group = new JobGroupEntity { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Group" };
        var job = new JobEntity { Id = Guid.NewGuid(), ClientId = client.Id, JobGroupId = group.Id, Name = "Job" };
        var otherJob = new JobEntity { Id = Guid.NewGuid(), ClientId = client.Id, JobGroupId = group.Id, Name = "Other" };
        var item = new JobLineItemEntity { Id = Guid.NewGuid(), JobId = job.Id, Title = "Chair" };
        var otherItem = new JobLineItemEntity { Id = Guid.NewGuid(), JobId = otherJob.Id, Title = "Other chair" };
        legacy.AddRange(client, group, job, otherJob, item, otherItem);
        await legacy.SaveChangesAsync();
        var issued = new FinancialDocumentEntity { Id = Guid.NewGuid(), JobId = job.Id, DocumentType = FinancialDocumentType.Quote, DocumentNumber = "LEGACY", Status = "Issued" };
        issued.Lines.Add(new FinancialDocumentLineEntity
        {
            Id = Guid.NewGuid(), LineSourceType = FinancialLineSourceType.JobLineItem,
            SourceEntityId = item.Id, SourceEntityVersion = item.ConcurrencyToken, Title = item.Title
        });
        issued.Lines.Add(new FinancialDocumentLineEntity
        {
            Id = Guid.NewGuid(), LineSourceType = FinancialLineSourceType.JobLineItem,
            SourceEntityId = otherItem.Id, Title = otherItem.Title
        });
        legacy.Add(issued);
        await legacy.SaveChangesAsync();
        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        var link = Assert.Single(await db.LineItemFinancialLinks.ToListAsync());
        Assert.Equal(item.Id, link.JobLineItemId);
        Assert.Equal(issued.Id, link.FinancialDocumentId);
        Assert.Equal(item.ConcurrencyToken, link.SourceEntityVersion);
        Assert.True(await db.AuditEntries.AnyAsync(a => a.EntityType == nameof(LineItemFinancialLinkEntity) && a.EntityId == link.Id.ToString("D")));
    }

    [Fact]
    public async Task LineItemFinancialLifecycle_RejectsInvalidSourcesAndRollsBackAuditFailure()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });
        var otherJob = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = group.Id, Name = "Other", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD" });
        var products = new ProductAndLineItemService(h.Db, _actor, new PermissionEvaluator(_actor), h.Locks, h.Cache, _time, new TimeOrderedIdGenerator(_time));
        var jobLease = await h.Locks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var otherLease = await h.Locks.RequestModifyAsync(LockableRecordType.Job, otherJob.Id);
        var item = await products.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest { Title = "Chair", Currency = "AUD", LeaseId = jobLease.LeaseId, FencingVersion = jobLease.FencingVersion });
        var foreignItem = await products.AddJobLineItemAsync(otherJob.Id, new UpsertJobLineItemRequest { Title = "Other", Currency = "AUD", LeaseId = otherLease.LeaseId, FencingVersion = otherLease.FencingVersion });
        await Assert.ThrowsAsync<ValidationServiceException>(() => h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Quote,
            Lines = [new SaveFinancialDocumentLineInput { Title = "Other", LineSourceType = FinancialLineSourceType.JobLineItem, SourceEntityId = foreignItem.Id, SourceEntityVersion = foreignItem.ConcurrencyToken }]
        }));

        var stale = await h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Quote,
            Lines = [new SaveFinancialDocumentLineInput { Title = item.Title, LineSourceType = FinancialLineSourceType.JobLineItem, SourceEntityId = item.Id, SourceEntityVersion = item.ConcurrencyToken }]
        });
        var staleLease = await h.Locks.RequestModifyAsync(LockableRecordType.Quote, stale.Id);
        item = await products.UpdateJobLineItemAsync(item.Id, new UpsertJobLineItemRequest
        {
            Title = "Changed chair", Currency = "AUD", ConcurrencyToken = item.ConcurrencyToken,
            LeaseId = jobLease.LeaseId, FencingVersion = jobLease.FencingVersion
        });
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Finance.IssueAsync(stale.Id, stale.ConcurrencyToken, staleLease.LeaseId, staleLease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion));

        var quote = await h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Quote,
            Lines = [new SaveFinancialDocumentLineInput { Title = item.Title, LineSourceType = FinancialLineSourceType.JobLineItem, SourceEntityId = item.Id, SourceEntityVersion = item.ConcurrencyToken }]
        });
        var lease = await h.Locks.RequestModifyAsync(LockableRecordType.Quote, quote.Id);
        h.Db.SimulateAuditWriteFailure = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Finance.IssueAsync(quote.Id, quote.ConcurrencyToken, lease.LeaseId, lease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion));
        h.Db.SimulateAuditWriteFailure = false;
        h.Db.ChangeTracker.Clear();
        Assert.False(await h.Db.LineItemFinancialLinks.AnyAsync());
        Assert.False(await h.Db.AuditEntries.AnyAsync(a => a.EntityType == nameof(LineItemFinancialLinkEntity)));
        Assert.Equal("Draft", (await h.Finance.GetAsync(quote.Id)).Status);
    }

    [Fact]
    public async Task LineItemFinancialLifecycle_LinksQuotesInvoicesAndPaidHistory()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Finance client" });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Group" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id, Name = "Job", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
        });
        var products = new ProductAndLineItemService(h.Db, _actor, new PermissionEvaluator(_actor), h.Locks, h.Cache, _time, new TimeOrderedIdGenerator(_time));
        var jobLease = await h.Locks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var item = await products.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            Title = "Chair", Currency = "AUD", UnitSellPriceCents = 10000,
            LeaseId = jobLease.LeaseId, FencingVersion = jobLease.FencingVersion
        });
        SaveFinancialDocumentLineInput Line(JobLineItemDto value) => new()
        {
            LineSourceType = FinancialLineSourceType.JobLineItem, SourceEntityId = value.Id,
            SourceEntityVersion = value.ConcurrencyToken, Title = value.Title, QuantityMilli = value.QuantityMilli,
            UnitPriceCents = value.UnitSellPriceCents
        };
        var quote = await h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Quote, Lines = [Line(item)]
        });
        Assert.False(Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id)).IsQuoted);
        var quoteLease = await h.Locks.RequestModifyAsync(LockableRecordType.Quote, quote.Id);
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Finance.IssueAsync(quote.Id, quote.ConcurrencyToken, quoteLease.LeaseId, quoteLease.FencingVersion));
        quote = await h.Finance.IssueAsync(quote.Id, quote.ConcurrencyToken, quoteLease.LeaseId, quoteLease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion);
        var quoted = Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id));
        Assert.True(quoted.IsQuoted);
        Assert.False(quoted.IsRequoteable);
        Assert.Equal(quoted, Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id, [item.Id, Guid.NewGuid()])));
        Assert.Empty(await h.Finance.ListLineItemFinancialStatusAsync(job.Id, Array.Empty<Guid>()));
        Assert.True(await h.Db.LineItemFinancialLinks.AnyAsync(l => l.FinancialDocumentId == quote.Id && l.JobLineItemId == item.Id));

        item = await products.UpdateJobLineItemAsync(item.Id, new UpsertJobLineItemRequest
        {
            Title = "Updated chair", Currency = "AUD", UnitSellPriceCents = 12000, ConcurrencyToken = item.ConcurrencyToken,
            LeaseId = jobLease.LeaseId, FencingVersion = jobLease.FencingVersion
        });
        Assert.True(Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id)).IsRequoteable);
        var requote = await h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Quote, Lines = [Line(item)]
        });
        var excluded = await h.Finance.SetLineItemQuoteExclusionAsync(item.Id, new SetLineItemQuoteExclusionRequest
        {
            DoNotQuote = true, LeaseId = jobLease.LeaseId, FencingVersion = jobLease.FencingVersion
        });
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Quote, Lines = [Line(item)]
        }));
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Finance.SaveAsPdfAsync(requote.Id, isDraft: true));
        var requoteLease = await h.Locks.RequestModifyAsync(LockableRecordType.Quote, requote.Id);
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Finance.IssueAsync(requote.Id, requote.ConcurrencyToken, requoteLease.LeaseId, requoteLease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion));
        await h.Finance.SetLineItemQuoteExclusionAsync(item.Id, new SetLineItemQuoteExclusionRequest
        {
            DoNotQuote = false, ConcurrencyToken = excluded.QuoteSettingsToken, LeaseId = jobLease.LeaseId, FencingVersion = jobLease.FencingVersion
        });
        requote = await h.Finance.IssueAsync(requote.Id, requote.ConcurrencyToken, requoteLease.LeaseId, requoteLease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion);
        Assert.False(Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id)).IsRequoteable);
        Assert.Equal("Chair", (await h.Finance.GetAsync(quote.Id)).Lines.Single().Title);

        var invoice = await h.Finance.ConvertQuoteToInvoiceAsync(requote.Id);
        var invoiceLease = await h.Locks.RequestModifyAsync(LockableRecordType.Invoice, invoice.Id);
        invoice = await h.Finance.IssueAsync(invoice.Id, invoice.ConcurrencyToken, invoiceLease.LeaseId, invoiceLease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion);
        var invoiced = Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id));
        Assert.True(invoiced.IsInvoiced);
        Assert.False(invoiced.IsInvoiceComplete);
        invoice = await h.Finance.MarkPaidAsync(invoice.Id, new MarkInvoicePaidRequest
        {
            ConcurrencyToken = invoice.ConcurrencyToken, LeaseId = invoiceLease.LeaseId, FencingVersion = invoiceLease.FencingVersion
        });
        Assert.True(invoice.IsPaid);
        Assert.True(Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id)).IsInvoiceComplete);
        Assert.Contains(await products.GetLineItemTimelineAsync(item.Id), a => a.EntityType == nameof(InvoicePaidEntity));
        Assert.Contains(await h.Finance.GetDocumentHistoryAsync(invoice.Id), a => a.EntityType == nameof(InvoicePaidEntity));
        Assert.Contains(await h.Finance.GetDocumentHistoryAsync(quote.Id), a => a.EntityType == nameof(LineItemFinancialLinkEntity));
        await Assert.ThrowsAsync<ConflictServiceException>(() => h.Finance.MarkPaidAsync(invoice.Id, new MarkInvoicePaidRequest
        {
            ConcurrencyToken = invoice.ConcurrencyToken, LeaseId = invoiceLease.LeaseId, FencingVersion = invoiceLease.FencingVersion
        }));

        var secondInvoice = await h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id, DocumentType = FinancialDocumentType.Invoice, Lines = [Line(item)]
        });
        var secondLease = await h.Locks.RequestModifyAsync(LockableRecordType.Invoice, secondInvoice.Id);
        secondInvoice = await h.Finance.IssueAsync(secondInvoice.Id, secondInvoice.ConcurrencyToken, secondLease.LeaseId, secondLease.FencingVersion, jobLease.LeaseId, jobLease.FencingVersion);
        Assert.False(Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id)).IsInvoiceComplete);
        await h.Finance.MarkPaidAsync(secondInvoice.Id, new MarkInvoicePaidRequest
        {
            ConcurrencyToken = secondInvoice.ConcurrencyToken, LeaseId = secondLease.LeaseId, FencingVersion = secondLease.FencingVersion
        });
        Assert.True(Assert.Single(await h.Finance.ListLineItemFinancialStatusAsync(job.Id)).IsInvoiceComplete);

        var limited = new LimitedActor(_actor.ActorId!.Value, ModuleKeys.Jobs, ModuleKeys.JobLineItems, ModuleKeys.Invoices);
        var permissions = new PermissionEvaluator(limited);
        var ids = new TimeOrderedIdGenerator(_time);
        var formatting = new FormattingService();
        var files = new LocalPrivateFileStore(Options.Create(new LavariStorageOptions { StorageRoot = _tempDir }), ids, _time);
        var admin = new AdminService(h.Db, limited, permissions, new Pbkdf2PasswordHasher(), h.Cache, _time, ids);
        var restrictedFinance = new FinancialDocumentService(h.Db, limited, permissions, h.Locks, admin, formatting,
            h.WordSvc, new SkiaPdfRenderer(formatting), files, h.Images, _time, ids);
        var restricted = Assert.Single(await restrictedFinance.ListLineItemFinancialStatusAsync(job.Id));
        Assert.Null(restricted.IsQuoted);
        Assert.Null(restricted.DoNotQuote);
        Assert.True(restricted.IsInvoiceComplete);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => restrictedFinance.GetDocumentHistoryAsync(quote.Id));
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => restrictedFinance.SetLineItemQuoteExclusionAsync(item.Id,
            new SetLineItemQuoteExclusionRequest { DoNotQuote = true }));
        var restrictedProducts = new ProductAndLineItemService(h.Db, limited, permissions, h.Locks, h.Cache, _time, ids);
        var restrictedHistory = await restrictedProducts.GetLineItemTimelineAsync(item.Id);
        Assert.DoesNotContain(restrictedHistory, a => a.EntityType == nameof(LineItemQuoteSettingsEntity));
        Assert.DoesNotContain(restrictedHistory, a => a.EntityType == nameof(LineItemFinancialLinkEntity) && a.AfterJson!.Contains(quote.Id.ToString("D")));
    }

    [Fact]
    public async Task QuotesInvoicesWordTemplatePdfIssuanceAndForecasting_WorkEndToEnd()
    {
        await using var h = await CreateHarnessAsync();
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = "Bayside Homes Pty Ltd" });
        var grp = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Furniture and Styling" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest { JobGroupId = grp.Id, Name = "Byron Bay Display", Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD", PoNumber = "PO-2026-99" });

        // Create Quote with manual lines + discount
        var quote = await h.Finance.CreateAsync(new CreateFinancialDocumentRequest
        {
            JobId = job.Id,
            DocumentType = FinancialDocumentType.Quote,
            IssueDate = new DateOnly(2026, 11, 25),
            Lines =
            [
                new SaveFinancialDocumentLineInput { Title = "Console - Entry", Details = "Porcelain 1500mm", QuantityMilli = 1000, UnitPriceCents = 126_000 },
                new SaveFinancialDocumentLineInput { Title = "Dining Chair", QuantityMilli = 6000, UnitPriceCents = 48_900 }
            ],
            Adjustments =
            [
                new SaveFinancialDocumentAdjustmentInput { AdjustmentType = FinancialAdjustmentType.Discount, Description = "Trade loyalty", AmountCents = 19_400, IsPreTax = true }
            ]
        });

        // Subtotal = 126,000 + 293,400 = 419,400; less 19,400 = 400,000; 10% GST = 40,000; Total = 440,000 ($4,400.00)
        Assert.Equal(419_400, quote.SubtotalCents);
        Assert.Equal(440_000, quote.AppliedTotalCents);

        // Acquire Modify lock on quote before editing
        var lockStatus = await h.Locks.RequestModifyAsync(LockableRecordType.Quote, quote.Id);
        Assert.True(lockStatus.IsHeldByCurrentSession);

        // Updating total without confirmation triggers warning!
        var warnResult = await h.Finance.UpdateAsync(quote.Id, new UpdateFinancialDocumentRequest
        {
            CalculationMode = "ManualOverride",
            TaxBasisPoints = 1000,
            TaxLabel = "10% GST",
            DepositBasisPoints = 7000,
            DepositLabel = "70% DEPOSIT REQUIRED",
            IssueDate = quote.IssueDate,
            ManualTotalCents = 420_000,
            ManualOverrideReason = "Agreed fixed price",
            Lines = quote.Lines.Select(l => new SaveFinancialDocumentLineInput { Title = l.Title, Details = l.Details, QuantityMilli = l.QuantityMilli, UnitPriceCents = l.UnitPriceCents }).ToArray(),
            Adjustments = quote.Adjustments.Select(a => new SaveFinancialDocumentAdjustmentInput { AdjustmentType = a.AdjustmentType, Description = a.Description, AmountCents = a.AmountCents, IsPreTax = a.IsPreTax }).ToArray(),
            ConcurrencyToken = quote.ConcurrencyToken,
            LeaseId = lockStatus.LeaseId,
            FencingVersion = lockStatus.FencingVersion,
            ConfirmTotalChange = false
        });
        Assert.True(warnResult.RequiresTotalChangeConfirmation);
        Assert.Equal(440_000, warnResult.Warning!.PreviousAppliedTotalCents);
        Assert.Equal(420_000, warnResult.Warning.ProposedAppliedTotalCents);

        // Confirm with exact bound totals
        var confirmed = await h.Finance.UpdateAsync(quote.Id, new UpdateFinancialDocumentRequest
        {
            CalculationMode = "ManualOverride",
            TaxBasisPoints = 1000,
            TaxLabel = "10% GST",
            DepositBasisPoints = 7000,
            DepositLabel = "70% DEPOSIT REQUIRED",
            IssueDate = quote.IssueDate,
            ManualTotalCents = 420_000,
            ManualOverrideReason = "Agreed fixed price",
            Lines = quote.Lines.Select(l => new SaveFinancialDocumentLineInput { Title = l.Title, Details = l.Details, QuantityMilli = l.QuantityMilli, UnitPriceCents = l.UnitPriceCents }).ToArray(),
            Adjustments = quote.Adjustments.Select(a => new SaveFinancialDocumentAdjustmentInput { AdjustmentType = a.AdjustmentType, Description = a.Description, AmountCents = a.AmountCents, IsPreTax = a.IsPreTax }).ToArray(),
            ConcurrencyToken = quote.ConcurrencyToken,
            LeaseId = lockStatus.LeaseId,
            FencingVersion = lockStatus.FencingVersion,
            ConfirmTotalChange = true,
            ExpectedPreviousCalculatedCents = warnResult.Warning.PreviousCalculatedTotalCents,
            ExpectedPreviousAppliedCents = warnResult.Warning.PreviousAppliedTotalCents,
            ExpectedProposedCalculatedCents = warnResult.Warning.ProposedCalculatedTotalCents,
            ExpectedProposedAppliedCents = warnResult.Warning.ProposedAppliedTotalCents
        });
        Assert.False(confirmed.RequiresTotalChangeConfirmation);
        Assert.Equal(420_000, confirmed.Document!.AppliedTotalCents);

        // Convert quote to invoice, generate Word .docx & PDF, and Issue!
        var invoice = await h.Finance.ConvertQuoteToInvoiceAsync(quote.Id);
        var invLock = await h.Locks.RequestModifyAsync(LockableRecordType.Invoice, invoice.Id);
        var issued = await h.Finance.IssueAsync(invoice.Id, invoice.ConcurrencyToken, invLock.LeaseId, invLock.FencingVersion);
        Assert.Equal("Issued", issued.Status);
        Assert.NotNull(issued.ApprovedWordArtifactId);
        Assert.NotNull(issued.ApprovedPdfArtifactId);

        // Verify generated Word .docx opens with OpenXML, has client/job/lines and ZERO unresolved {{...}} placeholders!
        var (docxBytes, _, _) = await h.Finance.DownloadArtifactAsync(issued.ApprovedWordArtifactId!.Value);
        Assert.Empty(h.WordSvc.ExtractPlaceholders(docxBytes));
        using (var ms = new MemoryStream(docxBytes))
        using (var wdoc = WordprocessingDocument.Open(ms, false))
        {
            var bodyText = wdoc.MainDocumentPart!.Document!.Body!.InnerText;
            Assert.Contains("Bayside Homes Pty Ltd", bodyText);
            Assert.Contains("Byron Bay Display", bodyText);
            Assert.Contains("Console - Entry", bodyText);
            Assert.Contains("$4,200.00", bodyText);
        }

        // Verify generated PDF is valid %PDF-
        var (pdfBytes, _, _) = await h.Finance.DownloadArtifactAsync(issued.ApprovedPdfArtifactId!.Value);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        // Verify forecast does NOT double-count the converted quote + issued invoice!
        var report = await h.Forecast.CalculateForecastAsync(new ForecastRequest
        {
            StartDate = new DateOnly(2026, 11, 1),
            EndDate = new DateOnly(2026, 11, 30),
            ReportingTimeZone = "Australia/Sydney",
            Currency = "AUD"
        });
        Assert.Equal(420_000, report.ActualRevenueCents);
        Assert.Equal(0, report.PlannedRevenueCents);
    }

    private static byte[] CreateSyntheticImage(int w, int h, SKEncodedImageFormat format)
    {
        using var bmp = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(0xD4, 0xC8, 0xB8));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, 75);
        return data.ToArray();
    }

    public void Dispose()
    {
        _connection.Dispose();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class TestHarness(
        LavariDbContext db,
        AppCacheService cache,
        EditLockService locks,
        ClientAndJobService clientsJobs,
        TimeTrackingService time,
        ImageLibraryService images,
        MoodBoardService moodBoards,
        FinancialDocumentService finance,
        ForecastingService forecast,
        OpenXmlWordTemplateService wordSvc) : IAsyncDisposable
    {
        public LavariDbContext Db { get; } = db;
        public AppCacheService Cache { get; } = cache;
        public EditLockService Locks { get; } = locks;
        public ClientAndJobService ClientsJobs { get; } = clientsJobs;
        public TimeTrackingService Time { get; } = time;
        public ImageLibraryService Images { get; } = images;
        public MoodBoardService MoodBoards { get; } = moodBoards;
        public FinancialDocumentService Finance { get; } = finance;
        public ForecastingService Forecast { get; } = forecast;
        public OpenXmlWordTemplateService WordSvc { get; } = wordSvc;

        public async ValueTask DisposeAsync()
        {
            Cache.Dispose();
            await Db.DisposeAsync();
        }
    }

    private sealed class FailAfterCommitInterceptor : DbTransactionInterceptor
    {
        public bool Enabled { get; set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Enabled)
            {
                Enabled = false;
                throw new InvalidOperationException("Simulated failure after commit.");
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    private sealed class FailImageReadInterceptor : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("FROM \"ImageAssets\"", StringComparison.Ordinal))
            {
                Enabled = false;
                throw new InvalidOperationException("Simulated image read failure.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class TestTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class ExpiringLock(IEditLockService inner, TestTime time) : IEditLockService
    {
        private int _checks;
        public async Task EnsureActiveLeaseHeldAsync(LockableRecordType type, Guid id, Guid? leaseId, long? fence, CancellationToken ct = default)
        {
            if (++_checks == 2) time.Advance(TimeSpan.FromMinutes(6));
            await inner.EnsureActiveLeaseHeldAsync(type, id, leaseId, fence, ct);
        }
        public Task<EditLockStatusDto> GetStatusAsync(LockableRecordType type, Guid id, CancellationToken ct = default) => inner.GetStatusAsync(type, id, ct);
        public Task<EditLockStatusDto> RequestModifyAsync(LockableRecordType type, Guid id, CancellationToken ct = default) => inner.RequestModifyAsync(type, id, ct);
        public Task<EditLockStatusDto> ClaimReservationAsync(LockableRecordType type, Guid id, CancellationToken ct = default) => inner.ClaimReservationAsync(type, id, ct);
        public Task<EditLockStatusDto> RenewLeaseAsync(LockableRecordType type, Guid id, Guid lease, long fence, CancellationToken ct = default) => inner.RenewLeaseAsync(type, id, lease, fence, ct);
        public Task<EditLockStatusDto> ReleaseLeaseAsync(LockableRecordType type, Guid id, Guid? lease = null, long? fence = null, CancellationToken ct = default) => inner.ReleaseLeaseAsync(type, id, lease, fence, ct);
        public Task<EditLockStatusDto> CancelQueueEntryAsync(LockableRecordType type, Guid id, CancellationToken ct = default) => inner.CancelQueueEntryAsync(type, id, ct);
        public Task<int> SweepExpiredLeasesAsync(CancellationToken ct = default) => inner.SweepExpiredLeasesAsync(ct);
        public Task<IReadOnlyList<InAppNotificationDto>> GetNotificationsAsync(bool unreadOnly = false, CancellationToken ct = default) => inner.GetNotificationsAsync(unreadOnly, ct);
        public Task MarkNotificationReadAsync(Guid id, CancellationToken ct = default) => inner.MarkNotificationReadAsync(id, ct);
    }

    private sealed class LimitedActor : ICurrentActorContext
    {
        private readonly Dictionary<string, AccessLevel> _grants = new(StringComparer.Ordinal);

        public LimitedActor(Guid id, params string[] modules)
        {
            ActorId = id;
            Grant(modules);
        }

        public void Grant(params string[] modules)
        {
            foreach (var module in modules) _grants[module] = AccessLevel.Read;
        }

        public void GrantAlter(params string[] modules)
        {
            foreach (var module in modules) _grants[module] = AccessLevel.Alter;
        }

        public void GrantDelete(params string[] modules)
        {
            foreach (var module in modules) _grants[module] = AccessLevel.Delete;
        }

        public void Revoke(string module) => _grants.Remove(module);
        public bool IsAuthenticated => true;
        public bool IsSystemPrincipal => false;
        public Guid? ActorId { get; }
        public string ActorDisplayName => "Limited";
        public string CorrelationId => "image-access-test";
        public string EditingSessionId => "image-access-test";
        public bool IsFullAccess => false;
        public IReadOnlyDictionary<string, AccessLevel> EffectivePermissions => _grants;
    }

    private sealed class TestActor : ICurrentActorContext
    {
        private static readonly IReadOnlyDictionary<string, AccessLevel> Full =
            PermissionRegistry.ComputeEffectiveGrants(true, [new RoleGrantSnapshot(Guid.NewGuid(), "Full Access", true, new Dictionary<string, AccessLevel>())]);

        public bool IsAuthenticated => true;
        public bool IsSystemPrincipal => false;
        public Guid? ActorId { get; set; } = Guid.CreateVersion7();
        public string ActorDisplayName { get; set; } = "SuperAdmin";
        public string CorrelationId => "corr-biz-test";
        public string EditingSessionId => "sess-biz-1";
        public bool IsFullAccess => true;
        public IReadOnlyDictionary<string, AccessLevel> EffectivePermissions => Full;
    }
}
