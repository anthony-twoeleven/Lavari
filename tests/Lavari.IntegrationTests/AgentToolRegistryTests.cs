using System.Reflection;
using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Contracts.Agent;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Agent;
using Lavari.Application.Security;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class AgentToolRegistryTests
{
    [Fact]
    public void Definitions_AreImmutableAndMarkOnlyProposalToolsAsActions()
    {
        var registry = CreateRegistry(new TestPermissions(AccessLevel.Read));
        var definitions = registry.Definitions;

        Assert.Equal(16, definitions.Length);
        Assert.Equal(16, definitions.Select(definition => definition.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            new[] { "create_job", "job_line_item_add", "job_line_item_update", "procurement_update", "transfer_line_item" },
            definitions.Where(definition => definition.ProposesAction).Select(definition => definition.Name).Order().ToArray());
        Assert.All(definitions, definition =>
            Assert.Contains(definition.Permissions, permission => permission.ModuleKey == ModuleKeys.AgentAssistant));
    }

    [Fact]
    public async Task ClientSearch_UsesFirstPageAndReturnsVersionedSourcesForAtMost25Records()
    {
        var clients = Enumerable.Range(1, 26).Select(index => Client(Guid.NewGuid(), $"Client {index}")).ToArray();
        PagedRequest? receivedRequest = null;
        var service = Proxy<IClientAndJobService>((method, args) =>
        {
            Assert.Equal(nameof(IClientAndJobService.ListClientsAsync), method.Name);
            receivedRequest = (PagedRequest)args![0]!;
            return Task.FromResult(new PagedResult<ClientDto>
            {
                Items = clients,
                TotalCount = clients.Length,
                Page = 1,
                PageSize = 25
            });
        });
        var registry = CreateRegistry(new TestPermissions(AccessLevel.Read), clients: service);

        var result = await registry.ExecuteAsync(Guid.NewGuid(), "clients_search", Json("""{"query":"studio"}"""));
        Assert.Equal("studio", receivedRequest!.Search);
        Assert.Equal(1, receivedRequest.Page);
        Assert.Equal(25, receivedRequest.PageSize);
        Assert.Equal(25, result.Data.GetProperty("items").GetArrayLength());
        Assert.Equal(25, result.Sources.Length);
        Assert.All(result.Sources, source => Assert.Equal("client", source.EntityType));
        Assert.Equal(clients[0].ConcurrencyToken, result.Sources[0].Version);
        Assert.False(result.Data.GetProperty("items")[0].TryGetProperty("email", out _));
    }

    [Theory]
    [InlineData("""{"query":"studio","unexpected":true}""")]
    [InlineData("""{"query":"first","query":"second"}""")]
    public async Task Execute_RejectsUnknownAndDuplicateArgumentProperties(string json)
    {
        var calls = 0;
        var service = Proxy<IClientAndJobService>((_, _) =>
        {
            calls++;
            throw new InvalidOperationException("Unexpected service call.");
        });
        var registry = CreateRegistry(new TestPermissions(AccessLevel.Read), clients: service);

        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            registry.ExecuteAsync(Guid.NewGuid(), "clients_search", Json(json)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Execute_DeniesMissingPermissionBeforeLoadingCallerSuppliedId()
    {
        var getCalls = 0;
        var service = Proxy<IClientAndJobService>((method, _) =>
        {
            if (method.Name == nameof(IClientAndJobService.GetJobAsync))
                getCalls++;
            throw new InvalidOperationException("Unexpected service call.");
        });
        var permissions = new TestPermissions(AccessLevel.Read,
            ModuleKeys.Clients, ModuleKeys.JobGroups);
        var registry = CreateRegistry(permissions, clients: service);

        await Assert.ThrowsAsync<ForbiddenServiceException>(() =>
            registry.ExecuteAsync(Guid.NewGuid(), "job_get", Json(
                $$"""{"jobId":"{{Guid.NewGuid():D}}"}""")));
        Assert.Equal(0, getCalls);
    }

    [Fact]
    public async Task Execute_AllowsAuthorizedCallerSuppliedIdWithoutPriorSearch()
    {
        var client = Client(Guid.NewGuid(), "Client");
        var serviceCalls = 0;
        var service = Proxy<IClientAndJobService>((method, _) =>
        {
            serviceCalls++;
            if (method.Name == nameof(IClientAndJobService.GetClientAsync))
                return Task.FromResult(client);
            if (method.Name == nameof(IClientAndJobService.ListJobGroupsAsync))
                return Task.FromResult<IReadOnlyList<JobGroupDto>>([]);
            throw new InvalidOperationException("Unexpected service call.");
        });
        var registry = CreateRegistry(
            new TestPermissions(AccessLevel.Read, ModuleKeys.Clients, ModuleKeys.JobGroups),
            clients: service);

        var result = await registry.ExecuteAsync(
            Guid.NewGuid(), "job_groups_list", Json($$"""{"clientId":"{{client.Id:D}}"}"""));
        Assert.Equal(client.Id, Assert.Single(result.Sources).EntityId);
        Assert.Equal(2, serviceCalls);
    }

    [Fact]
    public async Task JobGroupSearch_ReturnsOnlyHydratableSourceReferences()
    {
        var client = Client(Guid.NewGuid(), "Client");
        var group = new JobGroupDto
        {
            Id = Guid.NewGuid(),
            ClientId = client.Id,
            ClientName = client.Name,
            Name = "Renovations",
            ActiveJobCount = 1,
            ConcurrencyToken = "group-v1",
            IsDeleted = false
        };
        var service = Proxy<IClientAndJobService>((method, _) =>
        {
            if (method.Name == nameof(IClientAndJobService.ListClientsAsync))
                return Task.FromResult(new PagedResult<ClientDto>
                {
                    Items = [client],
                    TotalCount = 1,
                    Page = 1,
                    PageSize = 25
                });
            if (method.Name == nameof(IClientAndJobService.GetClientAsync))
                return Task.FromResult(client);
            if (method.Name == nameof(IClientAndJobService.ListJobGroupsAsync))
                return Task.FromResult<IReadOnlyList<JobGroupDto>>([group]);
            throw new InvalidOperationException("Unexpected service call.");
        });
        var registry = CreateRegistry(
            new TestPermissions(AccessLevel.Read, ModuleKeys.Clients, ModuleKeys.JobGroups),
            clients: service);
        var runId = Guid.NewGuid();

        await registry.ExecuteAsync(runId, "clients_search", Json("""{"query":"client"}"""));

        var result = await registry.ExecuteAsync(
            runId,
            "job_groups_list",
            Json($$"""{"clientId":"{{client.Id:D}}"}"""));

        Assert.Equal(group.Id.ToString(), result.Data.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(new[] { "client" }, result.Sources.Select(source => source.EntityType).ToArray());
    }

    [Fact]
    public async Task Execute_DeniesProcurementBeforeCallingServicesWithoutReadPermission()
    {
        var serviceCalls = 0;
        var clientService = Proxy<IClientAndJobService>((_, _) =>
        {
            serviceCalls++;
            throw new InvalidOperationException("Unexpected service call.");
        });
        var financialService = Proxy<IFinancialDocumentService>((_, _) =>
        {
            serviceCalls++;
            throw new InvalidOperationException("Unexpected service call.");
        });
        var registry = CreateRegistry(
            new TestPermissions(AccessLevel.Read, ModuleKeys.Jobs, ModuleKeys.Clients, ModuleKeys.JobGroups),
            clients: clientService,
            financialDocuments: financialService);

        await Assert.ThrowsAsync<ForbiddenServiceException>(() =>
            registry.ExecuteAsync(Guid.NewGuid(), "procurement_list", Json(
                $$"""{"jobId":"{{Guid.NewGuid():D}}"}""")));
        Assert.Equal(0, serviceCalls);
    }

    [Fact]
    public async Task SupplierSearch_ExposesOnlySafePublicHttpsLinks()
    {
        var supplier = new SupplierDto
        {
            Id = Guid.NewGuid(),
            Name = "Example Supplier",
            Links = string.Join('\n',
                "https://supplier.com/products/chair",
                "https://user:password@supplier.com/private",
                "https://supplier.com/products?access_token=secret",
                "http://supplier.com/products",
                "https://127.0.0.1/private",
                "https://host.local./private",
                "https://intranet/private"),
            ConcurrencyToken = "supplier-v1",
            IsDeleted = false
        };
        var service = Proxy<ISupplierService>((method, _) =>
        {
            Assert.Equal(nameof(ISupplierService.ListAsync), method.Name);
            return Task.FromResult(new PagedResult<SupplierDto>
            {
                Items = [supplier],
                TotalCount = 1,
                Page = 1,
                PageSize = 25
            });
        });
        var registry = CreateRegistry(new TestPermissions(AccessLevel.Read, ModuleKeys.Suppliers), suppliers: service);

        var result = await registry.ExecuteAsync(Guid.NewGuid(), "suppliers_search", Json("""{"query":"example"}"""));
        var url = "https://supplier.com/products/chair";
        Assert.Equal(new[] { url }, result.Data.GetProperty("items")[0].GetProperty("links")
            .EnumerateArray().Select(value => value.GetString()).ToArray());
        Assert.Equal(new[] { url }, result.ExternalUrls);
    }

    [Fact]
    public async Task Hydrate_FreshRegistryReturnsCurrentClientVersion()
    {
        var client = Client(Guid.NewGuid(), "Current Client") with { ConcurrencyToken = "client-v2" };
        var service = Proxy<IClientAndJobService>((method, args) =>
        {
            if (method.Name == nameof(IClientAndJobService.ListClientsAsync))
                return Task.FromResult(new PagedResult<ClientDto>
                {
                    Items = [client with { ConcurrencyToken = "client-v1" }],
                    TotalCount = 1,
                    Page = 1,
                    PageSize = 25
                });
            if (method.Name == nameof(IClientAndJobService.GetClientAsync))
                return Task.FromResult(client);
            throw new InvalidOperationException("Unexpected service call.");
        });
        var registry = CreateRegistry(new TestPermissions(AccessLevel.Read), clients: service);
        var runId = Guid.NewGuid();

        await registry.ExecuteAsync(runId, "clients_search", Json("""{"query":"current"}"""));
        var freshRegistry = CreateRegistry(new TestPermissions(AccessLevel.Read), clients: service);
        var hydrated = await freshRegistry.HydrateAsync("client", client.Id);
        Assert.Equal("client-v2", hydrated.Version);
        Assert.Equal("/clients", hydrated.Url);
        Assert.Equal("Current Client", hydrated.Title);
        await Assert.ThrowsAsync<ValidationServiceException>(() => freshRegistry.HydrateAsync("job_group", client.Id));
    }

    [Fact]
    public async Task Hydrate_RechecksPermissionsForPreviouslySourcedRecords()
    {
        var client = Client(Guid.NewGuid(), "Client");
        var serviceCalls = 0;
        var service = Proxy<IClientAndJobService>((method, _) =>
        {
            serviceCalls++;
            if (method.Name == nameof(IClientAndJobService.ListClientsAsync))
                return Task.FromResult(new PagedResult<ClientDto>
                {
                    Items = [client],
                    TotalCount = 1,
                    Page = 1,
                    PageSize = 25
                });
            throw new InvalidOperationException("Unexpected service call.");
        });
        var permissions = new TestPermissions(AccessLevel.Read, ModuleKeys.Clients);
        var registry = CreateRegistry(permissions, clients: service);
        await registry.ExecuteAsync(Guid.NewGuid(), "clients_search", Json("""{"query":"client"}"""));

        permissions.Revoke(ModuleKeys.Clients);
        await Assert.ThrowsAsync<ForbiddenServiceException>(() => registry.HydrateAsync("client", client.Id));
        Assert.Equal(1, serviceCalls);
    }

    [Fact]
    public async Task LineItemAndProcurementTools_CreatePlansOnlyAndRejectUnsourcedImages()
    {
        var client = Client(Guid.NewGuid(), "Client");
        var group = new JobGroupDto
        {
            Id = Guid.NewGuid(), ClientId = client.Id, ClientName = client.Name, Name = "Group",
            ActiveJobCount = 1, ConcurrencyToken = "group-v1", IsDeleted = false
        };
        var job = new JobDto
        {
            Id = Guid.NewGuid(), ClientId = client.Id, ClientName = client.Name,
            JobGroupId = group.Id, JobGroupName = group.Name, Name = "Job", Status = "Active",
            TimeZoneIana = "Australia/Sydney", DefaultCurrency = "AUD", DefaultHourlyRateCents = 0,
            ConcurrencyToken = "job-v1", IsDeleted = false, CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        var item = new JobLineItemDto
        {
            Id = Guid.NewGuid(), JobId = job.Id, Title = "Chair", SelectedAttributes = [],
            QuantityMilli = 1000, Unit = "ea", Currency = "AUD", CostCents = 200, RrpCents = 300,
            UnitSellPriceCents = 400, SortOrder = 0, ConcurrencyToken = "item-v1"
        };
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<LavariDbContext>().UseSqlite(connection).Options;
        await using var db = new LavariDbContext(options, TimeProvider.System, new SeedActor(), new TimeOrderedIdGenerator(TimeProvider.System));
        await db.Database.MigrateAsync();
        var groupEntity = new JobGroupEntity { Id = group.Id, ClientId = client.Id, Name = group.Name };
        db.Clients.Add(new ClientEntity { Id = client.Id, Name = client.Name });
        db.JobGroups.Add(groupEntity);
        db.Jobs.Add(new JobEntity { Id = job.Id, ClientId = client.Id, JobGroupId = group.Id, Name = job.Name });
        db.JobLineItems.AddRange(Enumerable.Range(0, 30).Select(index => new JobLineItemEntity
        {
            Id = index == 29 ? item.Id : Guid.NewGuid(), JobId = job.Id, Title = index == 29 ? "Chair" : $"Sibling {index}",
            CostCents = 200, RrpCents = 300, UnitSellPriceCents = 400, SortOrder = index
        }));
        await db.SaveChangesAsync();
        var clients = Proxy<IClientAndJobService>((method, _) => method.Name switch
        {
            nameof(IClientAndJobService.ListJobsAsync) => Task.FromResult(new PagedResult<JobDto>
                { Items = [job], TotalCount = 1, Page = 1, PageSize = 25 }),
            nameof(IClientAndJobService.GetJobAsync) => Task.FromResult(job),
            nameof(IClientAndJobService.GetClientAsync) => Task.FromResult(client),
            nameof(IClientAndJobService.ListJobGroupsAsync) => Task.FromResult<IReadOnlyList<JobGroupDto>>([group]),
            _ => throw new InvalidOperationException("Unexpected service call.")
        });
        var products = Proxy<IProductAndLineItemService>((_, _) =>
            throw new InvalidOperationException("Mutation or unexpected service call."));
        var lineRequests = new List<AgentLineItemRequest>();
        var procurementRequests = new List<AgentProcurementRequest>();
        var plans = Proxy<IAgentService>((method, args) =>
        {
            if (method.Name == nameof(IAgentService.ProposeLineItemAsync))
                lineRequests.Add((AgentLineItemRequest)args![1]!);
            else if (method.Name == nameof(IAgentService.ProposeProcurementAsync))
                procurementRequests.Add((AgentProcurementRequest)args![1]!);
            else
                throw new InvalidOperationException("Unexpected agent call.");
            return Task.FromResult(new AgentPlanDto
            {
                Id = Guid.NewGuid(), RunId = (Guid)args![0]!, Kind = "Test", State = "Proposed",
                Summary = "Review", ConcurrencyToken = "plan-v1", ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
                Preview = Json("""{}""")
            });
        });
        var registry = CreateRegistry(new TestPermissions(AccessLevel.Alter), clients: clients, products: products, agent: plans, db: db);
        var runId = Guid.NewGuid();
        var hydrated = await registry.HydrateAsync("job_line_item", item.Id);
        Assert.Equal(item.Id, hydrated.LineItem!.Id);
        Assert.Equal($"/jobs/{job.Id:D}", hydrated.Url);
        await registry.ExecuteAsync(runId, "jobs_search", Json("""{"query":"job"}"""));
        var listed = await registry.ExecuteAsync(runId, "job_line_items_list", Json($$"""{"jobId":"{{job.Id:D}}"}"""));
        Assert.Equal(25, listed.Data.GetProperty("items").GetArrayLength());
        var add = JsonSerializer.SerializeToElement(new
        {
            jobId = job.Id,
            item = new { title = "Chair", quantityMilli = 1000, unit = "ea", currency = "AUD", costCents = 200, rrpCents = 300, unitSellPriceCents = 400 }
        });
        var update = JsonSerializer.SerializeToElement(new
        {
            jobId = job.Id, lineItemId = item.Id,
            item = new { title = "Chair revised", quantityMilli = 2000, unit = "ea", currency = "AUD", costCents = 201, rrpCents = 301, unitSellPriceCents = 401 }
        });
        var procurement = JsonSerializer.SerializeToElement(new
        {
            lineItemId = item.Id,
            state = new { isProcured = true, isUnavailable = false, estimatedArrivalDate = "2026-12-10" }
        });

        Assert.NotNull((await registry.ExecuteAsync(runId, "job_line_item_add", add)).PlanId);
        Assert.NotNull((await registry.ExecuteAsync(runId, "job_line_item_update", update)).PlanId);
        Assert.NotNull((await registry.ExecuteAsync(runId, "procurement_update", procurement)).PlanId);
        Assert.Null(lineRequests[0].LineItemId);
        Assert.Equal(item.Id, lineRequests[1].LineItemId);
        Assert.Equal(401, lineRequests[1].Item.UnitSellPriceCents);
        Assert.True(procurementRequests[0].State.IsProcured);
        Assert.Equal(new DateOnly(2026, 12, 10), procurementRequests[0].State.EstimatedArrivalDate);
        var image = JsonSerializer.SerializeToElement(new
        {
            jobId = job.Id,
            item = new { title = "Chair", quantityMilli = 1000, unit = "ea", currency = "AUD", costCents = 200,
                rrpCents = 300, unitSellPriceCents = 400, imageAssetId = Guid.NewGuid() }
        });
        await Assert.ThrowsAsync<ValidationServiceException>(() => registry.ExecuteAsync(runId, "job_line_item_add", image));
        var images = JsonSerializer.SerializeToElement(new
        {
            jobId = job.Id,
            item = new { title = "Chair", quantityMilli = 1000, unit = "ea", currency = "AUD", costCents = 200,
                rrpCents = 300, unitSellPriceCents = 400, sourceImageUrls = new[] { "https://supplier.com/chair.png" } }
        });
        await Assert.ThrowsAsync<ValidationServiceException>(() => registry.ExecuteAsync(runId, "job_line_item_add", images));
        Assert.Equal(2, lineRequests.Count);

        groupEntity.DeletedAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<NotFoundServiceException>(() => registry.HydrateAsync("job_line_item", item.Id));
    }

    private sealed class SeedActor : ICurrentActorContext
    {
        public bool IsAuthenticated => true;
        public bool IsSystemPrincipal => true;
        public Guid? ActorId => null;
        public string ActorDisplayName => "Test seed";
        public string CorrelationId => "agent-tool-registry-test";
        public string EditingSessionId => "agent-tool-registry-test";
        public bool IsFullAccess => false;
        public IReadOnlyDictionary<string, AccessLevel> EffectivePermissions { get; } = new Dictionary<string, AccessLevel>();
    }

    private static AgentToolRegistry CreateRegistry(
        IPermissionEvaluator permissions,
        IClientAndJobService? clients = null,
        ISupplierService? suppliers = null,
        IFinancialDocumentService? financialDocuments = null,
        IProductAndLineItemService? products = null,
        IAgentService? agent = null,
        LavariDbContext? db = null)
        => new(
            clients!,
            products!,
            suppliers!,
            financialDocuments!,
            null!,
            null!,
            agent!,
            permissions,
            db!);

    private static ClientDto Client(Guid id, string name) => new()
    {
        Id = id,
        Name = name,
        ConcurrencyToken = $"{id:N}-version",
        IsDeleted = false,
        ActiveGroupCount = 1,
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, StubProxy>();
        ((StubProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public class StubProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) =>
            throw new InvalidOperationException("Unexpected service call.");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler(targetMethod!, args);
    }

    private sealed class TestPermissions : IPermissionEvaluator
    {
        private readonly Dictionary<string, AccessLevel> _grants;

        public TestPermissions(AccessLevel level, params string[] modules)
        {
            _grants = modules.Length == 0
                ? ModuleKeys.All.ToDictionary(module => module, _ => level, StringComparer.Ordinal)
                : modules.ToDictionary(module => module, _ => level, StringComparer.Ordinal);
            _grants[ModuleKeys.AgentAssistant] = level;
        }

        public void RequireAuthenticated()
        {
        }

        public void Require(string moduleKey, AccessLevel requiredLevel)
        {
            if (!Has(moduleKey, requiredLevel))
                throw new ForbiddenServiceException();
        }

        public bool Has(string moduleKey, AccessLevel requiredLevel)
            => PermissionRegistry.Satisfies(_grants, moduleKey, requiredLevel);

        public void Revoke(string moduleKey) => _grants.Remove(moduleKey);
    }
}
