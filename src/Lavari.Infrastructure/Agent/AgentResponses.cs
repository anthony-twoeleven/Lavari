using System.Collections.Immutable;
using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Contracts.Agent;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Integrations;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lavari.Infrastructure.Agent;

public sealed partial class AgentService
{
    internal async Task EnsureRunAccessAsync(AgentRunEntity run, CancellationToken ct)
    {
        foreach (var module in Read<string[]>(run.RequiredModulesJson))
            permissions.Require(module, AccessLevel.Read);
        var registry = services.GetRequiredService<IAgentToolRegistry>();
        foreach (var source in Read<AgentSource[]>(run.SourcesJson))
            await registry.HydrateAsync(source.EntityType, source.EntityId, ct);
    }

    internal async Task<AgentRunDto> MapRunAsync(AgentRunEntity run, CancellationToken ct)
    {
        var header = MapRunHeader(run);
        try
        {
            await EnsureRunAccessAsync(run, ct);
            var plans = await db.AgentActionPlans.AsNoTracking().Where(p => p.RunId == run.Id)
                .OrderBy(p => p.CreatedAtUtc).ToListAsync(ct);
            var response = run.ResponseJson is null ? null : Read<AgentResponseDto>(run.ResponseJson);
            if (response is not null) response = await HydrateResponseAsync(response, ct);
            return header with { Response = response, Plans = plans.Select(MapPlan).ToImmutableArray() };
        }
        catch (ServiceException ex) when (ex is ForbiddenServiceException or NotFoundServiceException)
        {
            // Free-text answers and plans may quote any retrieved source, not only
            // the visible citations. Redact the whole turn after access is lost.
            return header with { Question = "This turn contains sources that are no longer accessible.",
                Response = null, ErrorCode = "AGENT_SOURCE_UNAVAILABLE",
                ErrorMessage = "The answer and its plans are hidden because access to a source changed." };
        }
    }

    private async Task<AgentResponseDto> HydrateResponseAsync(AgentResponseDto response, CancellationToken ct)
    {
        var registry = services.GetRequiredService<IAgentToolRegistry>();
        var blocks = ImmutableArray.CreateBuilder<AgentBlockDto>();
        foreach (var block in response.Blocks)
        {
            var result = block;
            if (block.Type == "entity_ref")
                result = block with { Entity = await registry.HydrateAsync(block.EntityType!, block.EntityId!.Value, ct) };
            if (block.Type == "entity_list")
            {
                var items = ImmutableArray.CreateBuilder<AgentEntityReferenceDto>();
                foreach (var item in block.Items)
                    items.Add(item with { Entity = await registry.HydrateAsync(item.EntityType, item.EntityId, ct) });
                result = block with { Items = items.ToImmutable() };
            }
            if (block.Type == "links")
            {
                var links = ImmutableArray.CreateBuilder<AgentLinkDto>();
                foreach (var link in block.Links)
                {
                    var url = link.Url;
                    if (link.EntityId.HasValue)
                        url = (await registry.HydrateAsync(link.EntityType!, link.EntityId.Value, ct)).Url;
                    links.Add(link with { Url = url });
                }
                result = block with { Links = links.ToImmutable() };
            }
            blocks.Add(result);
        }
        return response with { Blocks = blocks.ToImmutable() };
    }

    internal static AgentResponseDto ValidateResponse(string text, IReadOnlyCollection<AgentSource> sources,
        IReadOnlyCollection<string> externalUrls, IReadOnlyCollection<Guid> plans)
    {
        try
        {
            if (text.Length > 20000) throw InvalidResponse();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("schemaVersion", out var version) ||
                !version.TryGetInt32(out var schemaVersion) || schemaVersion != 1 ||
                UntrustedJson.HasDuplicateProperties(doc.RootElement)) throw InvalidResponse();
            var response = Read<AgentResponseDto>(text);
            if (response.SchemaVersion != 1 || response.Blocks.IsDefaultOrEmpty || response.Blocks.Length > 16) throw InvalidResponse();
            bool Known(string? kind, Guid? id) => id.HasValue && sources.Any(s => s.EntityType == kind && s.EntityId == id.Value);
            foreach (var block in response.Blocks)
            {
                if (block is null || block.Entity is not null || block.Text?.Length > 10000 || block.Items.IsDefault ||
                    block.Items.Length > 25 || block.Links.IsDefault || block.Links.Length > 8 ||
                    block.Values.IsDefault || block.Values.Length > 25)
                    throw InvalidResponse();
                switch (block.Type)
                {
                    case "text":
                        if (string.IsNullOrWhiteSpace(block.Text)) throw InvalidResponse();
                        break;
                    case "entity_ref":
                        if (!Known(block.EntityType, block.EntityId)) throw InvalidResponse();
                        break;
                    case "entity_list":
                        if (block.Items.IsEmpty || block.Items.Any(i => i is null || i.Entity is not null || !Known(i.EntityType, i.EntityId))) throw InvalidResponse();
                        break;
                    case "links":
                        if (block.Links.IsEmpty) throw InvalidResponse();
                        foreach (var link in block.Links)
                        {
                            if (link is null || string.IsNullOrWhiteSpace(link.Label) || link.Label.Length > 200 ||
                                (link.EntityId.HasValue ? !Known(link.EntityType, link.EntityId) || link.Url is not null :
                                    link.Url is null || !externalUrls.Contains(link.Url) ||
                                    !Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0))
                                throw InvalidResponse();
                        }
                        break;
                    case "key_value":
                        if (block.Values.IsEmpty || block.Values.Any(v => v is null ||
                            string.IsNullOrWhiteSpace(v.Label) || v.Label.Length > 200 || v.Value is null || v.Value.Length > 2000)) throw InvalidResponse();
                        break;
                    case "clarification_form":
                        if (block.FormKind != "create_job") throw InvalidResponse();
                        break;
                    case "action_plan":
                        if (!block.PlanId.HasValue || !plans.Contains(block.PlanId.Value)) throw InvalidResponse();
                        break;
                    default:
                        throw InvalidResponse();
                }
            }
            return response;
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static ExternalIntegrationServiceException InvalidResponse() => new(
        "The assistant returned an invalid structured response.",
        possibleCause: "Retry the question. No proposed business action was executed.",
        failureClassification: "agent_schema");
}
