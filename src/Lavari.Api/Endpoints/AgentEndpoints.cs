using Lavari.Application.Abstractions;
using Lavari.Contracts.Agent;
using Lavari.Domain.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Lavari.Api.Endpoints;

public static class AgentEndpoints
{
    public static IEndpointRouteBuilder MapLavariAgent(this IEndpointRouteBuilder app)
    {
        var agent = app.MapGroup("/api/agent").RequireAuthorization();
        agent.MapGet("/conversations", (IAgentService svc, CancellationToken ct) => svc.ListConversationsAsync(ct));
        agent.MapPost("/conversations", (IAgentService svc, CancellationToken ct) => svc.CreateConversationAsync(ct));
        agent.MapGet("/conversations/{id:guid}", (Guid id, IAgentService svc, CancellationToken ct) => svc.GetConversationAsync(id, ct));
        agent.MapPost("/conversations/{id:guid}/delete", async (Guid id, AgentVersionRequest req, IAgentService svc, CancellationToken ct) =>
        {
            await svc.DeleteConversationAsync(id, req, ct);
            return Results.NoContent();
        });
        agent.MapPost("/conversations/{id:guid}/messages", (Guid id, AgentMessageRequest req, IAgentService svc, CancellationToken ct) =>
            svc.SubmitAsync(id, req, ct));
        agent.MapGet("/runs/{id:guid}", (Guid id, IAgentService svc, CancellationToken ct) => svc.GetRunAsync(id, ct));
        agent.MapPost("/runs/{id:guid}/cancel", (Guid id, IAgentService svc, CancellationToken ct) => svc.CancelAsync(id, ct));
        agent.MapGet("/plans/{id:guid}", (Guid id, IAgentService svc, CancellationToken ct) => svc.GetPlanAsync(id, ct));
        agent.MapPost("/plans/{id:guid}/approve", (Guid id, AgentVersionRequest req, IAgentService svc, CancellationToken ct) => svc.ApproveAsync(id, req, ct));
        agent.MapPost("/plans/{id:guid}/reject", (Guid id, AgentVersionRequest req, IAgentService svc, CancellationToken ct) => svc.RejectAsync(id, req, ct));
        agent.MapPost("/plans/{id:guid}/revert", (Guid id, AgentVersionRequest req, IAgentService svc, CancellationToken ct) => svc.RevertAsync(id, req, ct));
        agent.MapGet("/plans/{id:guid}/revert-preview", (Guid id, IAgentService svc, CancellationToken ct) => svc.PreviewRevertAsync(id, ct));
        agent.MapGet("/controller/runs", (IAgentService svc, int page = 1, CancellationToken ct = default) => svc.ListRunsAsync(page, ct));
        agent.MapGet("/controller/runs/{id:guid}/trace", (Guid id, IAgentService svc, CancellationToken ct) => svc.GetTraceAsync(id, ct));
        agent.MapGet("/controller/failures", (IAgentService svc, int page = 1, CancellationToken ct = default) => svc.ListFailuresAsync(page, ct));
        agent.MapGet("/controller/guidance", (IAgentService svc, bool includeDeleted = false, CancellationToken ct = default) => svc.ListGuidanceAsync(includeDeleted, ct));
        agent.MapPost("/controller/guidance", (AgentGuidanceRequest req, IAgentService svc, CancellationToken ct) => svc.SaveGuidanceAsync(null, req, ct));
        agent.MapPut("/controller/guidance/{id:guid}", (Guid id, AgentGuidanceRequest req, IAgentService svc, CancellationToken ct) => svc.SaveGuidanceAsync(id, req, ct));
        agent.MapPost("/controller/guidance/{id:guid}/delete", async (Guid id, AgentVersionRequest req, IAgentService svc, CancellationToken ct) =>
        {
            await svc.SetGuidanceDeletedAsync(id, true, req, ct);
            return Results.NoContent();
        });
        agent.MapPost("/controller/guidance/{id:guid}/restore", async (Guid id, AgentVersionRequest req, IAgentService svc, CancellationToken ct) =>
        {
            await svc.SetGuidanceDeletedAsync(id, false, req, ct);
            return Results.NoContent();
        });
        agent.MapGet("/tools", (IPermissionEvaluator perms, IAgentToolRegistry tools) =>
        {
            perms.Require(ModuleKeys.AgentAssistant, AccessLevel.Read);
            return Results.Ok(tools.Definitions.Where(d => d.Permissions.All(p => perms.Has(p.ModuleKey, p.Level)))
                .Select(d => new { name = d.Name, description = d.Description, inputSchema = d.InputSchema,
                    annotations = new { readOnlyHint = !d.ProposesAction, destructiveHint = false } }));
        });
        return app;
    }
}
