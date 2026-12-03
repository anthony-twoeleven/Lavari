using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Contracts.Agent;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Lavari.Domain.Errors;
using Lavari.Domain.Money;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Integrations;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lavari.Infrastructure.Agent;

internal sealed class AgentToolRegistry : IAgentToolRegistry
{
    private const int MaxListResults = 25;
    private const int MaxToolDataCharacters = 40000;
    private const int MaxSourcesPerRun = 512;
    private const int MaxExternalUrls = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IClientAndJobService _clientsAndJobs;
    private readonly IProductAndLineItemService _productsAndLineItems;
    private readonly ISupplierService _suppliers;
    private readonly IFinancialDocumentService _financialDocuments;
    private readonly IJobDateService _jobDates;
    private readonly ITimeTrackingService _timeTracking;
    private readonly IAgentService _agentService;
    private readonly IPermissionEvaluator _permissions;
    private readonly LavariDbContext _db;

    public AgentToolRegistry(
        IClientAndJobService clientsAndJobs,
        IProductAndLineItemService productsAndLineItems,
        ISupplierService suppliers,
        IFinancialDocumentService financialDocuments,
        IJobDateService jobDates,
        ITimeTrackingService timeTracking,
        IAgentService agentService,
        IPermissionEvaluator permissions,
        LavariDbContext db)
    {
        _clientsAndJobs = clientsAndJobs;
        _productsAndLineItems = productsAndLineItems;
        _suppliers = suppliers;
        _financialDocuments = financialDocuments;
        _jobDates = jobDates;
        _timeTracking = timeTracking;
        _agentService = agentService;
        _permissions = permissions;
        _db = db;
    }

    public ImmutableArray<AgentToolDefinition> Definitions => ToolDefinitions;

    public async Task<AgentToolResult> ExecuteAsync(
        Guid runId,
        string name,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (runId == Guid.Empty || string.IsNullOrWhiteSpace(name) ||
            !DefinitionsByName.TryGetValue(name, out var definition))
            throw InvalidArguments();

        _permissions.RequireAuthenticated();
        foreach (var permission in definition.Permissions)
            _permissions.Require(permission.ModuleKey, permission.Level);

        var args = new StrictArguments(arguments, definition.InputSchema);
        return name switch
        {
            "clients_search" => await SearchClientsAsync(runId, args, ct),
            "jobs_search" => await SearchJobsAsync(runId, args, ct),
            "job_get" => await GetJobAsync(runId, args, ct),
            "job_groups_list" => await ListJobGroupsAsync(runId, args, ct),
            "job_line_items_list" => await ListLineItemsAsync(runId, args, ct),
            "procurement_list" => await ListProcurementAsync(runId, args, ct),
            "financial_status_list" => await ListFinancialStatusAsync(runId, args, ct),
            "products_search" => await SearchProductsAsync(runId, args, ct),
            "suppliers_search" => await SearchSuppliersAsync(runId, args, ct),
            "job_dates_list" => await ListJobDatesAsync(runId, args, ct),
            "time_entries_list" => await ListTimeEntriesAsync(runId, args, ct),
            "create_job" => await ProposeJobAsync(runId, args, ct),
            "transfer_line_item" => await ProposeTransferAsync(runId, args, ct),
            "job_line_item_add" => await ProposeLineItemAsync(runId, args, false, ct),
            "job_line_item_update" => await ProposeLineItemAsync(runId, args, true, ct),
            "procurement_update" => await ProposeProcurementAsync(runId, args, ct),
            _ => throw InvalidArguments()
        };
    }

