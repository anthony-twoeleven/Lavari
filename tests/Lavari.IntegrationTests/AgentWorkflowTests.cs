using System.Collections.Immutable;
using System.Text.Json;
using Lavari.Api.Security;
using Lavari.Application.Abstractions;
using Lavari.Application.Locking;
using Lavari.Application.Services;
using Lavari.Contracts.Agent;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure;
using Lavari.Infrastructure.Agent;
using Lavari.Infrastructure.Locking;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class AgentWorkflowTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lavari-agent-test-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedModel _model = new();
    private ServiceProvider _provider = null!;
    private IServiceScope _scope = null!;
    private LavariDbContext _db = null!;
    private HttpCurrentActorContext _actor = null!;
    private AgentService _agent = null!;
    private Guid _userId;
    private Guid _jobId;
    private Guid _groupId;
    private Guid _itemId;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lavari:DatabasePath"] = Path.Combine(_root, "test.db"),
            ["Lavari:StorageRoot"] = Path.Combine(_root, "files"),
            ["Lavari:Agent:Enabled"] = "true", ["Lavari:Agent:Model"] = "test-model"
        }).Build();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<IConfiguration>(config);
        registrations.AddScoped<HttpCurrentActorContext>();
        registrations.AddScoped<ICurrentActorContext>(sp => sp.GetRequiredService<HttpCurrentActorContext>());
        registrations.AddScoped<ICurrentActorContextScope>(sp => sp.GetRequiredService<HttpCurrentActorContext>());
        registrations.AddSingleton<IRealtimeNotifier, NullRealtimeNotifier>();
        registrations.AddLavariInfrastructure(config, enableTickerQ: false);
        registrations.RemoveAll<IAgentModelProvider>();
        registrations.AddSingleton<IAgentModelProvider>(_model);
        _provider = registrations.BuildServiceProvider();
        _scope = _provider.CreateScope();
        _db = _scope.ServiceProvider.GetRequiredService<LavariDbContext>();
        _actor = _scope.ServiceProvider.GetRequiredService<HttpCurrentActorContext>();
        _actor.SetSystemPrincipal("Test Seeder");
        await _db.Database.MigrateAsync();
        await _scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync(true, null, null, null);
        _userId = await _db.Users.Where(u => u.Email == DatabaseSeeder.DefaultDevSuperAdminEmail).Select(u => u.Id).SingleAsync();
        await SignInAsync(_userId);
        var client = new ClientEntity { Id = Guid.NewGuid(), Name = "Test client" };
        var group = new JobGroupEntity { Id = Guid.NewGuid(), ClientId = client.Id, Name = "Test group" };
        var job = new JobEntity { Id = Guid.NewGuid(), ClientId = client.Id, JobGroupId = group.Id, Name = "Job 1" };
        var item = new JobLineItemEntity
        {
            Id = Guid.NewGuid(), JobId = job.Id, Title = "Fake flowers", Sku = "FLOWERS-20",
            QuantityMilli = 20000, SelectedAttributesJson = """[{"key":"colour","label":"Colour","value":"white","valueType":"text"}]""",
            CostCents = 1250, RrpCents = 2200, UnitSellPriceCents = 2000, RequirementsNote = "White flowers only", Notes = "Reusable"
        };
        _db.AddRange(client, group, job, item, new LineItemProcurementEntity
        {
            Id = Guid.NewGuid(), JobLineItemId = item.Id, IsProcured = true, IsUnavailable = false, ProcurementNotes = "Already received"
        });
        await _db.SaveChangesAsync();
        _jobId = job.Id; _groupId = group.Id; _itemId = item.Id;
        _db.ChangeTracker.Clear();
        _agent = _scope.ServiceProvider.GetRequiredService<AgentService>();
    }

    private async Task SignInAsync(Guid id)
    {
        var grants = await _scope.ServiceProvider.GetRequiredService<IAuthService>().LoadEffectivePermissionsAsync(id);
        _actor.Initialize("test-agent", true, id, "Test user", "test-session",
            grants.Values.All(v => v == AccessLevel.Delete), grants);
    }

    private UpsertJobRequest NewJob(string name = "Job 2") => new()
    {
        Name = name, JobGroupId = _groupId, Status = "Active", TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD"
    };

    private AgentTransferRequest Transfer() => new()
    {
        SourceLineItemId = _itemId, NewJob = NewJob(), QuantityMilli = 10000, CopyProcurementState = true
    };

    private async Task<(Guid Run, AgentPlanDto Plan)> ProposeAsync(AgentTransferRequest? transfer = null)
    {
        // Direct proposal service calls still enforce the same application authority.
        var conversation = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(conversation.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Transfer ten fake flowers", ProviderConsent = true
        });
        var plan = await _agent.ProposeTransferAsync(run.Id, transfer ?? Transfer());
        var entity = await _db.AgentRuns.SingleAsync(r => r.Id == run.Id);
        entity.State = "Completed";
        await _db.SaveChangesAsync();
        return (run.Id, plan);
    }

    private async Task<AgentPlanDto> ProposeActionAsync(Func<Guid, Task<AgentPlanDto>> propose)
    {
        var c = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Review this change", ProviderConsent = true
        });
        var plan = await propose(run.Id);
        (await _db.AgentRuns.SingleAsync(r => r.Id == run.Id)).State = "Completed";
        await _db.SaveChangesAsync();
        return plan;
    }

    [Fact]
    public void MigrationSnapshot_MatchesCurrentModel()
        => Assert.False(_db.Database.HasPendingModelChanges());

    [Fact]
    public async Task AddItem_RequiresApproval_AndCompensatesWithSoftDeletion()
    {
        var plan = await ProposeActionAsync(run => _agent.ProposeLineItemAsync(run, new AgentLineItemRequest
        {
            JobId = _jobId, Item = new UpsertJobLineItemRequest
            {
                Title = "Vase", QuantityMilli = 2000, Currency = "AUD", UnitSellPriceCents = 1350
            }
        }));
        Assert.Equal(1, await _db.JobLineItems.CountAsync());
        var approved = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        var preview = await _agent.PreviewRevertAsync(plan.Id);
        Assert.True(preview.CanRevert, preview.Blocker);
        Assert.Equal(2, await _db.JobLineItems.CountAsync());
        await _agent.RevertAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = approved.ConcurrencyToken, Reason = "Vase not needed" });
        Assert.Equal(1, await _db.JobLineItems.CountAsync());
        Assert.Equal(2, await _db.JobLineItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task UpdateItem_RestoresAllOriginalFields_WithoutRewritingFinancialSnapshots()
    {
        var original = await _db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id == _itemId);
        var plan = await ProposeActionAsync(run => _agent.ProposeLineItemAsync(run, new AgentLineItemRequest
        {
            JobId = _jobId, LineItemId = _itemId, Item = new UpsertJobLineItemRequest
            {
                Title = "Pink flowers", QuantityMilli = 4000, Currency = "AUD", Sku = "PINK",
                CostCents = 2400, UnitSellPriceCents = 5000, RequirementsNote = "Pink", Notes = "New notes",
                ConcurrencyToken = original.ConcurrencyToken
            }
        }));
        var applied = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        Assert.Equal("Pink flowers", (await _db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id == _itemId)).Title);
        await _agent.RevertAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = applied.ConcurrencyToken, Reason = "Restore original design" });
        var restored = await _db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id == _itemId);
        Assert.Equal(original.Title, restored.Title);
        Assert.Equal(original.QuantityMilli, restored.QuantityMilli);
        Assert.Equal(original.Sku, restored.Sku);
        Assert.Equal(original.SelectedAttributesJson, restored.SelectedAttributesJson);
        Assert.Equal(original.CostCents, restored.CostCents);
        Assert.Equal(original.UnitSellPriceCents, restored.UnitSellPriceCents);
        Assert.Equal(original.RequirementsNote, restored.RequirementsNote);
        Assert.Equal(original.Notes, restored.Notes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Procurement_CompensatesExistingOrNewIndicators(bool newIndicators)
    {
        var original = await _db.LineItemProcurements.SingleAsync(p => p.JobLineItemId == _itemId);
        var itemId = _itemId;
        if (newIndicators)
        {
            itemId = Guid.NewGuid();
            _db.JobLineItems.Add(new JobLineItemEntity { Id = itemId, JobId = _jobId, Title = "New flowers", QuantityMilli = 20000 });
            await _db.SaveChangesAsync();
        }
        var plan = await ProposeActionAsync(run => _agent.ProposeProcurementAsync(run, new AgentProcurementRequest
        {
            LineItemId = itemId, State = new UpdateLineItemProcurementRequest
            {
                IsProcured = false, IsUnavailable = true, UnavailableReason = "Out of stock",
                ConcurrencyToken = newIndicators ? null : original.ConcurrencyToken
            }
        }));
        var applied = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        Assert.True((await _db.LineItemProcurements.SingleAsync(p => p.JobLineItemId == itemId)).IsUnavailable);
        await _agent.RevertAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = applied.ConcurrencyToken, Reason = "Stock corrected" });
        Assert.Equal(20000, (await _db.JobLineItems.SingleAsync(i => i.Id == _itemId)).QuantityMilli);
        if (newIndicators) Assert.False(await _db.LineItemProcurements.AnyAsync(p => p.JobLineItemId == itemId));
        else
        {
            var restored = await _db.LineItemProcurements.SingleAsync(p => p.JobLineItemId == _itemId);
            Assert.True(restored.IsProcured);
            Assert.False(restored.IsUnavailable);
            Assert.Equal("Already received", restored.ProcurementNotes);
        }
    }

    [Fact]
    public async Task RevertPreview_DetectsDrift_WithoutMutatingRecordsOrAcquiringLeases()
    {
        var (_, plan) = await ProposeAsync();
        await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        var source = await _db.JobLineItems.SingleAsync(i => i.Id == _itemId);
        source.Notes = "Later human edit";
        await _db.SaveChangesAsync();
        var audits = await _db.AuditEntries.CountAsync();
        var preview = await _agent.PreviewRevertAsync(plan.Id);
        Assert.False(preview.CanRevert);
        Assert.NotNull(preview.Blocker);
        Assert.Equal(audits, await _db.AuditEntries.CountAsync());
        Assert.Equal(10000, source.QuantityMilli);
        Assert.False(await _db.EditLeases.AnyAsync(l => l.State == "Active"));
    }

    [Theory]
    [InlineData("""{"blocks":[{"type":"text","text":"missing version"}]}""")]
    [InlineData("""{"schemaVersion":1,"blocks":[null]}""")]
    [InlineData("""{"schemaVersion":1,"blocks":[{"type":"key_value","values":[null]}]}""")]
    [InlineData("""{"schemaVersion":1,"blocks":[{"type":"key_value","values":[{"label":null,"value":null}]}]}""")]
    [InlineData("""{"schemaVersion":1,"blocks":[{"type":"links","links":[null]}]}""")]
    public void StructuredResponse_RejectsNullOrIncompleteBlobs(string json)
        => Assert.Throws<ExternalIntegrationServiceException>(() => AgentService.ValidateResponse(json, [], [], []));

    [Fact]
    public async Task ReservationLimit_RemainsEnforcedAfterCancellation()
    {
        var c = await _agent.CreateConversationAsync();
        for (var i = 0; i < 5; i++)
        {
            var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest
            {
                ClientRequestId = Guid.NewGuid(), Question = "Find flowers", ProviderConsent = true
            });
            await _agent.CancelAsync(run.Id);
        }
        await Assert.ThrowsAsync<ConflictServiceException>(() => _agent.SubmitAsync(c.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Find flowers again", ProviderConsent = true
        }));
        Assert.Equal(500, await _db.AgentRuns.SumAsync(r => r.ReservedCents));
    }

    [Fact]
    public async Task Runtime_RevokedToolPermissionDuringModelCall_DoesNotSaveAnswer()
    {
        _model.Steps.Enqueue(_ => Call("job_line_items_list", new { jobId = _jobId }));
        _model.Steps.Enqueue(_ =>
        {
            var grant = _db.RolePermissions.Single(p => p.Role.Name == AgentAuthorization.RoleName && p.ModuleKey == ModuleKeys.JobLineItems);
            grant.AccessLevel = AccessLevel.None;
            _db.SaveChanges();
            return Answer(new AgentResponseDto { Blocks = [new AgentBlockDto { Type = "text", Text = "These flowers are reusable." }] });
        });
        var c = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Find flowers", ProviderConsent = true,
            PageContext = new AgentPageContextDto { PageKind = "JobDetail", JobId = _jobId }
        });
        await _scope.ServiceProvider.GetRequiredService<IAgentRunProcessor>().ProcessNextAsync();
        var stored = await _db.AgentRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        Assert.Equal("Failed", stored.State);
        Assert.Null(stored.ResponseJson);
    }

    [Fact]
    public async Task Runtime_ProposesTransfer_ThenHumanApprovesAndReverts()
    {
        _model.Steps.Enqueue(_ => Call("job_line_items_list", new { jobId = _jobId }));
        _model.Steps.Enqueue(_ => Call("transfer_line_item", new
        {
            sourceLineItemId = _itemId, quantityMilli = 10000, copyProcurementState = true,
            newJob = new { jobGroupId = _groupId, name = "Job 2", status = "Active",
                timeZoneIana = "Australia/Sydney", defaultCurrency = "AUD", defaultHourlyRateCents = 0 }
        }));
        _model.Steps.Enqueue(req =>
        {
            var proposed = _db.AgentActionPlans.SingleOrDefault();
            Assert.True(proposed is not null, req.Contents.Last().Parts[0].GetRawText());
            var id = proposed.Id;
            return Answer(new AgentResponseDto { Blocks =
            [
                new AgentBlockDto { Type = "text", Text = "Review creating Job 2 and assigning the remaining ten flowers." },
                new AgentBlockDto { Type = "action_plan", PlanId = id }
            ] });
        });
        var c = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Use ten spare flowers on Job 2", ProviderConsent = true,
            PageContext = new AgentPageContextDto { PageKind = "JobDetail", JobId = _jobId }
        });
        await _scope.ServiceProvider.GetRequiredService<IAgentRunProcessor>().ProcessNextAsync();
        var result = await _agent.GetRunAsync(run.Id);
        Assert.True(result.State == "Completed", result.ErrorMessage);
        Assert.Equal(20000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
        var plan = Assert.Single(result.Plans);
        Assert.Equal(plan.Id, result.Response!.Blocks[1].PlanId);
        var applied = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        Assert.Equal(10000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
        var preview = await _agent.PreviewRevertAsync(plan.Id);
        Assert.True(preview.CanRevert, preview.Blocker);
        await _agent.RevertAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = applied.ConcurrencyToken, Reason = "Keep them on Job 1" });
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
        Assert.Equal(20000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
    }

    [Fact]
    public async Task Procurement_RejectsDeletedIndicatorsInsteadOfCreatingDuplicate()
    {
        var p = await _db.LineItemProcurements.SingleAsync(p => p.JobLineItemId == _itemId);
        p.DeletedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictServiceException>(() => ProposeActionAsync(run => _agent.ProposeProcurementAsync(run,
            new AgentProcurementRequest { LineItemId = _itemId, State = new UpdateLineItemProcurementRequest() })));
        Assert.Single(await _db.LineItemProcurements.IgnoreQueryFilters().ToListAsync());
        Assert.False(await _db.AgentActionPlans.AnyAsync());
    }

    [Fact]
    public async Task Transfer_ApprovalPreservesDetailsAndProcurement_ThenRevertsWithHistory()
    {
        var (_, proposed) = await ProposeAsync();
        Assert.Equal(20000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
        var executed = await _agent.ApproveAsync(proposed.Id, new AgentVersionRequest { ConcurrencyToken = proposed.ConcurrencyToken });
        Assert.Equal("Completed", executed.State);
        var source = await _db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id == _itemId);
        var copy = await _db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id != _itemId);
        Assert.Equal(10000, source.QuantityMilli);
        Assert.Equal(10000, copy.QuantityMilli);
        Assert.Equal(20000, checked(source.QuantityMilli + copy.QuantityMilli));
        Assert.Equal(source.Sku, copy.Sku);
        Assert.Equal(source.SelectedAttributesJson, copy.SelectedAttributesJson);
        Assert.Equal(source.CostCents, copy.CostCents);
        Assert.Equal(source.UnitSellPriceCents, copy.UnitSellPriceCents);
        Assert.Equal(source.RequirementsNote, copy.RequirementsNote);
        Assert.Equal(source.Notes, copy.Notes);
        Assert.True((await _db.LineItemProcurements.SingleAsync(p => p.JobLineItemId == copy.Id)).IsProcured);
        Assert.Empty(await _db.LineItemFinancialLinks.ToListAsync());
        var serviceId = await _db.Users.Where(u => u.Email == AgentAuthorization.PrincipalEmail).Select(u => u.Id).SingleAsync();
        var audit = await _db.AuditEntries.Where(a => a.AgentActionId == proposed.Id &&
            (a.EntityType == nameof(JobLineItemEntity) || a.EntityType == nameof(JobEntity) || a.EntityType == nameof(LineItemProcurementEntity))).ToListAsync();
        Assert.NotEmpty(audit);
        Assert.All(audit, a => { Assert.Equal(_userId, a.InitiatingUserId); Assert.Equal(serviceId.ToString("D"), a.ActorId); });
        Assert.Single(audit.Select(a => a.TransactionId).Distinct());
        var again = await _agent.ApproveAsync(proposed.Id, new AgentVersionRequest { ConcurrencyToken = proposed.ConcurrencyToken });
        Assert.Equal("Completed", again.State);
        Assert.Equal(2, await _db.JobLineItems.CountAsync());
        var reverted = await _agent.RevertAsync(proposed.Id, new AgentVersionRequest
        {
            ConcurrencyToken = executed.ConcurrencyToken, Reason = "Keep the spare flowers on Job 1 instead"
        });
        Assert.Equal("Reverted", reverted.State);
        Assert.Equal(20000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
        Assert.Equal(2, await _db.JobLineItems.IgnoreQueryFilters().CountAsync());
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
        Assert.Contains(await _db.AgentFailures.ToListAsync(), f => f.Category == "UserRevertedAction");
    }

    [Fact]
    public async Task Transfer_PreservesPrivateImageAsset_AndRevertsOnlyItsNewAssociation()
    {
        using var bitmap = new SKBitmap(16, 16);
        bitmap.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var uploaded = await _scope.ServiceProvider.GetRequiredService<IImageLibraryService>()
            .UploadAsync("Flowers", null, null, true, true, null, null, null, null, encoded.ToArray(), "image/png");
        (await _db.JobLineItems.SingleAsync(i => i.Id == _itemId)).ImageAssetId = uploaded.Id;
        await _db.SaveChangesAsync();
        var (_, plan) = await ProposeAsync();
        Assert.Equal(1, plan.Preview.GetProperty("preservesImageReferences").GetInt32());
        var applied = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        var copy = await _db.JobLineItems.SingleAsync(i => i.Id != _itemId);
        Assert.Equal(uploaded.Id, copy.ImageAssetId);
        Assert.Single(await _db.ImageAssociations.Where(a => a.JobLineItemId == copy.Id).ToListAsync());
        await _agent.RevertAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = applied.ConcurrencyToken, Reason = "Keep the original design" });
        Assert.True(await _db.ImageAssets.AnyAsync(i => i.Id == uploaded.Id));
        Assert.False(await _db.ImageAssociations.AnyAsync(a => a.JobLineItemId == copy.Id));
        Assert.Single(await _db.ImageAssociations.IgnoreQueryFilters().Where(a => a.JobLineItemId == copy.Id).ToListAsync());
    }

    [Fact]
    public async Task Transfer_LeavesIssuedFinancialDataAndQuoteExclusionsOnSourceOnly()
    {
        var source = await _db.JobLineItems.SingleAsync(i => i.Id == _itemId);
        var quote = new FinancialDocumentEntity
        {
            Id = Guid.NewGuid(), JobId = _jobId, DocumentType = FinancialDocumentType.Quote,
            DocumentNumber = "Q-EXISTING", Status = "Issued", IssuedAtUtc = DateTimeOffset.UtcNow, AppliedTotalCents = 44000
        };
        var line = new FinancialDocumentLineEntity
        {
            Id = Guid.NewGuid(), FinancialDocumentId = quote.Id, LineSourceType = FinancialLineSourceType.JobLineItem,
            SourceEntityId = source.Id, SourceEntityVersion = source.ConcurrencyToken,
            Title = source.Title, QuantityMilli = 20000, UnitPriceCents = 2000, LineTotalCents = 40000
        };
        _db.AddRange(quote, line, new LineItemFinancialLinkEntity
        {
            Id = Guid.NewGuid(), JobLineItemId = source.Id, FinancialDocumentId = quote.Id, SourceEntityVersion = source.ConcurrencyToken
        }, new LineItemQuoteSettingsEntity { Id = Guid.NewGuid(), JobLineItemId = source.Id, DoNotQuote = true });
        await _db.SaveChangesAsync();
        var version = quote.ConcurrencyToken;
        var (_, plan) = await ProposeAsync();
        var applied = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        var copy = await _db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id != _itemId);
        Assert.False(await _db.LineItemFinancialLinks.AnyAsync(l => l.JobLineItemId == copy.Id));
        Assert.False(await _db.LineItemQuoteSettings.AnyAsync(l => l.JobLineItemId == copy.Id));
        var savedQuote = await _db.FinancialDocuments.AsNoTracking().SingleAsync(q => q.Id == quote.Id);
        Assert.Equal(version, savedQuote.ConcurrencyToken);
        Assert.Equal(44000, savedQuote.AppliedTotalCents);
        Assert.Equal(20000, (await _db.FinancialDocumentLines.AsNoTracking().SingleAsync(l => l.Id == line.Id)).QuantityMilli);
        await _agent.RevertAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = applied.ConcurrencyToken, Reason = "Keep original quantities" });
        Assert.Equal(version, (await _db.FinancialDocuments.AsNoTracking().SingleAsync(q => q.Id == quote.Id)).ConcurrencyToken);
        Assert.True((await _db.LineItemQuoteSettings.SingleAsync(l => l.JobLineItemId == source.Id)).DoNotQuote);
    }

    [Fact]
    public async Task Transfer_RejectsStalePreview_WithoutCreatingPartialJob()
    {
        var (_, plan) = await ProposeAsync();
        var item = await _db.JobLineItems.SingleAsync(i => i.Id == _itemId);
        item.Notes = "Human edit after preview";
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictServiceException>(() => _agent.ApproveAsync(plan.Id,
            new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken }));
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
        Assert.Equal(20000, item.QuantityMilli);
        Assert.NotEmpty(await _db.AgentFailures.ToListAsync());
    }

    [Fact]
    public async Task Transfer_DoesNotStealEditLease()
    {
        var (_, plan) = await ProposeAsync();
        var lease = await _scope.ServiceProvider.GetRequiredService<IEditLockService>().RequestModifyAsync(LockableRecordType.Job, _jobId);
        await Assert.ThrowsAsync<ConflictServiceException>(() => _agent.ApproveAsync(plan.Id,
            new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken }));
        var held = await _db.EditLeases.AsNoTracking().SingleAsync(l => l.Id == lease.LeaseId);
        Assert.Equal("Active", held.State);
        Assert.Equal(_userId, held.ActorId);
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
    }

    [Fact]
    public async Task Transfer_AtomicAuditFailureLeavesOriginalQuantityAndNoJob()
    {
        var (_, plan) = await ProposeAsync();
        _db.SimulateAuditWriteFailure = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _agent.ApproveAsync(plan.Id,
            new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken }));
        _db.SimulateAuditWriteFailure = false;
        _db.ChangeTracker.Clear();
        Assert.Equal(20000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
        Assert.False(await _db.Jobs.AnyAsync(j => j.Name == "Job 2"));
    }

    [Fact]
    public async Task Revert_BlocksLaterItemEdits_AndAddedJobChildren()
    {
        var (_, plan) = await ProposeAsync();
        var executed = await _agent.ApproveAsync(plan.Id, new AgentVersionRequest { ConcurrencyToken = plan.ConcurrencyToken });
        var job2 = await _db.Jobs.SingleAsync(j => j.Name == "Job 2");
        _db.JobDates.Add(new JobDateEntity { Id = Guid.NewGuid(), JobId = job2.Id, Label = "Installation" });
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ConflictServiceException>(() => _agent.RevertAsync(plan.Id, new AgentVersionRequest
        {
            ConcurrencyToken = executed.ConcurrencyToken, Reason = "Changed mind"
        }));
        _db.ChangeTracker.Clear();
        Assert.Equal(10000, await _db.JobLineItems.Where(i => i.Id == _itemId).Select(i => i.QuantityMilli).SingleAsync());
        Assert.Equal("Completed", (await _db.AgentActionPlans.SingleAsync(p => p.Id == plan.Id)).State);
        Assert.True(await _db.Jobs.AnyAsync(j => j.Id == job2.Id));
    }

    [Fact]
    public async Task ConsentAndIdempotency_RejectDifferentReplay_AndPreserveBudget()
    {
        var c = await _agent.CreateConversationAsync();
        var req = new AgentMessageRequest { ClientRequestId = Guid.NewGuid(), Question = "Find my job", ProviderConsent = false };
        await Assert.ThrowsAsync<ValidationServiceException>(() => _agent.SubmitAsync(c.Id, req));
        req = req with { ProviderConsent = true };
        var first = await _agent.SubmitAsync(c.Id, req);
        var second = await _agent.SubmitAsync(c.Id, req);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, await _db.AgentRuns.CountAsync());
        await Assert.ThrowsAsync<ConflictServiceException>(() => _agent.SubmitAsync(c.Id, req with { Question = "Different question" }));
        await _agent.CancelAsync(first.Id);
        Assert.Equal(100, (await _db.AgentRuns.SingleAsync()).ReservedCents);
    }

    [Fact]
    public async Task PermissionIntersection_BlocksBroadPrincipal_AndUnauthorizedRead()
    {
        var role = await _db.Roles.SingleAsync(r => r.Name == AgentAuthorization.RoleName);
        role.IsFullAccess = true;
        await _db.SaveChangesAsync();
        var c = await _agent.CreateConversationAsync();
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => _agent.SubmitAsync(c.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Show jobs", ProviderConsent = true
        }));
        role.IsFullAccess = false;
        await _db.SaveChangesAsync();
        var user = new UserEntity { Id = Guid.NewGuid(), Email = "no-agent@example.test", NormalizedEmail = "NO-AGENT@EXAMPLE.TEST", DisplayName = "No grants" };
        _db.Users.Add(user); await _db.SaveChangesAsync();
        await SignInAsync(user.Id);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => _agent.ListConversationsAsync());
    }

    [Fact]
    public async Task Runtime_ReturnsStructuredBlocks_AndNeverExecutesProposalAutomatically()
    {
        _model.Steps.Enqueue(_ => Call("job_line_items_list", new { jobId = _jobId }));
        _model.Steps.Enqueue(_ => Answer(new AgentResponseDto { Blocks =
        [
            new AgentBlockDto { Type = "text", Text = "Found your fake flowers." },
            new AgentBlockDto { Type = "entity_ref", EntityType = "job_line_item", EntityId = _itemId },
            new AgentBlockDto { Type = "links", Links = [new AgentLinkDto { Label = "Open job", EntityType = "job", EntityId = _jobId }] }
        ] }));
        var c = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest
        {
            ClientRequestId = Guid.NewGuid(), Question = "Find fake flowers", ProviderConsent = true,
            PageContext = new AgentPageContextDto { PageKind = "JobDetail", JobId = _jobId }
        });
        await _scope.ServiceProvider.GetRequiredService<IAgentRunProcessor>().ProcessNextAsync();
        var result = await _agent.GetRunAsync(run.Id);
        Assert.True(result.State == "Completed", result.ErrorMessage);
        Assert.Equal(3, result.Response!.Blocks.Length);
        var row = result.Response.Blocks[1].Entity!;
        Assert.Equal(20000, row.LineItem!.QuantityMilli);
        Assert.Equal("FLOWERS-20", row.LineItem.Sku);
        Assert.StartsWith("/jobs/", result.Response.Blocks[2].Links[0].Url, StringComparison.Ordinal);
        Assert.Equal(20, result.InputTokens);
        Assert.Equal(10, result.OutputTokens);
        Assert.Contains(await _db.AgentTraces.ToListAsync(), t => t.Kind == "Tool" && t.Outcome == "Succeeded");
    }

    [Fact]
    public async Task Runtime_InvalidSchemaFailsExplicitly_AndRecordsFailure()
    {
        _model.Steps.Enqueue(_ => new AgentModelResponse
        {
            Content = new AgentModelContent("model", [JsonSerializer.SerializeToElement(new { text = "not JSON" })]),
            Calls = [], Text = "not JSON"
        });
        var c = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest { ClientRequestId = Guid.NewGuid(), Question = "Hello", ProviderConsent = true });
        await _scope.ServiceProvider.GetRequiredService<IAgentRunProcessor>().ProcessNextAsync();
        var result = await _agent.GetRunAsync(run.Id);
        Assert.Equal("Failed", result.State);
        Assert.Null(result.Response);
        Assert.NotNull(result.ErrorCode);
        Assert.NotEmpty(await _db.AgentFailures.ToListAsync());
    }

    [Fact]
    public void StructuredResponse_RejectsInventedEntities_UnsafeLinks_AndModelHydration()
    {
        var known = new[] { new AgentSource("job", _jobId, "version") };
        Assert.Throws<ExternalIntegrationServiceException>(() => AgentService.ValidateResponse(
            JsonSerializer.Serialize(new AgentResponseDto { Blocks = [new AgentBlockDto { Type = "entity_ref", EntityType = "job", EntityId = Guid.NewGuid() }] }, AgentService.Json), known, [], []));
        Assert.Throws<ExternalIntegrationServiceException>(() => AgentService.ValidateResponse(
            JsonSerializer.Serialize(new AgentResponseDto { Blocks = [new AgentBlockDto { Type = "links", Links = [new AgentLinkDto { Label = "Bad", Url = "javascript:alert(1)" }] }] }, AgentService.Json), known, ["javascript:alert(1)"], []));
        Assert.Throws<ExternalIntegrationServiceException>(() => AgentService.ValidateResponse(
            """{"schemaVersion":1,"blocks":[{"type":"text","text":"Safe","entity":{"entityType":"job","entityId":"00000000-0000-0000-0000-000000000001","title":"Invented","url":"/admin"}}]}""", known, [], []));
    }

    [Fact]
    public async Task Guidance_IsInactiveUntilReviewed_AndSearchesApprovedKnowledge()
    {
        var draft = await _agent.SaveGuidanceAsync(null, new AgentGuidanceRequest
        {
            Title = "Reusable flowers", Instruction = "Ask whether spare flowers are reusable.",
            ModuleKey = ModuleKeys.JobLineItems
        });
        Assert.False(draft.IsActive);
        await _agent.SaveGuidanceAsync(draft.Id, new AgentGuidanceRequest
        {
            Title = draft.Title, Instruction = draft.Instruction, ModuleKey = draft.ModuleKey,
            IsActive = true, ConcurrencyToken = draft.ConcurrencyToken
        });
        _model.Steps.Enqueue(req =>
        {
            Assert.Contains("spare flowers are reusable", req.Contents.Last().Parts[0].GetProperty("text").GetString());
            return Answer(new AgentResponseDto { Blocks = [new AgentBlockDto { Type = "text", Text = "Are the spare flowers reusable?" }] });
        });
        var c = await _agent.CreateConversationAsync();
        var run = await _agent.SubmitAsync(c.Id, new AgentMessageRequest { ClientRequestId = Guid.NewGuid(), Question = "Reuse flowers", ProviderConsent = true });
        await _scope.ServiceProvider.GetRequiredService<IAgentRunProcessor>().ProcessNextAsync();
        Assert.Equal("Completed", (await _agent.GetRunAsync(run.Id)).State);
        Assert.Contains(draft.Id.ToString(), (await _db.AgentRuns.SingleAsync(r => r.Id == run.Id)).AppliedGuidanceJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Recovery_DoesNotRepeatAnUncertainProviderCall()
    {
        var c = await _agent.CreateConversationAsync();
        var queued = await _agent.SubmitAsync(c.Id, new AgentMessageRequest { ClientRequestId = Guid.NewGuid(), Question = "Hello", ProviderConsent = true });
        var r = await _db.AgentRuns.SingleAsync(r => r.Id == queued.Id);
        r.State = "Running"; r.ClaimId = Guid.NewGuid(); r.ClaimExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        Assert.False(await _scope.ServiceProvider.GetRequiredService<IAgentRunProcessor>().ProcessNextAsync());
        var failed = await _agent.GetRunAsync(r.Id);
        Assert.Equal("Failed", failed.State);
        Assert.Equal("AGENT_INTERRUPTED", failed.ErrorCode);
        Assert.Equal(0, _model.CallCount);
    }

    private static AgentModelResponse Call(string name, object args)
    {
        var data = JsonSerializer.SerializeToElement(args, AgentService.Json);
        return new AgentModelResponse { Content = new AgentModelContent("model",
            [JsonSerializer.SerializeToElement(new { functionCall = new { name, args = data } })]),
            Calls = [new AgentFunctionCall(name, data)], InputTokens = 10, OutputTokens = 5 };
    }

    private static AgentModelResponse Answer(AgentResponseDto response)
    {
        var text = JsonSerializer.Serialize(response, AgentService.Json);
        return new AgentModelResponse { Content = new AgentModelContent("model", [JsonSerializer.SerializeToElement(new { text })]),
            Calls = [], Text = text, InputTokens = 10, OutputTokens = 5 };
    }

    private sealed class ScriptedModel : IAgentModelProvider
    {
        public Queue<Func<AgentModelRequest, AgentModelResponse>> Steps { get; } = new();
        public int CallCount { get; private set; }
        public Task<AgentModelResponse> GenerateAsync(AgentModelRequest request, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(Steps.Dequeue()(request));
        }
    }

    public async Task DisposeAsync()
    {
        _scope.Dispose();
        await _provider.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
