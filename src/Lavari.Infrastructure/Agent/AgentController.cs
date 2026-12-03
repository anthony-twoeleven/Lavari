using System.Collections.Immutable;
using System.Text.Json;
using Lavari.Contracts.Agent;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lavari.Infrastructure.Agent;

public sealed partial class AgentService
{
    public async Task<ImmutableArray<AgentRunDto>> ListRunsAsync(int page = 1, CancellationToken ct = default)
    {
        RequireUser(ModuleKeys.AgentGovernance);
        var rows = await db.AgentRuns.AsNoTracking().OrderByDescending(r => r.CreatedAtUtc)
            .Skip(PageOffset(page)).Take(25).ToListAsync(ct);
        var result = ImmutableArray.CreateBuilder<AgentRunDto>();
        foreach (var run in rows) result.Add(await MapRunAsync(run, ct));
        return result.ToImmutable();
    }

    public async Task<ImmutableArray<AgentTraceDto>> GetTraceAsync(Guid runId, CancellationToken ct = default)
    {
        RequireUser(ModuleKeys.AgentGovernance);
        var run = await db.AgentRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new NotFoundServiceException("Run not found.");
        await EnsureRunAccessAsync(run, ct);
        return (await db.AgentTraces.AsNoTracking().Where(t => t.RunId == runId).OrderBy(t => t.OccurredAtUtc).Take(200)
            .Select(t => new AgentTraceDto
            {
                Id = t.Id, RunId = t.RunId, Kind = t.Kind, Name = t.Name, Outcome = t.Outcome,
                ErrorCode = t.ErrorCode, PlanId = t.PlanId, CorrelationId = t.CorrelationId,
                OccurredAtUtc = t.OccurredAtUtc, InputTokens = t.InputTokens, OutputTokens = t.OutputTokens
            }).ToListAsync(ct)).ToImmutableArray();
    }

    public async Task<ImmutableArray<AgentFailureDto>> ListFailuresAsync(int page = 1, CancellationToken ct = default)
    {
        RequireUser(ModuleKeys.AgentGovernance);
        var failures = await db.AgentFailures.AsNoTracking().Include(f => f.Run).OrderByDescending(f => f.CreatedAtUtc)
            .Skip(PageOffset(page)).Take(25).ToListAsync(ct);
        var result = ImmutableArray.CreateBuilder<AgentFailureDto>();
        foreach (var f in failures)
        {
            // Failure messages can include a user's correction. Apply the same
            // source restrictions as the answer they refer to.
            try { await EnsureRunAccessAsync(f.Run, ct); }
            catch (ServiceException ex) when (ex is ForbiddenServiceException or NotFoundServiceException) { continue; }
            result.Add(new AgentFailureDto { Id = f.Id, RunId = f.RunId, Category = f.Category, Message = f.Message,
                State = f.State, ConcurrencyToken = f.ConcurrencyToken, GuidanceId = f.GuidanceId });
        }
        return result.ToImmutable();
    }

    public async Task<ImmutableArray<AgentGuidanceDto>> ListGuidanceAsync(bool includeDeleted = false, CancellationToken ct = default)
    {
        RequireUser(ModuleKeys.AgentGovernance, includeDeleted ? AccessLevel.Delete : AccessLevel.Read);
        var query = includeDeleted ? db.AgentGuidance.IgnoreQueryFilters() : db.AgentGuidance;
        var modules = actor.EffectivePermissions.Where(p => p.Value >= AccessLevel.Read).Select(p => p.Key).ToArray();
        var rows = await query.AsNoTracking().Where(g => modules.Contains(g.ModuleKey) &&
            (!g.JobId.HasValue || modules.Contains(ModuleKeys.Jobs) && db.Jobs.Any(j => j.Id == g.JobId && j.DeletedAtUtc == null)))
            .OrderBy(g => g.Title).Take(100).ToListAsync(ct);
        var result = ImmutableArray.CreateBuilder<AgentGuidanceDto>();
        foreach (var row in rows)
        {
            if (row.SourceFailureId.HasValue)
            {
                var failure = await db.AgentFailures.AsNoTracking().Include(f => f.Run)
                    .SingleOrDefaultAsync(f => f.Id == row.SourceFailureId, ct);
                if (failure is null) continue;
                try { await EnsureRunAccessAsync(failure.Run, ct); }
                catch (ServiceException ex) when (ex is ForbiddenServiceException or NotFoundServiceException) { continue; }
            }
            result.Add(MapGuidance(row));
        }
        return result.ToImmutable();
    }