    public async Task<AgentEntityDto> HydrateAsync(string entityType, Guid id, CancellationToken ct = default)
    {
        _permissions.RequireAuthenticated();
        _permissions.Require(ModuleKeys.AgentAssistant, AccessLevel.Read);
        if (entityType is not ("job" or "client" or "job_line_item" or "product" or "supplier"))
            throw InvalidArguments();
        if (id == Guid.Empty)
            throw InvalidArguments();

        switch (entityType)
        {
            case "client":
            {
                _permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
                var client = await _clientsAndJobs.GetClientAsync(id, ct);
                if (client.IsDeleted)
                    throw NotFoundSource();
                return new AgentEntityDto
                {
                    EntityType = entityType,
                    EntityId = id,
                    Title = client.Name,
                    Url = "/clients",
                    Version = client.ConcurrencyToken
                };
            }
            case "job":
            {
                _permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
                var context = await LoadJobContextAsync(id, ct);
                return new AgentEntityDto
                {
                    EntityType = entityType,
                    EntityId = id,
                    Title = context.Job.Name,
                    Url = $"/jobs/{id:D}",
                    Detail = context.Job.Status,
                    Version = context.Job.ConcurrencyToken
                };
            }
            case "job_line_item":
            {
                _permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Read);
                _permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
                var jobId = await _db.JobLineItems.AsNoTracking()
                    .Where(item => item.Id == id)
                    .Select(item => (Guid?)item.JobId)
                    .SingleOrDefaultAsync(ct);
                if (!jobId.HasValue)
                    throw NotFoundSource();
                _ = await LoadJobContextAsync(jobId.Value, ct);
                var item = await LoadLineItemAsync(jobId.Value, id, ct) ?? throw NotFoundSource();
                return new AgentEntityDto
                {
                    EntityType = entityType,
                    EntityId = id,
                    Title = item.Title,
                    Url = $"/jobs/{jobId.Value:D}",
                    Version = item.ConcurrencyToken,
                    LineItem = item with
                    {
                        SourceUrl = SafeExternalUrl(item.SourceUrl),
                        SelectedAttributes = SafeAttributes(item.SelectedAttributes)
                    }
                };
            }
            case "product":
            {
                _permissions.Require(ModuleKeys.ProductCatalog, AccessLevel.Read);
                var product = await _productsAndLineItems.GetProductAsync(id, ct);
                if (product.IsDeleted)
                    throw NotFoundSource();
                return new AgentEntityDto
                {
                    EntityType = entityType,
                    EntityId = id,
                    Title = product.Name,
                    Url = "/products",
                    Detail = product.Description,
                    Version = product.ConcurrencyToken
                };
            }
            case "supplier":
            {
                _permissions.Require(ModuleKeys.Suppliers, AccessLevel.Read);
                var supplierName = await _db.Suppliers.AsNoTracking()
                    .Where(supplier => supplier.Id == id)
                    .Select(supplier => supplier.Name)
                    .SingleOrDefaultAsync(ct);
                if (string.IsNullOrWhiteSpace(supplierName))
                    throw NotFoundSource();
                SupplierDto? supplier = null;
                for (var page = 1; page <= 512; page++)
                {
                    var results = await _suppliers.ListAsync(new PagedRequest
                    {
                        Search = supplierName,
                        Page = page,
                        PageSize = MaxListResults
                    }, ct);
                    supplier = results.Items.FirstOrDefault(candidate => candidate.Id == id);
                    if (supplier is not null || results.Items.Count == 0 || page >= results.TotalPages)
                        break;
                }
                if (supplier is null || supplier.IsDeleted)
                    throw NotFoundSource();
                return new AgentEntityDto
                {
                    EntityType = entityType,
                    EntityId = id,
                    Title = supplier.Name,
                    Url = "/suppliers",
                    Version = supplier.ConcurrencyToken
                };
            }
            default:
                throw InvalidArguments();
        }
    }

    private async Task<AgentToolResult> SearchClientsAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var query = args.RequiredString("query", 200);
        var result = await _clientsAndJobs.ListClientsAsync(new PagedRequest
        {
            Search = query,
            Page = 1,
            PageSize = MaxListResults
        }, ct);

        var sources = result.Items.Take(MaxListResults)
            .Select(client => Source("client", client.Id, client.ConcurrencyToken));
        return CreateResult(runId, new
        {
            items = result.Items.Take(MaxListResults).Select(client => new
            {
                id = client.Id,
                name = client.Name,
                activeGroupCount = client.ActiveGroupCount
            }).ToArray()
        }, sources);
    }

    private async Task<AgentToolResult> SearchJobsAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var query = args.RequiredString("query", 200);
        var clientId = args.OptionalGuid("clientId");
        var jobGroupId = args.OptionalGuid("jobGroupId");
        var sources = new List<SourceRecord>();
        if (clientId.HasValue)
        {
            var client = await _clientsAndJobs.GetClientAsync(clientId.Value, ct);
            if (client.IsDeleted)
                throw NotFoundSource();
            sources.Add(Source("client", client.Id, client.ConcurrencyToken));
        }
        if (jobGroupId.HasValue)
        {
            var (groupClient, group) = await LoadGroupContextAsync(jobGroupId.Value, clientId, ct);
            sources.Add(Source("client", groupClient.Id, groupClient.ConcurrencyToken));
            sources.Add(Source("job_group", group.Id, group.ConcurrencyToken, parentId: groupClient.Id));
        }

        var result = await _clientsAndJobs.ListJobsAsync(clientId, jobGroupId, new PagedRequest
        {
            Search = query,
            Page = 1,
            PageSize = MaxListResults
        }, ct);

        var urls = new List<string>();
        var items = new List<object>();
        foreach (var job in result.Items.Take(MaxListResults))
        {
            var context = await LoadJobContextAsync(job.Id, ct);
            sources.AddRange(ContextSources(context));
            items.Add(new
            {
                id = job.Id,
                name = job.Name,
                clientId = job.ClientId,
                jobGroupId = job.JobGroupId,
                status = job.Status,
                timeZoneIana = job.TimeZoneIana,
                defaultCurrency = job.DefaultCurrency,
                description = job.Description
            });
        }

        return CreateResult(runId, new { items }, sources, urls);
    }

    private async Task<AgentToolResult> GetJobAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        return CreateResult(runId, new
        {
            job = new
            {
                id = context.Job.Id,
                name = context.Job.Name,
                status = context.Job.Status,
                description = context.Job.Description,
                timeZoneIana = context.Job.TimeZoneIana,
                defaultCurrency = context.Job.DefaultCurrency
            },
            client = new { id = context.Client.Id, name = context.Client.Name },
            group = new { id = context.Group.Id, name = context.Group.Name }
        }, ContextSources(context));
    }

    private async Task<AgentToolResult> ListJobGroupsAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var clientId = args.RequiredGuid("clientId");
        var client = await _clientsAndJobs.GetClientAsync(clientId, ct);
        if (client.IsDeleted)
            throw NotFoundSource();

        var groups = (await _clientsAndJobs.ListJobGroupsAsync(clientId, includeDeleted: false, ct: ct))
            .Where(group => !group.IsDeleted)
            .Take(MaxListResults)
            .ToArray();
        var sources = new List<SourceRecord> { Source("client", client.Id, client.ConcurrencyToken) };
        sources.AddRange(groups.Select(group => Source("job_group", group.Id, group.ConcurrencyToken, parentId: client.Id)));
        return CreateResult(runId, new
        {
            items = groups.Select(group => new
            {
                id = group.Id,
                clientId = group.ClientId,
                name = group.Name,
                description = group.Description,
                activeJobCount = group.ActiveJobCount
            }).ToArray()
        }, sources);
    }

    private async Task<AgentToolResult> ListLineItemsAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        var lineItems = await ListLineItemPageAsync(jobId, ct);
        var sources = ContextSources(context).ToList();
        var urls = new List<string>();
        foreach (var item in lineItems)
        {
            sources.Add(Source("job_line_item", item.Id, item.ConcurrencyToken, parentId: jobId));
            AddSafeUrl(urls, item.SourceUrl);
        }

        return CreateResult(runId, new
        {
            items = lineItems.Select(item => new
            {
                id = item.Id,
                title = item.Title,
                description = item.Description,
                roomOrArea = item.RoomOrArea,
                sourceUrl = SafeExternalUrl(item.SourceUrl),
                selectedAttributes = SafeAttributes(item.SelectedAttributes, urls),
                requirementsNote = item.RequirementsNote,
                quantityMilli = item.QuantityMilli,
                unit = item.Unit,
                notes = item.Notes
            }).ToArray()
        }, sources, urls);
    }

    private async Task<AgentToolResult> ListProcurementAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        var procurement = (await _financialDocuments.ListProcurementAsync(jobId, ct))
            .Take(MaxListResults)
            .ToArray();
        var sources = ContextSources(context).ToList();
        sources.AddRange(procurement.Select(item =>
            Source("procurement", item.Id, item.ConcurrencyToken, parentId: jobId)));

        return CreateResult(runId, new
        {
            items = procurement.Select(item => new
            {
                id = item.Id,
                supplierName = item.SupplierName,
                status = item.Status,
                orderedQuantityMilli = item.OrderedQuantityMilli,
                receivedQuantityMilli = item.ReceivedQuantityMilli,
                currency = item.Currency,
                totalCostCents = item.TotalCostCents,
                paidCents = item.PaidCents,
                outstandingCents = item.OutstandingCents,
                expectedDeliveryDate = item.ExpectedDeliveryDate,
                actualDeliveryDate = item.ActualDeliveryDate
            }).ToArray()
        }, sources);
    }

    private async Task<AgentToolResult> ListFinancialStatusAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        var lineItems = await ListLineItemPageAsync(jobId, ct);
        var byId = lineItems.ToDictionary(item => item.Id);
        var statusesById = (await _financialDocuments.ListLineItemFinancialStatusAsync(jobId, byId.Keys, ct))
            .Where(status => byId.ContainsKey(status.JobLineItemId))
            .ToDictionary(status => status.JobLineItemId);
        var filtered = lineItems
            .Where(item => statusesById.ContainsKey(item.Id))
            .Select(item => statusesById[item.Id])
            .ToArray();
        var sources = ContextSources(context).ToList();
        sources.AddRange(filtered.Select(status =>
        {
            var item = byId[status.JobLineItemId];
            return Source("job_line_item", item.Id, item.ConcurrencyToken, parentId: jobId);
        }));

        return CreateResult(runId, new
        {
            items = filtered.Select(status => new
            {
                jobLineItemId = status.JobLineItemId,
                doNotQuote = status.DoNotQuote,
                isQuoted = status.IsQuoted,
                isRequoteable = status.IsRequoteable,
                isInvoiced = status.IsInvoiced,
                isInvoiceComplete = status.IsInvoiceComplete
            }).ToArray()
        }, sources);
    }

    private async Task<AgentToolResult> SearchProductsAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var query = args.RequiredString("query", 200);
        var result = await _productsAndLineItems.ListProductsAsync(new PagedRequest
        {
            Search = query,
            Page = 1,
            PageSize = MaxListResults
        }, ct);
        var urls = new List<string>();
        var items = result.Items.Take(MaxListResults).Select(product =>
        {
            var productUrl = SafeExternalUrl(product.SupplierUrl);
            AddSafeUrl(urls, productUrl);
            var imageUrls = product.SourceImageUrls
                .Select(SafeExternalUrl)
                .Where(url => url is not null)
                .Take(3)
                .ToArray();
            foreach (var imageUrl in imageUrls)
                AddSafeUrl(urls, imageUrl);
            return new
            {
                id = product.Id,
                name = product.Name,
                description = product.Description,
                attributes = SafeAttributes(product.Attributes, urls),
                supplierUrl = productUrl,
                sourceImageUrls = imageUrls
            };
        }).ToArray();
        var sources = result.Items.Take(MaxListResults)
            .Select(product => Source("product", product.Id, product.ConcurrencyToken));
        return CreateResult(runId, new { items }, sources, urls);
    }

    private async Task<AgentToolResult> SearchSuppliersAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var query = args.RequiredString("query", 200);
        var result = await _suppliers.ListAsync(new PagedRequest
        {
            Search = query,
            Page = 1,
            PageSize = MaxListResults
        }, ct);

        var urls = new List<string>();
        var items = result.Items.Take(MaxListResults).Select(supplier =>
        {
            var links = SafeExternalLinks(supplier.Links, urls);
            return new { id = supplier.Id, name = supplier.Name, links };
        }).ToArray();
        var sources = result.Items.Take(MaxListResults).Select(supplier =>
            Source("supplier", supplier.Id, supplier.ConcurrencyToken, lookupName: supplier.Name));
        return CreateResult(runId, new { items }, sources, urls);
    }

    private async Task<AgentToolResult> ListJobDatesAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        var dates = (await _jobDates.ListForJobAsync(jobId, ct))
            .Take(MaxListResults)
            .ToArray();
        var sources = ContextSources(context).ToList();
        sources.AddRange(dates.Select(date => Source("job_date", date.Id, date.ConcurrencyToken, parentId: jobId)));

        return CreateResult(runId, new
        {
            items = dates.Select(date => new
            {
                id = date.Id,
                label = date.Label,
                description = date.Description,
                category = date.CategoryLabel,
                status = date.Status,
                isActual = date.IsActual,
                calendarDate = date.CalendarDate,
                occurredAtUtc = date.OccurredAtUtc,
                isForecasted = !date.IsActual
            }).ToArray()
        }, sources);
    }

    private async Task<AgentToolResult> ListTimeEntriesAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        var entries = (await _timeTracking.ListForJobAsync(jobId, includeDeleted: false, ct: ct))
            .Take(MaxListResults)
            .ToArray();
        var sources = ContextSources(context).ToList();
        sources.AddRange(entries.Select(entry => Source("time_entry", entry.Id, entry.ConcurrencyToken, parentId: jobId)));

        return CreateResult(runId, new
        {
            items = entries.Select(entry => new
            {
                id = entry.Id,
                state = entry.State,
                sourceType = entry.SourceType,
                isBillable = entry.IsBillable,
                workDate = entry.WorkDate,
                durationSeconds = entry.DurationSeconds,
                liveDurationSeconds = entry.LiveDurationSeconds,
                isInvoiced = entry.IsInvoiced,
                hasIntentionalOverlap = entry.HasIntentionalOverlap
            }).ToArray()
        }, sources);
    }

    private async Task<AgentToolResult> ProposeJobAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var request = ReadJobRequest(args);
        var (client, group) = await LoadGroupContextAsync(request.JobGroupId, null, ct);

        var plan = await _agentService.ProposeJobAsync(runId, request, ct);
        return CreateResult(runId, new
        {
            planId = plan.Id,
            plan.Kind,
            plan.State,
            plan.Summary,
            plan.ExpiresAtUtc,
            plan.Preview
        }, new[]
        {
            Source("client", client.Id, client.ConcurrencyToken),
            Source("job_group", group.Id, group.ConcurrencyToken, parentId: client.Id)
        }, planId: plan.Id);
    }

    private async Task<AgentToolResult> ProposeTransferAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var sourceLineItemId = args.RequiredGuid("sourceLineItemId");
        var sourceLineItem = (await HydrateAsync("job_line_item", sourceLineItemId, ct)).LineItem
            ?? throw NotFoundSource();
        var sourceJobId = sourceLineItem.JobId;

        var targetJobId = args.OptionalGuid("targetJobId");
        var newJobElement = args.OptionalObject("newJob");
        if (targetJobId.HasValue == newJobElement.HasValue)
            throw InvalidArguments();

        var quantityMilli = args.RequiredInt64("quantityMilli");
        if (quantityMilli is <= 0 or > 1_000_000_000_000)
            throw InvalidArguments();
        var copyProcurementState = args.OptionalBoolean("copyProcurementState");
        var copyQuoteExclusion = args.OptionalBoolean("copyQuoteExclusion");
        var sourceContext = await LoadJobContextAsync(sourceJobId, ct);
        if (quantityMilli > sourceLineItem.QuantityMilli)
            throw InvalidArguments();

        JobContext? targetContext = null;
        UpsertJobRequest? newJob = null;
        SourceRecord? proposedClientSource = null;
        SourceRecord? proposedGroupSource = null;
        if (targetJobId.HasValue)
        {
            targetContext = await LoadJobContextAsync(targetJobId.Value, ct);
        }
        else
        {
            newJob = ReadJobRequest(new StrictArguments(newJobElement!.Value, CreateJobSchema));
            var (client, group) = await LoadGroupContextAsync(newJob.JobGroupId, null, ct);
            proposedClientSource = Source("client", client.Id, client.ConcurrencyToken);
            proposedGroupSource = Source("job_group", group.Id, group.ConcurrencyToken, parentId: client.Id);
        }

        var request = new AgentTransferRequest
        {
            SourceLineItemId = sourceLineItemId,
            TargetJobId = targetJobId,
            NewJob = newJob,
            QuantityMilli = quantityMilli,
            CopyProcurementState = copyProcurementState,
            CopyQuoteExclusion = copyQuoteExclusion
        };
        var plan = await _agentService.ProposeTransferAsync(runId, request, ct);
        var sources = ContextSources(sourceContext).ToList();
        sources.Add(Source("job_line_item", sourceLineItem.Id, sourceLineItem.ConcurrencyToken, parentId: sourceJobId));
        if (targetContext is not null)
            sources.AddRange(ContextSources(targetContext));
        if (proposedClientSource is not null)
            sources.Add(proposedClientSource);
        if (proposedGroupSource is not null)
            sources.Add(proposedGroupSource);
        return CreateResult(runId, new
        {
            planId = plan.Id,
            plan.Kind,
            plan.State,
            plan.Summary,
            plan.ExpiresAtUtc,
            plan.Preview
        }, sources, planId: plan.Id);
    }

    private static UpsertJobRequest ReadJobRequest(StrictArguments args)
    {
        var jobGroupId = args.RequiredGuid("jobGroupId");
        var name = args.RequiredString("name", 200);
        var status = args.RequiredString("status", 64);
        var timeZone = args.RequiredString("timeZoneIana", 128);
        var currency = args.RequiredString("defaultCurrency", 3);
        var rate = args.RequiredInt64("defaultHourlyRateCents");
        var internalCost = args.OptionalInt64("internalHourlyCostCents");
        if (rate < 0 || internalCost is < 0)
            throw InvalidArguments();
        currency = MoneyCents.NormalizeAndValidateCurrency(currency);
        _ = new MoneyCents(rate, currency);
        if (internalCost.HasValue)
            _ = new MoneyCents(internalCost.Value, currency);

        return new UpsertJobRequest
        {
            JobGroupId = jobGroupId,
            Name = name,
            Description = args.OptionalString("description", 2000),
            Status = status,
            TimeZoneIana = timeZone,
            DefaultCurrency = currency,
            PoNumber = args.OptionalString("poNumber", 200),
            DefaultHourlyRateCents = rate,
            InternalHourlyCostCents = internalCost,
            Notes = args.OptionalString("notes", 4000)
        };
    }

    private async Task<AgentToolResult> ProposeLineItemAsync(Guid runId, StrictArguments args, bool update, CancellationToken ct)
    {
        var jobId = args.RequiredGuid("jobId");
        var context = await LoadJobContextAsync(jobId, ct);
        var sources = ContextSources(context).ToList();
        Guid? lineItemId = null;
        if (update)
        {
            lineItemId = args.RequiredGuid("lineItemId");
            var existing = await LoadLineItemAsync(jobId, lineItemId.Value, ct) ?? throw NotFoundSource();
            sources.Add(Source("job_line_item", existing.Id, existing.ConcurrencyToken, parentId: jobId));
        }

        var item = ReadLineItemRequest(new StrictArguments(args.RequiredObject("item"), LineItemSchema));
        if (item.ClientId.HasValue)
        {
            if (item.ClientId != context.Client.Id)
                throw InvalidArguments();
        }
        if (item.ProductId.HasValue)
        {
            _permissions.Require(ModuleKeys.ProductCatalog, AccessLevel.Read);
            var product = await _productsAndLineItems.GetProductAsync(item.ProductId.Value, ct);
            if (product.IsDeleted)
                throw NotFoundSource();
            sources.Add(Source("product", product.Id, product.ConcurrencyToken));
        }

        var plan = await _agentService.ProposeLineItemAsync(runId, new AgentLineItemRequest
        {
            JobId = jobId,
            LineItemId = lineItemId,
            Item = item
        }, ct);
        return PlanResult(runId, plan, sources);
    }

    private async Task<AgentToolResult> ProposeProcurementAsync(Guid runId, StrictArguments args, CancellationToken ct)
    {
        var itemId = args.RequiredGuid("lineItemId");
        var item = (await HydrateAsync("job_line_item", itemId, ct)).LineItem
            ?? throw NotFoundSource();
        var jobId = item.JobId;
        var context = await LoadJobContextAsync(jobId, ct);
        var stateArgs = new StrictArguments(args.RequiredObject("state"), ProcurementStateSchema);
        var state = new UpdateLineItemProcurementRequest
        {
            IsProcured = stateArgs.RequiredBoolean("isProcured"),
            ProcurementNotes = stateArgs.OptionalString("procurementNotes", 4000),
            IsUnavailable = stateArgs.RequiredBoolean("isUnavailable"),
            UnavailableReason = stateArgs.OptionalString("unavailableReason", 4000),
            EstimatedArrivalDate = stateArgs.OptionalDate("estimatedArrivalDate")
        };
        var plan = await _agentService.ProposeProcurementAsync(runId, new AgentProcurementRequest
        {
            LineItemId = itemId,
            State = state
        }, ct);
        var sources = ContextSources(context).ToList();
        sources.Add(Source("job_line_item", item.Id, item.ConcurrencyToken, parentId: jobId));
        return PlanResult(runId, plan, sources);
    }

    private AgentToolResult PlanResult(Guid runId, AgentPlanDto plan, IEnumerable<SourceRecord> sources)
        => CreateResult(runId, new
        {
            planId = plan.Id,
            plan.Kind,
            plan.State,
            plan.Summary,
            plan.ExpiresAtUtc,
            plan.Preview
        }, sources, planId: plan.Id);

    private static UpsertJobLineItemRequest ReadLineItemRequest(StrictArguments args)
    {
        var quantity = args.RequiredInt64("quantityMilli");
        var cost = args.RequiredInt64("costCents");
        var rrp = args.RequiredInt64("rrpCents");
        var sell = args.RequiredInt64("unitSellPriceCents");
        var currency = MoneyCents.NormalizeAndValidateCurrency(args.RequiredString("currency", 3));
        if (quantity is <= 0 or > 1_000_000_000_000 || cost < 0 || rrp < 0 || sell < 0 ||
            args.OptionalGuid("productVariantId").HasValue || args.OptionalGuid("imageAssetId").HasValue ||
            args.OptionalArray("sourceImageUrls").Any())
            throw InvalidArguments();
        var sourceUrl = args.OptionalString("sourceUrl", 2048);
        if (sourceUrl is not null && SafeExternalUrl(sourceUrl) is null)
            throw InvalidArguments();
        var attributes = args.OptionalArray("selectedAttributes");
        if (attributes.Length > 50)
            throw InvalidArguments();
        var parsedAttributes = attributes.Select(element =>
        {
            var attribute = new StrictArguments(element, AttributeSchema);
            var type = attribute.OptionalString("valueType", 16) ?? ProductAttributeValueTypes.Text;
            var value = attribute.RequiredString("value", 2000);
            if (!ProductAttributeValueTypes.IsSupported(type) ||
                (type == ProductAttributeValueTypes.Url && SafeExternalUrl(value) is null))
                throw InvalidArguments();
            return new ProductAttributeDto
            {
                Key = attribute.RequiredString("key", 200),
                Label = attribute.RequiredString("label", 200),
                Value = value,
                ValueType = type,
                Unit = attribute.OptionalString("unit", 100)
            };
        }).ToArray();
        var sortOrder = args.OptionalInt64("sortOrder") ?? 0;
        if (sortOrder is < int.MinValue or > int.MaxValue)
            throw InvalidArguments();
        return new UpsertJobLineItemRequest
        {
            ClientId = args.OptionalGuid("clientId"),
            ProductId = args.OptionalGuid("productId"),
            Title = args.RequiredString("title", 200),
            Description = args.OptionalString("description", 4000),
            RoomOrArea = args.OptionalString("roomOrArea", 200),
            SourceUrl = sourceUrl,
            Sku = args.OptionalString("sku", 200),
            SelectedAttributes = parsedAttributes,
            RequirementsNote = args.OptionalString("requirementsNote", 4000),
            QuantityMilli = quantity,
            Unit = args.RequiredString("unit", 64),
            Currency = currency,
            CostCents = cost,
            RrpCents = rrp,
            UnitSellPriceCents = sell,
            Notes = args.OptionalString("notes", 4000),
            SortOrder = (int)sortOrder
        };
    }

    private async Task<JobContext> LoadJobContextAsync(Guid jobId, CancellationToken ct)
    {
        _permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
        _permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
        _permissions.Require(ModuleKeys.JobGroups, AccessLevel.Read);
        var job = await _clientsAndJobs.GetJobAsync(jobId, ct);
        if (job.IsDeleted)
            throw NotFoundSource();
        var client = await _clientsAndJobs.GetClientAsync(job.ClientId, ct);
        if (client.IsDeleted)
            throw NotFoundSource();
        var group = await LoadActiveGroupAsync(job.JobGroupId, ct);
        if (group is null || group.ClientId != client.Id)
            throw NotFoundSource();
        return new JobContext(job, client, group);
    }

    private async Task<(ClientDto Client, JobGroupDto Group)> LoadGroupContextAsync(
        Guid groupId, Guid? clientId, CancellationToken ct)
    {
        _permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
        _permissions.Require(ModuleKeys.JobGroups, AccessLevel.Read);
        var group = await LoadActiveGroupAsync(groupId, ct);
        if (group is null || (clientId.HasValue && group.ClientId != clientId.Value))
            throw NotFoundSource();
        var client = await _clientsAndJobs.GetClientAsync(group.ClientId, ct);
        if (client.IsDeleted)
            throw NotFoundSource();
        return (client, group);
    }

    // Single-row projection matching IClientAndJobService.ListJobGroupsAsync; soft-delete filters exclude inactive groups.
    private async Task<JobGroupDto?> LoadActiveGroupAsync(Guid groupId, CancellationToken ct)
    {
        _permissions.Require(ModuleKeys.JobGroups, AccessLevel.Read);
        _permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
        return await _db.JobGroups.AsNoTracking()
            .Where(group => group.Id == groupId && group.Client.DeletedAtUtc == null)
            .Select(group => new JobGroupDto
            {
                Id = group.Id,
                ClientId = group.ClientId,
                ClientName = group.Client.Name,
                Name = group.Name,
                Description = group.Description,
                ActiveJobCount = group.Jobs.Count(job => job.DeletedAtUtc == null),
                ConcurrencyToken = group.ConcurrencyToken,
                IsDeleted = false
            })
            .SingleOrDefaultAsync(ct);
    }

    // Bounded reads matching IProductAndLineItemService.ListJobLineItemsAsync without materializing sibling items.
    private IQueryable<JobLineItemEntity> ActiveLineItems(Guid jobId) =>
        _db.JobLineItems.AsNoTracking()
            .Where(item => item.JobId == jobId && item.Job.DeletedAtUtc == null)
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.CreatedAtUtc);

    private async Task<IReadOnlyList<JobLineItemDto>> ListLineItemPageAsync(Guid jobId, CancellationToken ct)
    {
        _permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
        _permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Read);
        var rows = await ActiveLineItems(jobId).Take(MaxListResults).ToListAsync(ct);
        return rows.Select(row => MapLineItem(row, [])).ToArray();
    }

    private async Task<JobLineItemDto?> LoadLineItemAsync(Guid jobId, Guid lineItemId, CancellationToken ct)
    {
        _permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
        _permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Read);
        var row = await ActiveLineItems(jobId)
            .Where(item => item.Id == lineItemId)
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return null;
        var linkedImageIds = await _db.ImageAssociations.AsNoTracking()
            .Where(association => association.JobLineItemId == lineItemId &&
                                  association.ImageAsset.DeletedAtUtc == null)
            .OrderBy(association => association.CreatedAtUtc)
            .Select(association => association.ImageAssetId)
            .ToListAsync(ct);
        return MapLineItem(row, linkedImageIds);
    }

    private static JobLineItemDto MapLineItem(JobLineItemEntity row, IReadOnlyList<Guid> linkedImageIds)
    {
        var attributes = string.IsNullOrWhiteSpace(row.SelectedAttributesJson)
            ? []
            : JsonSerializer.Deserialize<List<ProductAttributeDto>>(row.SelectedAttributesJson, JsonOptions) ?? [];
        var imageIds = new List<Guid>();
        if (row.ImageAssetId.HasValue)
            imageIds.Add(row.ImageAssetId.Value);
        foreach (var linkedId in linkedImageIds)
        {
            if (!imageIds.Contains(linkedId))
                imageIds.Add(linkedId);
        }

        return new JobLineItemDto
        {
            Id = row.Id,
            JobId = row.JobId,
            ProductId = row.ProductId,
            ProductVariantId = row.ProductVariantId,
            Title = row.Title,
            Description = row.Description,
            RoomOrArea = row.RoomOrArea,
            SourceUrl = row.SourceUrl,
            Sku = row.Sku ?? attributes.FirstOrDefault(attribute =>
                attribute.Key.Equals("sku", StringComparison.OrdinalIgnoreCase))?.Value,
            SelectedAttributes = attributes
                .Where(attribute => !attribute.Key.Equals("sku", StringComparison.OrdinalIgnoreCase)).ToArray(),
            RequirementsNote = row.RequirementsNote,
            QuantityMilli = row.QuantityMilli,
            Unit = row.Unit,
            Currency = row.Currency,
            CostCents = row.CostCents,
            RrpCents = row.RrpCents,
            UnitSellPriceCents = row.UnitSellPriceCents,
            ImageAssetId = row.ImageAssetId,
            ImageAssetIds = imageIds.ToArray(),
            Notes = row.Notes,
            SortOrder = row.SortOrder,
            ConcurrencyToken = row.ConcurrencyToken
        };
    }

    private static IEnumerable<SourceRecord> ContextSources(JobContext context)
    {
        yield return Source("job", context.Job.Id, context.Job.ConcurrencyToken);
        yield return Source("client", context.Client.Id, context.Client.ConcurrencyToken);
        yield return Source("job_group", context.Group.Id, context.Group.ConcurrencyToken, parentId: context.Client.Id);
    }

    private AgentToolResult CreateResult(
        Guid runId,
        object data,
        IEnumerable<SourceRecord> sources,
        IEnumerable<string>? externalUrls = null,
        Guid? planId = null)
    {
        var uniqueSources = sources
            .GroupBy(source => new EntityKey(source.Source.EntityType, source.Source.EntityId))
            .Select(group => group.Last())
            .ToArray();
        if (uniqueSources.Length > MaxSourcesPerRun)
            throw new ValidationServiceException("The requested result contains too many record references.");

        var dataElement = JsonSerializer.SerializeToElement(data, JsonOptions);
        if (dataElement.GetRawText().Length > MaxToolDataCharacters)
            throw new ValidationServiceException("The requested result is too large; narrow the search and try again.");

        var urls = (externalUrls ?? [])
            .Select(SafeExternalUrl)
            .Where(url => url is not null)
            .Select(url => url!)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxExternalUrls)
            .ToImmutableArray();
        return new AgentToolResult
        {
            Data = dataElement,
            Sources = uniqueSources
                .Where(record => record.Source.EntityType is "job" or "client" or "job_line_item" or "product" or "supplier")
                .Select(record => record.Source)
                .ToImmutableArray(),
            ExternalUrls = urls,
            PlanId = planId
        };
    }

    private static SourceRecord Source(
        string entityType,
        Guid id,
        string version,
        Guid? parentId = null,
        string? lookupName = null)
        => new(new AgentSource(entityType, id, version), new SourceHint(parentId, lookupName));

    private static string[] SafeExternalLinks(string? links, List<string> externalUrls)
    {
        if (string.IsNullOrWhiteSpace(links))
            return [];
        return links.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(SafeExternalUrl)
            .Where(url => url is not null)
            .Select(url => url!)
            .Distinct(StringComparer.Ordinal)
            .Take(10)
            .Select(url =>
            {
                AddSafeUrl(externalUrls, url);
                return url;
            })
            .ToArray();
    }

    private static IReadOnlyList<ProductAttributeDto> SafeAttributes(
        IEnumerable<ProductAttributeDto> attributes,
        List<string>? externalUrls = null)
    {
        var safeAttributes = new List<ProductAttributeDto>();
        foreach (var attribute in attributes.Take(50))
        {
            if (attribute.ValueType != ProductAttributeValueTypes.Url)
            {
                safeAttributes.Add(attribute);
                continue;
            }

            var safeUrl = SafeExternalUrl(attribute.Value);
            if (safeUrl is null)
                continue;
            safeAttributes.Add(attribute with { Value = safeUrl });
            if (externalUrls is not null)
                AddSafeUrl(externalUrls, safeUrl);
        }
        return safeAttributes;
    }

    private static void AddSafeUrl(List<string> externalUrls, string? value)
    {
        var safeUrl = SafeExternalUrl(value);
        if (safeUrl is not null && !externalUrls.Contains(safeUrl, StringComparer.Ordinal) &&
            externalUrls.Count < MaxExternalUrls)
            externalUrls.Add(safeUrl);
    }

    private static string? SafeExternalUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !PublicSupplierPageFetcher.IsSafePublicImageUrl(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri is null ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort)
            return null;
        var host = uri.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
            return PublicSupplierPageFetcher.IsPublicAddress(address) ? uri.AbsoluteUri : null;
        if (!host.Contains('.', StringComparison.Ordinal) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".test", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".example", StringComparison.OrdinalIgnoreCase))
            return null;
        return uri.AbsoluteUri;
    }

    private static ImmutableArray<AgentToolDefinition> CreateDefinitions()
    {
        var agentRead = new AgentPermission(ModuleKeys.AgentAssistant, AccessLevel.Read);
        var agentAlter = new AgentPermission(ModuleKeys.AgentAssistant, AccessLevel.Alter);
        var clientsRead = new AgentPermission(ModuleKeys.Clients, AccessLevel.Read);
        var groupsRead = new AgentPermission(ModuleKeys.JobGroups, AccessLevel.Read);
        var jobsRead = new AgentPermission(ModuleKeys.Jobs, AccessLevel.Read);
        var jobsAlter = new AgentPermission(ModuleKeys.Jobs, AccessLevel.Alter);
        var lineItemsRead = new AgentPermission(ModuleKeys.JobLineItems, AccessLevel.Read);
        var lineItemsAlter = new AgentPermission(ModuleKeys.JobLineItems, AccessLevel.Alter);

        return
        [
            Definition("clients_search", "Search authorized clients by name or contact text. Returns at most 25 results.",
                """{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":200}},"required":["query"],"additionalProperties":false}""",
                agentRead, clientsRead),
            Definition("jobs_search", "Search authorized jobs by text, optionally filtered by clientId and jobGroupId. Returns at most 25 jobs.",
                """{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":200},"clientId":{"type":"string"},"jobGroupId":{"type":"string"}},"required":["query"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead),
            Definition("job_get", "Read the current details for an authorized job.",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead),
            Definition("job_groups_list", "List at most 25 active job groups belonging to an authorized client.",
                """{"type":"object","properties":{"clientId":{"type":"string"}},"required":["clientId"],"additionalProperties":false}""",
                agentRead, clientsRead, groupsRead),
            Definition("job_line_items_list", "List at most 25 active line items for an authorized job.",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead, lineItemsRead),
            Definition("procurement_list", "List at most 25 procurement records for an authorized job. Procurement access is required.",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead,
                new AgentPermission(ModuleKeys.Procurement, AccessLevel.Read)),
            Definition("financial_status_list", "List quote and invoice status for at most 25 line items in an authorized job. Both quote and invoice read permissions are required.",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead, lineItemsRead,
                new AgentPermission(ModuleKeys.Quotes, AccessLevel.Read),
                new AgentPermission(ModuleKeys.Invoices, AccessLevel.Read)),
            Definition("products_search", "Search the authorized product catalog by text. Returns at most 25 products.",
                """{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":200}},"required":["query"],"additionalProperties":false}""",
                agentRead, new AgentPermission(ModuleKeys.ProductCatalog, AccessLevel.Read)),
            Definition("suppliers_search", "Search authorized suppliers by text. Returns at most 25 suppliers and only safe public HTTPS links.",
                """{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":200}},"required":["query"],"additionalProperties":false}""",
                agentRead, new AgentPermission(ModuleKeys.Suppliers, AccessLevel.Read)),
            Definition("job_dates_list", "List at most 25 job dates and milestones for an authorized job. Forecast amounts are not included.",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead,
                new AgentPermission(ModuleKeys.JobDates, AccessLevel.Read)),
            Definition("time_entries_list", "List at most 25 time-entry summaries for an authorized job.",
                """{"type":"object","properties":{"jobId":{"type":"string"}},"required":["jobId"],"additionalProperties":false}""",
                agentRead, jobsRead, clientsRead, groupsRead,
                new AgentPermission(ModuleKeys.TimeTracking, AccessLevel.Read)),
            Definition("create_job", "Propose a new job in an authorized job group. Creates a review plan only; it does not create the job.",
                CreateJobSchema,
                agentAlter, jobsAlter, clientsRead, groupsRead),
            Definition("transfer_line_item", "Propose transferring some or all of an authorized line item to an authorized job or group. Creates a review plan only; it does not transfer the item.",
                TransferSchema,
                agentAlter, jobsAlter, clientsRead, groupsRead, lineItemsAlter,
                new AgentPermission(ModuleKeys.Procurement, AccessLevel.Read),
                new AgentPermission(ModuleKeys.Quotes, AccessLevel.Read)),
            Definition("job_line_item_add", "Propose adding a line item to an authorized job. This creates a review plan only.",
                LineItemAddSchema, agentAlter, jobsAlter, clientsRead, groupsRead, lineItemsAlter),
            Definition("job_line_item_update", "Propose updating an authorized job line item. Provide complete values including prices; this creates a review plan only.",
                LineItemUpdateSchema, agentAlter, jobsAlter, clientsRead, groupsRead, lineItemsAlter),
            Definition("procurement_update", "Propose updating procurement state for an authorized line item. This creates a review plan only.",
                ProcurementUpdateSchema, agentAlter, jobsAlter, clientsRead, groupsRead, lineItemsRead,
                new AgentPermission(ModuleKeys.Procurement, AccessLevel.Alter))
        ];
    }

    private static readonly JsonElement AttributeSchema = ParseSchema(
        """{"type":"object","properties":{"key":{"type":"string"},"label":{"type":"string"},"value":{"type":"string"},"valueType":{"type":"string"},"unit":{"type":["string","null"]}},"required":["key","label","value"],"additionalProperties":false}""");

    private static readonly JsonElement LineItemSchema = ParseSchema(
        """
        {"type":"object","properties":{
          "clientId":{"type":["string","null"]},"productId":{"type":["string","null"]},
          "productVariantId":{"type":["string","null"]},"title":{"type":"string"},
          "description":{"type":["string","null"]},"roomOrArea":{"type":["string","null"]},
          "sourceUrl":{"type":["string","null"]},"sku":{"type":["string","null"]},
          "selectedAttributes":{"type":"array","maxItems":50,"items":{"type":"object","properties":{
            "key":{"type":"string"},"label":{"type":"string"},"value":{"type":"string"},
            "valueType":{"type":"string"},"unit":{"type":["string","null"]}
          },"required":["key","label","value"],"additionalProperties":false}},
          "requirementsNote":{"type":["string","null"]},"quantityMilli":{"type":"integer","minimum":1},
          "unit":{"type":"string"},"currency":{"type":"string"},"costCents":{"type":"integer","minimum":0},
          "rrpCents":{"type":"integer","minimum":0},"unitSellPriceCents":{"type":"integer","minimum":0},
          "imageAssetId":{"type":["string","null"]},"sourceImageUrls":{"type":"array","maxItems":0,"items":{"type":"string"}},
          "notes":{"type":["string","null"]},"sortOrder":{"type":"integer"}
        },"required":["title","quantityMilli","unit","currency","costCents","rrpCents","unitSellPriceCents"],"additionalProperties":false}
        """);

    private static readonly JsonElement ProcurementStateSchema = ParseSchema(
        """{"type":"object","properties":{"isProcured":{"type":"boolean"},"procurementNotes":{"type":["string","null"]},"isUnavailable":{"type":"boolean"},"unavailableReason":{"type":["string","null"]},"estimatedArrivalDate":{"type":["string","null"]}},"required":["isProcured","isUnavailable"],"additionalProperties":false}""");

    private static readonly JsonElement LineItemAddSchema = BuildObjectSchema(
        new Dictionary<string, object> { ["jobId"] = new { type = "string" }, ["item"] = LineItemSchema },
        ["jobId", "item"]);
    private static readonly JsonElement LineItemUpdateSchema = BuildObjectSchema(
        new Dictionary<string, object> { ["jobId"] = new { type = "string" }, ["lineItemId"] = new { type = "string" }, ["item"] = LineItemSchema },
        ["jobId", "lineItemId", "item"]);
    private static readonly JsonElement ProcurementUpdateSchema = BuildObjectSchema(
        new Dictionary<string, object> { ["lineItemId"] = new { type = "string" }, ["state"] = ProcurementStateSchema },
        ["lineItemId", "state"]);

    private static JsonElement BuildObjectSchema(Dictionary<string, object> properties, string[] required)
        => JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false }, JsonOptions);

    private static readonly JsonElement CreateJobSchema = ParseSchema(
        """
        {
          "type":"object",
          "properties":{
            "jobGroupId":{"type":"string"},
            "name":{"type":"string","minLength":1,"maxLength":200},
            "description":{"type":["string","null"],"maxLength":2000},
            "status":{"type":"string","minLength":1,"maxLength":64},
            "timeZoneIana":{"type":"string","minLength":1,"maxLength":128},
            "defaultCurrency":{"type":"string","minLength":3,"maxLength":3},
            "poNumber":{"type":["string","null"],"maxLength":200},
            "defaultHourlyRateCents":{"type":"integer","minimum":0},
            "internalHourlyCostCents":{"type":["integer","null"],"minimum":0},
            "notes":{"type":["string","null"],"maxLength":4000}
          },
          "required":["jobGroupId","name","status","timeZoneIana","defaultCurrency","defaultHourlyRateCents"],
          "additionalProperties":false
        }
        """);

    private static readonly JsonElement TransferSchema = ParseSchema(
        """
        {
          "type":"object",
          "properties":{
            "sourceLineItemId":{"type":"string"},
            "targetJobId":{"type":["string","null"]},
            "newJob":{
              "type":["object","null"],
              "properties":{
                "jobGroupId":{"type":"string"},
                "name":{"type":"string","minLength":1,"maxLength":200},
                "description":{"type":["string","null"],"maxLength":2000},
                "status":{"type":"string","minLength":1,"maxLength":64},
                "timeZoneIana":{"type":"string","minLength":1,"maxLength":128},
                "defaultCurrency":{"type":"string","minLength":3,"maxLength":3},
                "poNumber":{"type":["string","null"],"maxLength":200},
                "defaultHourlyRateCents":{"type":"integer","minimum":0},
                "internalHourlyCostCents":{"type":["integer","null"],"minimum":0},
                "notes":{"type":["string","null"],"maxLength":4000}
              },
              "required":["jobGroupId","name","status","timeZoneIana","defaultCurrency","defaultHourlyRateCents"],
              "additionalProperties":false
            },
            "quantityMilli":{"type":"integer","minimum":1,"maximum":1000000000000},
            "copyProcurementState":{"type":"boolean"},
            "copyQuoteExclusion":{"type":"boolean"}
          },
          "required":["sourceLineItemId","quantityMilli"],
          "additionalProperties":false
        }
        """);

    private static readonly ImmutableArray<AgentToolDefinition> ToolDefinitions = CreateDefinitions();
    private static readonly IReadOnlyDictionary<string, AgentToolDefinition> DefinitionsByName =
        ToolDefinitions.ToDictionary(definition => definition.Name, StringComparer.Ordinal);

    private static AgentToolDefinition Definition(
        string name,
        string description,
        string schema,
        params AgentPermission[] permissions)
        => new()
        {
            Name = name,
            Description = description,
            InputSchema = ParseSchema(schema),
            Permissions = permissions.DistinctBy(permission => permission.ModuleKey).ToImmutableArray(),
            ProposesAction = name is "create_job" or "transfer_line_item" or "job_line_item_add" or "job_line_item_update" or "procurement_update"
        };

    private static AgentToolDefinition Definition(
        string name,
        string description,
        JsonElement schema,
        params AgentPermission[] permissions)
        => new()
        {
            Name = name,
            Description = description,
            InputSchema = schema,
            Permissions = permissions.DistinctBy(permission => permission.ModuleKey).ToImmutableArray(),
            ProposesAction = name is "create_job" or "transfer_line_item" or "job_line_item_add" or "job_line_item_update" or "procurement_update"
        };

    private static JsonElement ParseSchema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static ServiceException InvalidArguments()
        => new ValidationServiceException("The AI tool arguments were invalid.");

    private static ServiceException NotFoundSource()
        => new NotFoundServiceException("The selected record is no longer available.");

    private readonly record struct EntityKey(string EntityType, Guid Id);
    private sealed record SourceHint(Guid? ParentId = null, string? LookupName = null);
    private sealed record SourceRecord(AgentSource Source, SourceHint Hint);
    private sealed record JobContext(JobDto Job, ClientDto Client, JobGroupDto Group);
    private sealed class StrictArguments
    {
        private readonly JsonElement _root;
        private readonly HashSet<string> _allowedNames;

        public StrictArguments(JsonElement root, JsonElement schema)
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw InvalidArguments();
            _root = root;
            _allowedNames = schema.GetProperty("properties").EnumerateObject()
                .Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!_allowedNames.Contains(property.Name) || !seen.Add(property.Name))
                    throw InvalidArguments();
            }
        }

        public string RequiredString(string name, int maxLength)
        {
            var value = OptionalString(name, maxLength);
            if (string.IsNullOrWhiteSpace(value))
                throw InvalidArguments();
            return value.Trim();
        }

        public string? OptionalString(string name, int maxLength)
        {
            if (!TryGet(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.String)
                throw InvalidArguments();
            var text = value.GetString();
            if (text is null || text.Length > maxLength)
                throw InvalidArguments();
            return text;
        }

        public Guid RequiredGuid(string name)
        {
            var value = OptionalGuid(name);
            if (!value.HasValue)
                throw InvalidArguments();
            return value.Value;
        }

        public Guid? OptionalGuid(string name)
        {
            if (!TryGet(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.String ||
                !Guid.TryParseExact(value.GetString(), "D", out var id) ||
                id == Guid.Empty)
                throw InvalidArguments();
            return id;
        }

        public long RequiredInt64(string name)
        {
            var value = OptionalInt64(name);
            if (!value.HasValue)
                throw InvalidArguments();
            return value.Value;
        }

        public long? OptionalInt64(string name)
        {
            if (!TryGet(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
                throw InvalidArguments();
            return number;
        }

        public bool OptionalBoolean(string name)
        {
            if (!TryGet(name, out var value))
                return false;
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InvalidArguments();
            return value.GetBoolean();
        }

        public bool RequiredBoolean(string name)
        {
            if (!TryGet(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InvalidArguments();
            return value.GetBoolean();
        }

        public DateOnly? OptionalDate(string name)
        {
            var value = OptionalString(name, 10);
            if (value is null)
                return null;
            if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date))
                throw InvalidArguments();
            return date;
        }

        public JsonElement RequiredObject(string name)
            => OptionalObject(name) ?? throw InvalidArguments();

        public JsonElement[] OptionalArray(string name)
        {
            if (!TryGet(name, out var value))
                return [];
            if (value.ValueKind != JsonValueKind.Array)
                throw InvalidArguments();
            return value.EnumerateArray().ToArray();
        }

        public JsonElement? OptionalObject(string name)
        {
            if (!TryGet(name, out var value) || value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.Object)
                throw InvalidArguments();
            return value;
        }

        private bool TryGet(string name, out JsonElement value)
        {
            if (!_allowedNames.Contains(name))
                throw InvalidArguments();
            if (_root.TryGetProperty(name, out value))
                return true;
            value = default;
            return false;
        }
    }
}
