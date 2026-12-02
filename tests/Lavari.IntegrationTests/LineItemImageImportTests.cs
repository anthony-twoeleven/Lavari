using System.Net.Http.Json;
using System.Text.Json;
using Lavari.Api.Security;
using Lavari.Application.Abstractions;
using Lavari.Application.Locking;
using Lavari.Application.Security;
using Lavari.Application.Services;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Lavari.Contracts.Locking;
using Lavari.Contracts.Security;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Caching;
using Lavari.Infrastructure.Integrations;
using Lavari.Infrastructure.Locking;
using Lavari.Infrastructure.Media;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Lavari.Infrastructure.Scheduling;
using Lavari.Infrastructure.Security;
using Lavari.Infrastructure.Services;
using Lavari.Infrastructure.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class LineItemImageImportTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _tempDir;
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero));

    public LineItemImageImportTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _tempDir = Path.Combine(Path.GetTempPath(), $"lavari-img-import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        _connection.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task AddJobLineItem_WithSupplierImages_ProcessesTo1080pAddsToMediaLibraryAndLinksToLineItem()
    {
        var largePng = CreateImageBytes(2400, 1600, SKEncodedImageFormat.Png);
        var smallJpg = CreateImageBytes(640, 480, SKEncodedImageFormat.Jpeg);
        var fetcher = new FakeSupplierImageFetcher(uri => uri.AbsoluteUri switch
        {
            "https://supplier.example/images/hero.png" => new FetchedSupplierImage(largePng, "image/png"),
            "https://supplier.example/images/detail.jpg" => new FetchedSupplierImage(smallJpg, "image/jpeg"),
            _ => throw new ValidationServiceException("Not found.", ErrorCodes.InvalidImageUpload)
        });

        await using var h = await CreateHarnessAsync(fetcher);
        var (client, job) = await CreateClientAndJobAsync(h, "Harbour", "Mosman Living");

        var lease = await h.EditLocks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        Assert.True(lease.IsHeldByCurrentSession);

        var lineItem = await h.Products.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            ClientId = client.Id,
            Title = "Magnus Console Table",
            SourceUrl = "https://supplier.example/products/magnus",
            Currency = "AUD",
            CostCents = 120000,
            RrpCents = 227500,
            UnitSellPriceCents = 227500,
            SourceImageUrls =
            [
                "https://supplier.example/images/hero.png",
                "https://supplier.example/images/detail.jpg",
                "https://supplier.example/images/hero.png"
            ],
            LeaseId = lease.LeaseId,
            FencingVersion = lease.FencingVersion
        });

        await h.EditLocks.ReleaseLeaseAsync(LockableRecordType.Job, job.Id, lease.LeaseId, lease.FencingVersion);

        // Verify durable work item created and scheduled via IBackgroundJobScheduler.
        var scheduled = Assert.Single(h.Scheduler.Scheduled);
        Assert.Equal(ScheduledJobNames.ProcessLineItemImages, scheduled.FunctionName);
        var payload = Assert.IsType<ProcessLineItemImagesJobPayload>(scheduled.Payload);

        var work = await h.Db.LineItemImageImportWork.AsNoTracking().SingleAsync(w => w.Id == payload.WorkId);
        Assert.Equal("Queued", work.State);
        Assert.Equal(lineItem.Id, work.JobLineItemId);

        // Run the background task processor.
        var result = await h.Processor.ProcessWorkItemAsync(payload.WorkId);
        Assert.Equal("Completed", result.State);
        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.True(result.PrimaryImageLinked);

        // Verify line item now links both images and primary image is the first.
        var lineItems = await h.Products.ListJobLineItemsAsync(job.Id);
        var updatedLine = Assert.Single(lineItems);
        Assert.NotNull(updatedLine.ImageAssetId);
        Assert.Equal(2, updatedLine.ImageAssetIds.Count);
        Assert.Equal(updatedLine.ImageAssetId.Value, updatedLine.ImageAssetIds[0]);

        // Verify images are in the Media Library, kept at full size with crisp thumbnails, filterable by Job and Client.
        var byJob = await h.Images.ListAsync(new ImageLibraryFilterRequest { JobId = job.Id });
        Assert.Equal(2, byJob.TotalCount);
        var byClient = await h.Images.ListAsync(new ImageLibraryFilterRequest { ClientId = client.Id });
        Assert.Equal(2, byClient.TotalCount);

        var heroAsset = Assert.Single(byJob.Items, i => i.SourceProvenance == "https://supplier.example/images/hero.png");
        Assert.Equal(2400, heroAsset.Width);
        Assert.Equal(1600, heroAsset.Height);
        Assert.Equal(720, heroAsset.ThumbWidth);
        Assert.Equal(480, heroAsset.ThumbHeight);
        Assert.Equal("image/png", heroAsset.ContentType);
        Assert.Contains(heroAsset.Associations, a =>
            a.AssociationType == ImageAssociationType.JobLineItem &&
            a.JobLineItemId == lineItem.Id &&
            a.JobId == job.Id &&
            a.ClientId == client.Id);

        var detailAsset = Assert.Single(byJob.Items, i => i.SourceProvenance == "https://supplier.example/images/detail.jpg");
        Assert.Equal(640, detailAsset.Width);
        Assert.Equal(480, detailAsset.Height);
        Assert.Equal(640, detailAsset.ThumbWidth);
        Assert.Equal(480, detailAsset.ThumbHeight);
        Assert.Equal(heroAsset.Id, updatedLine.ImageAssetId);

        // Verify active line-item link protects BOTH images against soft deletion.
        var exPrimary = await Assert.ThrowsAsync<ConflictServiceException>(() =>
            h.Images.SoftDeleteAsync(heroAsset.Id, heroAsset.ConcurrencyToken));
        Assert.Equal(ErrorCodes.ActiveReferencesPreventDelete, exPrimary.ErrorCode);

        var exSecondary = await Assert.ThrowsAsync<ConflictServiceException>(() =>
            h.Images.SoftDeleteAsync(detailAsset.Id, detailAsset.ConcurrencyToken));
        Assert.Equal(ErrorCodes.ActiveReferencesPreventDelete, exSecondary.ErrorCode);

        // Verify named service principal audited the image creation and line-item link.
        var imageAudit = await h.Db.AuditEntries.AsNoTracking()
            .FirstAsync(a => a.EntityType == nameof(ImageAssetEntity) && a.EntityId == heroAsset.Id.ToString("D"));
        Assert.Equal("Supplier Media Processor", imageAudit.ActorDisplayName);

        var lineUpdateAudit = await h.Db.AuditEntries.AsNoTracking()
            .Where(a => a.EntityType == nameof(JobLineItemEntity) && a.EntityId == lineItem.Id.ToString("D") && a.Operation == "Update")
            .SingleAsync();
        Assert.Equal("Supplier Media Processor", lineUpdateAudit.ActorDisplayName);
    }

    [Fact]
    public async Task CaptureSupplierPage_ProcessesImagesForProductAndAssignmentsReuseAssetWithoutDuplicatingBytes()
    {
        var jpg = CreateImageBytes(1200, 900, SKEncodedImageFormat.Jpeg);
        var fetchCalls = 0;
        var fetcher = new FakeSupplierImageFetcher(_ =>
        {
            fetchCalls++;
            return new FetchedSupplierImage(jpg, "image/jpeg");
        });

        await using var h = await CreateHarnessAsync(fetcher);
        var (client, job1) = await CreateClientAndJobAsync(h, "Aster", "Balmain Terrace");
        var groupId = (await h.Db.Jobs.AsNoTracking().FirstAsync(j => j.Id == job1.Id)).JobGroupId;
        var job2 = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = groupId,
            Name = "Balmain Courtyard",
            Status = "Active",
            TimeZoneIana = "Australia/Sydney",
            DefaultCurrency = "AUD"
        });

        // 1. Capture supplier page (local heuristic) extracts imageUrls from HTML.
        var draft = await h.Integrations.ExtractSupplierPageDraftAsync(new SupplierCaptureRequest
        {
            SourceUrl = "https://supplier.example/products/oak-chair",
            PageTextContent = "<h1>Oak Dining Chair</h1><p>$540.00</p><img src=\"/media/oak-chair.jpg\" alt=\"Oak Chair\">",
            CurrencyHint = "AUD",
            UseGemini = false,
            UserConfirmedConsent = true
        });

        using var doc = JsonDocument.Parse(draft.ExtractedJson);
        var extractedUrls = doc.RootElement.GetProperty("imageUrls").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["https://supplier.example/media/oak-chair.jpg"], extractedUrls);

        // 2. Accept draft -> catalog product with SourceImageUrls.
        var accepted = await h.Integrations.AcceptSupplierDraftAsync(draft.Id, new AcceptSupplierDraftRequest
        {
            ConcurrencyToken = draft.ConcurrencyToken,
            Product = new UpsertProductRequest
            {
                Name = "Oak Dining Chair",
                SupplierName = "Supplier Example",
                SupplierUrl = draft.SourceUrl,
                Currency = "AUD",
                CostCents = 30000,
                RrpCents = 54000,
                SourceImageUrls = extractedUrls
            }
        });
        var product = await h.Products.GetProductAsync(accepted.AcceptedProductId!.Value);

        // 3. Accepting the reviewed draft queues product-level image processing.
        var productWorkId = Assert.IsType<ProcessSupplierProductImagesJobPayload>(
            Assert.Single(h.Scheduler.Scheduled, item => item.FunctionName == ScheduledJobNames.ProcessSupplierProductImages).Payload).WorkId;
        var productImport = await h.ProductImageProcessor.ProcessWorkItemAsync(productWorkId);
        Assert.Equal("Completed", productImport.State);
        Assert.Equal(1, productImport.ImportedCount);
        Assert.Equal(1, fetchCalls);

        var productImageId = await h.Db.ImageAssociations.AsNoTracking()
            .Where(association => association.ProductId == product.Id)
            .Select(association => association.ImageAssetId)
            .SingleAsync();
        var productImage = Assert.Single((await h.Images.ListAsync(new ImageLibraryFilterRequest())).Items,
            image => image.Id == productImageId);
        Assert.Contains(productImage.Associations, association => association.ProductId == product.Id);
        var (fullSizeBytes, _) = await h.Images.ReadImageBytesAsync(productImage.Id, thumbnail: false);
        var (thumbnailBytes, _) = await h.Images.ReadImageBytesAsync(productImage.Id, thumbnail: true);
        using var fullSizeBitmap = SKBitmap.Decode(fullSizeBytes)
            ?? throw new InvalidOperationException("The saved full-size image could not be decoded.");
        using var thumbnailBitmap = SKBitmap.Decode(thumbnailBytes)
            ?? throw new InvalidOperationException("The saved thumbnail could not be decoded.");
        Assert.Equal(1200, fullSizeBitmap.Width);
        Assert.Equal(900, fullSizeBitmap.Height);
        Assert.Equal(720, thumbnailBitmap.Width);
        Assert.Equal(540, thumbnailBitmap.Height);

        // 4. Assign product to Job 1 -> reuse product image and link it to the line item.
        var lease1 = await h.EditLocks.RequestModifyAsync(LockableRecordType.Job, job1.Id);
        var line1 = await h.Products.AddJobLineItemAsync(job1.Id, new UpsertJobLineItemRequest
        {
            ProductId = product.Id,
            Title = product.Name,
            SourceUrl = product.SupplierUrl,
            Currency = product.Currency,
            CostCents = product.CostCents,
            RrpCents = product.RrpCents,
            UnitSellPriceCents = product.RrpCents,
            SourceImageUrls = product.SourceImageUrls,
            LeaseId = lease1.LeaseId,
            FencingVersion = lease1.FencingVersion
        });
        await h.EditLocks.ReleaseLeaseAsync(LockableRecordType.Job, job1.Id, lease1.LeaseId, lease1.FencingVersion);

        var run1 = await h.Processor.ProcessDueWorkItemsAsync();
        Assert.Equal(1, run1);
        Assert.Equal(1, fetchCalls);

        // 5. Assign same product to Job 2 -> reuse the same ImageAsset without re-downloading.
        var lease2 = await h.EditLocks.RequestModifyAsync(LockableRecordType.Job, job2.Id);
        var line2 = await h.Products.AddJobLineItemAsync(job2.Id, new UpsertJobLineItemRequest
        {
            ProductId = product.Id,
            Title = product.Name,
            SourceUrl = product.SupplierUrl,
            Currency = product.Currency,
            CostCents = product.CostCents,
            RrpCents = product.RrpCents,
            UnitSellPriceCents = product.RrpCents,
            SourceImageUrls = product.SourceImageUrls,
            LeaseId = lease2.LeaseId,
            FencingVersion = lease2.FencingVersion
        });
        await h.EditLocks.ReleaseLeaseAsync(LockableRecordType.Job, job2.Id, lease2.LeaseId, lease2.FencingVersion);

        var run2 = await h.Processor.ProcessDueWorkItemsAsync();
        Assert.Equal(1, run2);
        Assert.Equal(1, fetchCalls); // Not downloaded a second time!

        var assetCount = await h.Db.ImageAssets.CountAsync();
        Assert.Equal(1, assetCount);

        var job1Line = Assert.Single(await h.Products.ListJobLineItemsAsync(job1.Id));
        var job2Line = Assert.Single(await h.Products.ListJobLineItemsAsync(job2.Id));
        Assert.NotNull(job1Line.ImageAssetId);
        Assert.Equal(job1Line.ImageAssetId, job2Line.ImageAssetId);
        Assert.Equal([job1Line.ImageAssetId!.Value], job1Line.ImageAssetIds);
        Assert.Equal([job2Line.ImageAssetId!.Value], job2Line.ImageAssetIds);
    }

    [Fact]
    public async Task Processor_RespectsActiveJobEditLockAndRetriesWithoutDuplicatingImages()
    {
        var jpg = CreateImageBytes(800, 600, SKEncodedImageFormat.Jpeg);
        var fetchCalls = 0;
        var fetcher = new FakeSupplierImageFetcher(_ =>
        {
            fetchCalls++;
            return new FetchedSupplierImage(jpg, "image/jpeg");
        });

        await using var h = await CreateHarnessAsync(fetcher);
        var (client, job) = await CreateClientAndJobAsync(h, "Northstar", "Paddington Loft");

        // Human user holds the edit lease while creating the line item AND keeps holding it.
        var lease = await h.EditLocks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var lineItem = await h.Products.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            ClientId = client.Id,
            Title = "Linen Sofa",
            Currency = "AUD",
            CostCents = 100000,
            RrpCents = 180000,
            UnitSellPriceCents = 180000,
            SourceImageUrls = ["https://supplier.example/images/sofa.jpg"],
            LeaseId = lease.LeaseId,
            FencingVersion = lease.FencingVersion
        });

        var workId = ((ProcessLineItemImagesJobPayload)h.Scheduler.Scheduled[0].Payload).WorkId;

        // First run while human STILL holds the job edit lock:
        // Image is imported & associated, but JobLineItem.ImageAssetId is NOT mutated without lock!
        var firstRun = await h.Processor.ProcessWorkItemAsync(workId);
        Assert.Equal("RetryPending", firstRun.State);
        Assert.Equal(1, firstRun.ImportedCount);
        Assert.False(firstRun.PrimaryImageLinked);
        Assert.Equal(1, fetchCalls);

        var lineWhileLocked = await h.Db.JobLineItems.AsNoTracking().SingleAsync(l => l.Id == lineItem.Id);
        Assert.Null(lineWhileLocked.ImageAssetId);

        // Background processor must NOT remain queued behind the human editor.
        var queuedEntries = await h.Db.EditQueueEntries.CountAsync(q => q.RecordId == job.Id && q.State == "Waiting");
        Assert.Equal(0, queuedEntries);

        // Human releases lock and backoff elapses.
        await h.EditLocks.ReleaseLeaseAsync(LockableRecordType.Job, job.Id, lease.LeaseId, lease.FencingVersion);
        _time.Advance(TimeSpan.FromSeconds(10));

        var secondRun = await h.Processor.ProcessDueWorkItemsAsync();
        Assert.Equal(1, secondRun);
        Assert.Equal(1, fetchCalls); // Still fetched only once!

        var assetCount = await h.Db.ImageAssets.CountAsync();
        Assert.Equal(1, assetCount);

        var lineAfterRelease = Assert.Single(await h.Products.ListJobLineItemsAsync(job.Id));
        Assert.NotNull(lineAfterRelease.ImageAssetId);
        var finalWork = await h.Db.LineItemImageImportWork.AsNoTracking().SingleAsync(w => w.Id == workId);
        Assert.Equal("Completed", finalWork.State);
        Assert.True(finalWork.PrimaryImageLinked);
    }

    [Fact]
    public async Task Processor_CancelsWorkIfInitiatingUserLosesImageLibraryPermission()
    {
        var fetchCalls = 0;
        var fetcher = new FakeSupplierImageFetcher(_ =>
        {
            fetchCalls++;
            return new FetchedSupplierImage(CreateImageBytes(400, 400, SKEncodedImageFormat.Jpeg), "image/jpeg");
        });

        await using var h = await CreateHarnessAsync(fetcher);
        var (client, job) = await CreateClientAndJobAsync(h, "Studio", "Coogee Villa");

        // Create a designer user with ImageLibrary: Alter + Jobs/LineItems/Clients grants.
        var role = new RoleEntity { Id = h.Ids.NewId(), Name = "Temp Importer", IsFullAccess = false };
        h.Db.Roles.Add(role);
        var imagePerm = new RolePermissionEntity { Id = h.Ids.NewId(), RoleId = role.Id, ModuleKey = ModuleKeys.ImageLibrary, AccessLevel = AccessLevel.Alter };
        h.Db.RolePermissions.AddRange(
            imagePerm,
            new RolePermissionEntity { Id = h.Ids.NewId(), RoleId = role.Id, ModuleKey = ModuleKeys.Clients, AccessLevel = AccessLevel.Read },
            new RolePermissionEntity { Id = h.Ids.NewId(), RoleId = role.Id, ModuleKey = ModuleKeys.Jobs, AccessLevel = AccessLevel.Alter },
            new RolePermissionEntity { Id = h.Ids.NewId(), RoleId = role.Id, ModuleKey = ModuleKeys.JobLineItems, AccessLevel = AccessLevel.Alter });
        var user = new UserEntity
        {
            Id = h.Ids.NewId(),
            Email = "designer@lavari.test",
            NormalizedEmail = "DESIGNER@LAVARI.TEST",
            DisplayName = "Designer",
            PasswordHash = "hash",
            IsActive = true
        };
        h.Db.Users.Add(user);
        h.Db.UserRoles.Add(new UserRoleEntity { Id = h.Ids.NewId(), UserId = user.Id, RoleId = role.Id });
        await h.Db.SaveChangesAsync();

        // Act as the designer to add the line item with supplier images.
        var designerGrants = await h.Auth.LoadEffectivePermissionsAsync(user.Id);
        h.Actor.Initialize("corr-designer", true, user.Id, user.DisplayName, "sess-designer", false, designerGrants);

        var lease = await h.EditLocks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        await h.Products.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            ClientId = client.Id,
            Title = "Wall Sconce",
            Currency = "AUD",
            CostCents = 10000,
            RrpCents = 20000,
            UnitSellPriceCents = 20000,
            SourceImageUrls = ["https://supplier.example/images/sconce.jpg"],
            LeaseId = lease.LeaseId,
            FencingVersion = lease.FencingVersion
        });
        await h.EditLocks.ReleaseLeaseAsync(LockableRecordType.Job, job.Id, lease.LeaseId, lease.FencingVersion);

        var workId = ((ProcessLineItemImagesJobPayload)h.Scheduler.Scheduled[0].Payload).WorkId;

        // Revoke ImageLibrary permission before background work executes!
        h.SetAdminActor();
        imagePerm.AccessLevel = AccessLevel.None;
        await h.Db.SaveChangesAsync();

        var result = await h.Processor.ProcessWorkItemAsync(workId);
        Assert.Equal("Cancelled", result.State);
        Assert.Equal(0, result.ImportedCount);
        Assert.Equal(0, fetchCalls);
        Assert.Equal(0, await h.Db.ImageAssets.CountAsync());
    }

    [Fact]
    public async Task Processor_HandlesPartialFailuresAndRetriesTransientErrorsIdempotently()
    {
        var jpg1 = CreateImageBytes(600, 600, SKEncodedImageFormat.Jpeg);
        var jpg2 = CreateImageBytes(700, 500, SKEncodedImageFormat.Jpeg);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var fetcher = new FakeSupplierImageFetcher(uri =>
        {
            counts[uri.AbsoluteUri] = counts.GetValueOrDefault(uri.AbsoluteUri) + 1;
            return uri.AbsoluteUri switch
            {
                "https://supplier.example/images/one.jpg" => new FetchedSupplierImage(jpg1, "image/jpeg"),
                "https://supplier.example/images/flaky.jpg" when counts[uri.AbsoluteUri] == 1 =>
                    throw new ExternalIntegrationServiceException("Temporary 503"),
                "https://supplier.example/images/flaky.jpg" => new FetchedSupplierImage(jpg2, "image/jpeg"),
                "https://supplier.example/images/missing.jpg" =>
                    throw new ValidationServiceException("HTTP 404", ErrorCodes.InvalidImageUpload),
                _ => throw new ValidationServiceException("Unexpected", ErrorCodes.InvalidImageUpload)
            };
        });

        await using var h = await CreateHarnessAsync(fetcher);
        var (client, job) = await CreateClientAndJobAsync(h, "Coastal", "Manly House");

        var lease = await h.EditLocks.RequestModifyAsync(LockableRecordType.Job, job.Id);
        var lineItem = await h.Products.AddJobLineItemAsync(job.Id, new UpsertJobLineItemRequest
        {
            ClientId = client.Id,
            Title = "Pendant Lamp",
            Currency = "AUD",
            CostCents = 25000,
            RrpCents = 45000,
            UnitSellPriceCents = 45000,
            SourceImageUrls =
            [
                "https://supplier.example/images/one.jpg",
                "https://supplier.example/images/flaky.jpg",
                "https://supplier.example/images/missing.jpg"
            ],
            LeaseId = lease.LeaseId,
            FencingVersion = lease.FencingVersion
        });
        await h.EditLocks.ReleaseLeaseAsync(LockableRecordType.Job, job.Id, lease.LeaseId, lease.FencingVersion);

        var workId = ((ProcessLineItemImagesJobPayload)h.Scheduler.Scheduled[0].Payload).WorkId;

        var attempt1 = await h.Processor.ProcessWorkItemAsync(workId);
        Assert.Equal("RetryPending", attempt1.State);
        Assert.Equal(1, attempt1.ImportedCount);
        Assert.Equal(2, attempt1.FailedCount);
        Assert.True(attempt1.PrimaryImageLinked);

        // Advance time past backoff and retry: one.jpg and missing.jpg must NOT be re-fetched.
        _time.Advance(TimeSpan.FromSeconds(30));
        var attempt2 = await h.Processor.ProcessWorkItemAsync(workId);
        Assert.Equal("CompletedWithErrors", attempt2.State);
        Assert.Equal(2, attempt2.ImportedCount);
        Assert.Equal(1, attempt2.FailedCount);

        Assert.Equal(1, counts["https://supplier.example/images/one.jpg"]);
        Assert.Equal(2, counts["https://supplier.example/images/flaky.jpg"]);
        Assert.Equal(1, counts["https://supplier.example/images/missing.jpg"]);

        var updated = Assert.Single(await h.Products.ListJobLineItemsAsync(job.Id));
        Assert.Equal(2, updated.ImageAssetIds.Count);
        Assert.NotNull(updated.ImageAssetId);
    }

    [Fact]
    public async Task EndToEnd_TickerQTaskProcessor_ImportsSupplierImageAndLinksLineItemOverHttp()
    {
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"lavari-tickerq-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var jpegBytes = CreateImageBytes(2000, 1500, SKEncodedImageFormat.Jpeg);

        try
        {
            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseEnvironment("Development");
                    builder.ConfigureAppConfiguration((_, config) =>
                    {
                        config.AddInMemoryCollection(new Dictionary<string, string?>
                        {
                            ["Lavari:DatabasePath"] = Path.Combine(tempRoot, "tickerq.db"),
                            ["Lavari:StorageRoot"] = Path.Combine(tempRoot, "storage"),
                            ["Lavari:DataProtectionKeysPath"] = Path.Combine(tempRoot, "keys"),
                            ["Lavari:SeedDevelopmentSuperAdmin"] = "true",
                            ["Lavari:DisableTickerQ"] = "false"
                        });
                    });
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<ISupplierImageFetcher>();
                        services.AddSingleton<ISupplierImageFetcher>(
                            new FakeSupplierImageFetcher(_ => new FetchedSupplierImage(jpegBytes, "image/jpeg")));
                    });
                });

            using var admin = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true
            });

            var login = await admin.PostAsJsonAsync("/api/auth/login", new LoginRequest
            {
                Email = DatabaseSeeder.DefaultDevSuperAdminEmail,
                Password = DatabaseSeeder.DefaultDevSuperAdminPassword
            });
            login.EnsureSuccessStatusCode();
            using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
            admin.DefaultRequestHeaders.Add("X-CSRF-TOKEN", loginDoc.RootElement.GetProperty("csrfToken").GetString()!);

            var client = await (await admin.PostAsJsonAsync("/api/clients", new UpsertClientRequest { Name = "TickerQ Client" }))
                .Content.ReadFromJsonAsync<ClientDto>(jsonOpts);
            var group = await (await admin.PostAsJsonAsync("/api/job-groups", new UpsertJobGroupRequest
            {
                ClientId = client!.Id,
                Name = "TickerQ Group"
            })).Content.ReadFromJsonAsync<JobGroupDto>(jsonOpts);
            var job = await (await admin.PostAsJsonAsync("/api/jobs", new UpsertJobRequest
            {
                JobGroupId = group!.Id,
                Name = "TickerQ Job",
                Status = "Active",
                TimeZoneIana = "Australia/Sydney",
                DefaultCurrency = "AUD"
            })).Content.ReadFromJsonAsync<JobDto>(jsonOpts);

            var lease = await (await admin.PostAsJsonAsync("/api/locks/modify", new EditLockActionRequest
            {
                RecordType = LockableRecordType.Job,
                RecordId = job!.Id
            })).Content.ReadFromJsonAsync<EditLockStatusDto>(jsonOpts);
            Assert.True(lease!.IsHeldByCurrentSession);

            var lineResp = await admin.PostAsJsonAsync($"/api/jobs/{job.Id}/line-items", new UpsertJobLineItemRequest
            {
                ClientId = client.Id,
                Title = "TickerQ Marble Table",
                SourceUrl = "https://supplier.example/products/marble-table",
                Currency = "AUD",
                CostCents = 80000,
                RrpCents = 149900,
                UnitSellPriceCents = 149900,
                SourceImageUrls = ["https://supplier.example/images/marble-table.jpg"],
                LeaseId = lease.LeaseId,
                FencingVersion = lease.FencingVersion
            });
            lineResp.EnsureSuccessStatusCode();

            (await admin.PostAsJsonAsync("/api/locks/release", new EditLockActionRequest
            {
                RecordType = LockableRecordType.Job,
                RecordId = job.Id,
                LeaseId = lease.LeaseId,
                FencingVersion = lease.FencingVersion
            })).EnsureSuccessStatusCode();

            // Wait for the real TickerQ background task processor to import and link the image.
            JobLineItemDto? linked = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var items = await admin.GetFromJsonAsync<List<JobLineItemDto>>($"/api/jobs/{job.Id}/line-items", jsonOpts);
                linked = items?.SingleOrDefault();
                if (linked?.ImageAssetId is not null && linked.ImageAssetIds.Count == 1)
                {
                    break;
                }
                await Task.Delay(200);
            }

            Assert.NotNull(linked);
            Assert.NotNull(linked!.ImageAssetId);
            Assert.Equal([linked.ImageAssetId!.Value], linked.ImageAssetIds);

            var library = await admin.GetFromJsonAsync<PagedResult<ImageAssetDto>>($"/api/images?jobId={job.Id}", jsonOpts);
            var asset = Assert.Single(library!.Items);
            Assert.Equal(linked.ImageAssetId, asset.Id);
            Assert.Equal(2000, asset.Width);
            Assert.Equal(1500, asset.Height);
            Assert.Equal(720, asset.ThumbWidth);
            Assert.Equal(540, asset.ThumbHeight);

            var contentResp = await admin.GetAsync($"/api/images/{asset.Id}/content");
            contentResp.EnsureSuccessStatusCode();
            Assert.Equal("image/jpeg", contentResp.Content.Headers.ContentType?.MediaType);
            Assert.NotEmpty(await contentResp.Content.ReadAsByteArrayAsync());

            var thumbResp = await admin.GetAsync($"/api/images/{asset.Id}/content?thumb=true");
            thumbResp.EnsureSuccessStatusCode();
            Assert.Equal("image/jpeg", thumbResp.Content.Headers.ContentType?.MediaType);
            Assert.NotEmpty(await thumbResp.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private async Task<(ClientDto Client, JobDto Job)> CreateClientAndJobAsync(Harness h, string clientName, string jobName)
    {
        var client = await h.ClientsJobs.CreateClientAsync(new UpsertClientRequest { Name = clientName });
        var group = await h.ClientsJobs.CreateJobGroupAsync(new UpsertJobGroupRequest { ClientId = client.Id, Name = "Projects" });
        var job = await h.ClientsJobs.CreateJobAsync(new UpsertJobRequest
        {
            JobGroupId = group.Id,
            Name = jobName,
            Status = "Active",
            TimeZoneIana = "Australia/Sydney",
            DefaultCurrency = "AUD"
        });
        return (client, job);
    }

    private async Task<Harness> CreateHarnessAsync(ISupplierImageFetcher imageFetcher)
    {
        var actor = new HttpCurrentActorContext();
        actor.SetSystemPrincipal("Test Seeder");

        var ids = new TimeOrderedIdGenerator(_time);
        var opts = new DbContextOptionsBuilder<LavariDbContext>().UseSqlite(_connection).Options;
        var db = new LavariDbContext(opts, _time, actor, ids);
        await db.Database.MigrateAsync();

        var fileStore = new LocalPrivateFileStore(Options.Create(new LavariStorageOptions { StorageRoot = _tempDir }), ids, _time);
        var hasher = new Pbkdf2PasswordHasher();
        var cache = new AppCacheService(Options.Create(new AppCacheOptions()), _time);
        var perms = new PermissionEvaluator(actor);
        var imgProc = new SkiaImageProcessingService();
        var scheduler = new RecordingScheduler();

        var seeder = new DatabaseSeeder(db, hasher, fileStore, ids, NullLogger<DatabaseSeeder>.Instance);
        await seeder.SeedAsync(true, null, null, null);

        var auth = new AuthService(db, hasher);
        var adminUser = await db.Users.FirstAsync(u => u.Email == DatabaseSeeder.DefaultDevSuperAdminEmail);
        var adminGrants = await auth.LoadEffectivePermissionsAsync(adminUser.Id);
        void SetAdminActor() => actor.Initialize("corr-admin", true, adminUser.Id, adminUser.DisplayName, "sess-admin", true, adminGrants);
        SetAdminActor();

        var notifier = new NullRealtimeNotifier();
        var editLocks = new EditLockService(db, actor, perms, _time, ids, notifier);
        var clientsJobs = new ClientAndJobService(db, actor, perms, editLocks, cache, _time, ids, notifier);
        var images = new ImageLibraryService(db, actor, perms, imgProc, fileStore, _time, ids);
        var products = new ProductAndLineItemService(db, actor, perms, editLocks, cache, _time, ids, scheduler, NullLogger<ProductAndLineItemService>.Instance);
        var mediaAuth = new SupplierMediaAuthorization(db, auth);
        var processor = new LineItemImageImportProcessor(
            db, mediaAuth, actor, imageFetcher, images, editLocks, notifier, scheduler, _time, ids,
            NullLogger<LineItemImageImportProcessor>.Instance);
        var productImageProcessor = new SupplierProductImageImportProcessor(
            db, mediaAuth, actor, imageFetcher, images, notifier, scheduler, _time, ids,
            NullLogger<SupplierProductImageImportProcessor>.Instance);

        var aiAuth = new SupplierAiAuthorization(db, auth);
        var spendReservations = new SupplierAiSpendReservations(db, actor, perms, aiAuth, _time, ids);
        var services = new ServiceCollection().BuildServiceProvider();
        var integrations = new IntegrationService(
            db, actor, perms, Options.Create(new LavariIntegrationsOptions()), ids, products,
            aiAuth, spendReservations, actor, services, _time, scheduler, NullLogger<IntegrationService>.Instance);

        return new Harness(db, actor, ids, auth, editLocks, clientsJobs, images, products, integrations, processor,
            productImageProcessor, scheduler, SetAdminActor);
    }

    private static byte[] CreateImageBytes(int width, int height, SKEncodedImageFormat format)
    {
        using var bmp = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(120, 140, 165));
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, 88);
        return data.ToArray();
    }

    private sealed class FakeSupplierImageFetcher(Func<Uri, FetchedSupplierImage> handler) : ISupplierImageFetcher
    {
        public Task<FetchedSupplierImage> FetchImageAsync(Uri imageUri, CancellationToken ct = default)
            => Task.FromResult(handler(imageUri));
    }

    private sealed record ScheduledCall(string FunctionName, object Payload, DateTimeOffset ExecuteAtUtc);

    private sealed class RecordingScheduler : IBackgroundJobScheduler
    {
        public List<ScheduledCall> Scheduled { get; } = [];

        public Task<Guid> ScheduleOneTimeAsync<TPayload>(
            string functionName, TPayload payload, DateTimeOffset executeAtUtc, string? description = null, CancellationToken ct = default)
            where TPayload : notnull
        {
            Scheduled.Add(new ScheduledCall(functionName, payload, executeAtUtc));
            return Task.FromResult(Guid.NewGuid());
        }

        public Task<Guid> EnqueueImmediateAsync<TPayload>(
            string functionName, TPayload payload, string? description = null, CancellationToken ct = default)
            where TPayload : notnull
            => ScheduleOneTimeAsync(functionName, payload, DateTimeOffset.UtcNow, description, ct);
    }

    private sealed class ManualTime(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed record Harness(
        LavariDbContext Db,
        HttpCurrentActorContext Actor,
        IIdGenerator Ids,
        IAuthService Auth,
        IEditLockService EditLocks,
        IClientAndJobService ClientsJobs,
        IImageLibraryService Images,
        IProductAndLineItemService Products,
        IIntegrationService Integrations,
        ILineItemImageImportProcessor Processor,
        ISupplierProductImageImportProcessor ProductImageProcessor,
        RecordingScheduler Scheduler,
        Action SetAdminActor) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