    public async Task<AgentGuidanceDto> SaveGuidanceAsync(Guid? id, AgentGuidanceRequest request, CancellationToken ct = default)
    {
        var user = RequireUser(ModuleKeys.AgentGovernance, AccessLevel.Alter);
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 200 ||
            string.IsNullOrWhiteSpace(request.Instruction) || request.Instruction.Length > 4000 ||
            !PermissionRegistry.IsRegistered(request.ModuleKey) ||
            request.ModuleKey is ModuleKeys.RolesAndPermissions or ModuleKeys.Users or ModuleKeys.ApplicationVariables or ModuleKeys.OperationalErrors)
            throw new ValidationServiceException("Provide a title, bounded guidance and a supported business module.");
        permissions.Require(request.ModuleKey, AccessLevel.Read);
        if (request.JobId.HasValue)
        {
            permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
            if (!await db.Jobs.AnyAsync(j => j.Id == request.JobId, ct))
                throw new NotFoundServiceException("Guidance job not found.");
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        AgentGuidanceEntity entity;
        if (id.HasValue)
        {
            entity = await db.AgentGuidance.SingleOrDefaultAsync(g => g.Id == id, ct)
                ?? throw new NotFoundServiceException("Guidance not found.");
            permissions.Require(entity.ModuleKey, AccessLevel.Read);
            if (entity.JobId.HasValue) permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
            CheckVersion(entity, request.ConcurrencyToken);
        }
        else
        {
            entity = new AgentGuidanceEntity { Id = ids.NewId(), SourceFailureId = request.SourceFailureId };
            db.AgentGuidance.Add(entity);
        }
        entity.Title = request.Title.Trim();
        entity.Instruction = request.Instruction.Trim();
        entity.ModuleKey = request.ModuleKey;
        entity.JobId = request.JobId;
        entity.IsActive = request.IsActive;
        entity.ApprovedByUserId = request.IsActive ? user : null;
        entity.ApprovedAtUtc = request.IsActive ? time.GetUtcNow() : null;
        if (request.SourceFailureId.HasValue)
        {
            var failure = await db.AgentFailures.Include(f => f.Run).SingleOrDefaultAsync(f => f.Id == request.SourceFailureId, ct)
                ?? throw new NotFoundServiceException("Failure record not found.");
            await EnsureRunAccessAsync(failure.Run, ct);
            if (failure.GuidanceId.HasValue && failure.GuidanceId != entity.Id)
                throw new ConflictServiceException("This failure already has a guidance draft.");
            failure.GuidanceId = entity.Id;
            failure.State = "ConvertedToGuidance";
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return MapGuidance(entity);
    }

    public async Task SetGuidanceDeletedAsync(Guid id, bool deleted, AgentVersionRequest request, CancellationToken ct = default)
    {
        RequireUser(ModuleKeys.AgentGovernance, AccessLevel.Delete);
        var g = await db.AgentGuidance.IgnoreQueryFilters().SingleOrDefaultAsync(g => g.Id == id, ct)
            ?? throw new NotFoundServiceException("Guidance not found.");
        permissions.Require(g.ModuleKey, AccessLevel.Read);
        if (g.JobId.HasValue) permissions.Require(ModuleKeys.Jobs, AccessLevel.Read);
        CheckVersion(g, request.ConcurrencyToken);
        if (g.JobId.HasValue && !await db.Jobs.AnyAsync(j => j.Id == g.JobId, ct))
            throw new ConflictServiceException("Restore the job before restoring its guidance.");
        g.IsActive = false;
        g.DeletedAtUtc = deleted ? time.GetUtcNow() : null;
        g.DeletedBy = deleted ? actor.ActorId!.Value.ToString("D") : null;
        await db.SaveChangesAsync(ct);
    }

    private static int PageOffset(int page) => page is >= 1 and <= 10000 ? (page - 1) * 25 :
        throw new ValidationServiceException("Provide a valid page number.");

    private static AgentGuidanceDto MapGuidance(AgentGuidanceEntity g) => new()
    {
        Id = g.Id, Title = g.Title, Instruction = g.Instruction, ModuleKey = g.ModuleKey, JobId = g.JobId,
        IsActive = g.IsActive, IsDeleted = g.IsDeleted, ConcurrencyToken = g.ConcurrencyToken
    };
}
