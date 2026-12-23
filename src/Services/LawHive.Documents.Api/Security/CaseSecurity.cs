using LawHive.Documents.Api.Data;
using LawHive.ServiceDefaults;
using Microsoft.EntityFrameworkCore;

namespace LawHive.Documents.Api.Security;

public static class AuditActions
{
    public const string CaseCreated = "case.created";
    public const string CaseViewed = "case.viewed";
    public const string CaseDeleted = "case.deleted";
    public const string DocumentsListed = "documents.listed";
    public const string DocumentUploaded = "document.uploaded";
    public const string DocumentViewed = "document.viewed";
    public const string DocumentDownloaded = "document.downloaded";
    public const string DocumentReprocessed = "document.reprocessed";
    public const string DocumentDeleted = "document.deleted";
    public const string FactsViewed = "facts.viewed";
    public const string DraftSaved = "draft.saved";
    public const string DraftViewed = "draft.viewed";
    public const string DraftUpdated = "draft.updated";
    public const string DraftDeleted = "draft.deleted";
    public const string DraftExported = "draft.exported";
    public const string MemberChanged = "member.changed";
    public const string MemberRemoved = "member.removed";
    public const string AuditViewed = "audit.viewed";
    public const string AccessDenied = "access.denied";
}

/// <summary>The caller of the current request: the person (from the service token) and the service that relayed it.</summary>
public sealed class RequestUser(IHttpContextAccessor accessor)
{
    public UserIdentity? User => UserIdentity.From(accessor.HttpContext?.User);
    public string? CallingService => accessor.HttpContext?.User.FindFirst(ServiceClaims.CallingService)?.Value;
}

/// <summary>Writes the append-only audit trail (database + the "LawHive.Audit" log category).</summary>
public sealed class AuditLog(DbContextOptions<LawHiveDbContext> dbOptions, RequestUser caller, IHttpContextAccessor accessor, ILoggerFactory loggers)
{
    private readonly ILogger _logger = loggers.CreateLogger("LawHive.Audit");

    public async Task RecordAsync(string action, string resourceType, object? resourceId, Guid? caseId, string? detail = null,
        string outcome = "success", CancellationToken ct = default)
    {
        var user = caller.User;
        var entry = new AuditEntity
        {
            At = DateTimeOffset.UtcNow,
            UserId = user?.Id ?? "anonymous",
            UserName = user?.Name,
            CallingService = caller.CallingService,
            Action = action,
            ResourceType = resourceType,
            ResourceId = resourceId?.ToString(),
            CaseId = caseId,
            Detail = detail is { Length: > 1000 } ? detail[..1000] : detail,
            Outcome = outcome,
            CorrelationId = accessor.HttpContext?.TraceIdentifier,
            RemoteIp = accessor.HttpContext?.Connection.RemoteIpAddress?.ToString()
        };
        _logger.LogInformation("AUDIT {Action} {Outcome} user={User} via={Service} {ResourceType}={ResourceId} case={Case} {Detail}",
            action, outcome, entry.UserId, entry.CallingService, resourceType, entry.ResourceId, caseId, detail);

        // Written through a separate context so an audit entry never drags along (or is lost with) unrelated pending changes.
        await using var auditDb = new LawHiveDbContext(dbOptions);
        auditDb.AuditLog.Add(entry);
        await auditDb.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Per-case access control. A user may touch a case only when listed in its members; owners additionally manage
/// membership, read the audit trail and delete the case. Denials answer 404 so case ids cannot be probed.
/// </summary>
public sealed class CaseAccess(LawHiveDbContext db, RequestUser caller, AuditLog audit)
{
    public async Task<CaseRole?> RoleAsync(Guid caseId, CancellationToken ct)
    {
        var user = caller.User;
        if (user is null) return null;
        var role = await db.CaseMembers.Where(m => m.CaseId == caseId && m.UserId == user.Id).Select(m => (CaseRole?)m.Role).FirstOrDefaultAsync(ct);
        return role;
    }

    /// <summary>Null when allowed; otherwise the result to return (401 without a user, 404 when not allowed).</summary>
    public async Task<IResult?> CheckAsync(Guid caseId, CaseRole required, string attemptedAction, CancellationToken ct)
    {
        if (caller.User is null) return Results.Problem("This endpoint requires a signed-in user.", statusCode: StatusCodes.Status401Unauthorized);
        var role = await RoleAsync(caseId, ct);
        if (role is not null && role >= required) return null;

        await audit.RecordAsync(AuditActions.AccessDenied, "case", caseId, caseId,
            $"{attemptedAction} requires {required}; caller is {(role?.ToString() ?? "not a member")}", "denied", ct);
        return Results.NotFound();
    }

    /// <summary>Ids of the cases the current user belongs to.</summary>
    public IQueryable<Guid> MyCaseIds()
    {
        var id = caller.User?.Id;
        return db.CaseMembers.Where(m => id != null && m.UserId == id).Select(m => m.CaseId);
    }
}
