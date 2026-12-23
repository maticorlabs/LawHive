using System.Security.Cryptography;
using LawHive.Contracts;
using LawHive.Documents.Api;
using LawHive.Documents.Api.Clients;
using LawHive.Documents.Api.Data;
using LawHive.Documents.Api.Export;
using LawHive.Documents.Api.Processing;
using LawHive.Documents.Api.Security;
using LawHive.Documents.Api.Storage;
using LawHive.ServiceDefaults;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("documents");

builder.Services.Configure<DocumentsOptions>(builder.Configuration.GetSection(DocumentsOptions.Section));
var docOptions = builder.Configuration.GetSection(DocumentsOptions.Section).Get<DocumentsOptions>() ?? new DocumentsOptions();
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = docOptions.MaxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = docOptions.MaxUploadBytes);

builder.Services.AddDbContext<LawHiveDbContext>((sp, o) =>
{
    // Resolved at runtime so hosts (and tests) can override the location through configuration.
    var configured = sp.GetRequiredService<IOptions<DocumentsOptions>>().Value.DatabasePath;
    var dbPath = Path.IsPathRooted(configured) ? configured : Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, configured);
    Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
    o.UseSqlite($"Data Source={dbPath}");
});

builder.Services.AddSingleton<LocalFileStore>();
builder.Services.AddSingleton<IFileStore>(sp => sp.GetRequiredService<LocalFileStore>());
builder.Services.AddScoped<RequestUser>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddScoped<CaseAccess>();
builder.Services.AddSingleton<ProcessingQueue>();
builder.Services.AddSingleton<DocumentProcessor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DocumentProcessor>());

// Long-running pipeline calls (OCR of a 300-page scan, LLM intake on CPU) are not retried; index calls are.
builder.Services.AddServiceClient<IExtractionClient, ExtractionClient>(e => e.Extraction, TimeSpan.FromMinutes(45), maxRetries: 0);
builder.Services.AddServiceClient<IIndexClient, IndexClient>(e => e.Index, TimeSpan.FromMinutes(10));
builder.Services.AddServiceClient<IAgentsClient, AgentsClient>(e => e.Agents, TimeSpan.FromMinutes(45), maxRetries: 0);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<LawHiveDbContext>();
    db.Database.EnsureCreated();
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    var opts = scope.ServiceProvider.GetRequiredService<IOptions<DocumentsOptions>>().Value;
    SchemaUpgrader.Apply(db, opts.Security.LegacyCaseOwner, app.Logger);
    var store = scope.ServiceProvider.GetRequiredService<LocalFileStore>(); // also fails fast when the storage key is unavailable
    if (opts.Encryption.EncryptExistingFilesOnStartup) store.EncryptExistingFiles();
}

app.MapDefaultEndpoints();
var api = app.MapGroup("/api");

// Every endpoint below runs for a signed-in user (carried in the service token) and checks that user's role on the case.
// Viewing, downloading, exporting and deleting case material is written to the audit log.

// ------------------------------------------------------------------ Cases

api.MapPost("/cases", async (CreateCaseRequest request, LawHiveDbContext db, RequestUser caller, AuditLog audit, CancellationToken ct) =>
{
    if (caller.User is not { } user) return Results.Problem("Creating a case requires a signed-in user.", statusCode: 401);
    if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.ClientName))
        return Results.ValidationProblem(new Dictionary<string, string[]> { ["title/clientName"] = ["Title and client name are required."] });
    var entity = new CaseEntity
    {
        Id = Guid.NewGuid(),
        Title = request.Title.Trim(),
        ClientName = request.ClientName.Trim(),
        MatterType = request.MatterType?.Trim(),
        Description = request.Description?.Trim(),
        CreatedAt = DateTimeOffset.UtcNow
    };
    entity.Members.Add(new CaseMemberEntity
    {
        CaseId = entity.Id, UserId = user.Id, DisplayName = user.Name, Role = CaseRole.Owner, AddedAt = entity.CreatedAt, AddedBy = user.Id
    });
    db.Cases.Add(entity);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.CaseCreated, "case", entity.Id, entity.Id, entity.Title, ct: ct);
    return Results.Created($"/api/cases/{entity.Id}", entity.ToDto(0));
}).WithName("CreateCase");

api.MapGet("/cases", async (LawHiveDbContext db, CaseAccess access, CancellationToken ct) =>
{
    var mine = access.MyCaseIds();
    var cases = await db.Cases.Where(c => mine.Contains(c.Id)).OrderByDescending(c => c.CreatedAt)
        .Select(c => new { Case = c, Count = c.Documents.Count })
        .ToListAsync(ct);
    return Results.Ok(cases.Select(x => x.Case.ToDto(x.Count)));
}).WithName("ListCases");

api.MapGet("/cases/{id:guid}", async (Guid id, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "view case", ct) is { } denied) return denied;
    var c = await db.Cases.Where(c => c.Id == id).Select(c => new { Case = c, Count = c.Documents.Count }).FirstOrDefaultAsync(ct);
    if (c is null) return Results.NotFound();
    await audit.RecordAsync(AuditActions.CaseViewed, "case", id, id, ct: ct);
    return Results.Ok(c.Case.ToDto(c.Count));
}).WithName("GetCase");

api.MapDelete("/cases/{id:guid}", async (Guid id, LawHiveDbContext db, IFileStore files, IIndexClient index, CaseAccess access, AuditLog audit,
    ILogger<Program> logger, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Owner, "delete case", ct) is { } denied) return denied;
    var entity = await db.Cases.FindAsync([id], ct);
    if (entity is null) return Results.NotFound();
    db.Facts.RemoveRange(db.Facts.Where(f => f.CaseId == id));
    db.Drafts.RemoveRange(db.Drafts.Where(d => d.CaseId == id));
    db.CaseMembers.RemoveRange(db.CaseMembers.Where(m => m.CaseId == id));
    db.Cases.Remove(entity);
    await db.SaveChangesAsync(ct);
    files.DeleteCase(id);
    try { await index.DeleteCaseAsync(id, ct); }
    catch (Exception ex) { logger.LogWarning(ex, "Index cleanup failed for case {Case}", id); }
    await audit.RecordAsync(AuditActions.CaseDeleted, "case", id, id, entity.Title, ct: ct);
    return Results.NoContent();
}).WithName("DeleteCase");

// ------------------------------------------------------------------ Members & audit

api.MapGet("/cases/{id:guid}/members", async (Guid id, LawHiveDbContext db, CaseAccess access, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "list members", ct) is { } denied) return denied;
    var members = await db.CaseMembers.Where(m => m.CaseId == id).ToListAsync(ct);
    return Results.Ok(members.OrderByDescending(m => m.Role).ThenBy(m => m.UserId)
        .Select(m => new CaseMemberDto(m.UserId, m.DisplayName, m.Role.ToString(), m.AddedAt, m.AddedBy)));
}).WithName("ListCaseMembers");

api.MapPut("/cases/{id:guid}/members/{userId}", async (Guid id, string userId, SetCaseMemberRequest request, LawHiveDbContext db,
    CaseAccess access, RequestUser caller, AuditLog audit, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Owner, "manage members", ct) is { } denied) return denied;
    if (string.IsNullOrWhiteSpace(userId) || userId.Length > 200)
        return Results.ValidationProblem(new Dictionary<string, string[]> { ["userId"] = ["A user id is required."] });
    if (!Enum.TryParse<CaseRole>(request.Role, ignoreCase: true, out var role) || !Enum.IsDefined(role))
        return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["Role must be Owner or Member."] });

    var member = await db.CaseMembers.FindAsync([id, userId], ct);
    if (member is null)
    {
        member = new CaseMemberEntity
        {
            CaseId = id, UserId = userId, Role = role, DisplayName = request.DisplayName?.Trim(), AddedAt = DateTimeOffset.UtcNow, AddedBy = caller.User!.Id
        };
        db.CaseMembers.Add(member);
    }
    else
    {
        if (member.Role == CaseRole.Owner && role != CaseRole.Owner && !await HasAnotherOwner(db, id, userId, ct))
            return Results.Problem("A case must keep at least one owner.", statusCode: 409);
        member.Role = role;
        if (!string.IsNullOrWhiteSpace(request.DisplayName)) member.DisplayName = request.DisplayName.Trim();
    }
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.MemberChanged, "member", userId, id, $"role={role}", ct: ct);
    return Results.Ok(new CaseMemberDto(member.UserId, member.DisplayName, member.Role.ToString(), member.AddedAt, member.AddedBy));
}).WithName("SetCaseMember");

api.MapDelete("/cases/{id:guid}/members/{userId}", async (Guid id, string userId, LawHiveDbContext db, CaseAccess access, RequestUser caller,
    AuditLog audit, CancellationToken ct) =>
{
    // Owners remove anyone; members may remove themselves (leave the case).
    var self = caller.User?.Id == userId;
    if (await access.CheckAsync(id, self ? CaseRole.Member : CaseRole.Owner, "remove member", ct) is { } denied) return denied;
    var member = await db.CaseMembers.FindAsync([id, userId], ct);
    if (member is null) return Results.NotFound();
    if (member.Role == CaseRole.Owner && !await HasAnotherOwner(db, id, userId, ct))
        return Results.Problem("A case must keep at least one owner.", statusCode: 409);
    db.CaseMembers.Remove(member);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.MemberRemoved, "member", userId, id, ct: ct);
    return Results.NoContent();
}).WithName("RemoveCaseMember");

api.MapGet("/cases/{id:guid}/audit", async (Guid id, int? take, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Owner, "view audit log", ct) is { } denied) return denied;
    await audit.RecordAsync(AuditActions.AuditViewed, "case", id, id, ct: ct);
    var entries = await db.AuditLog.Where(a => a.CaseId == id).OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 200, 1, 1000)).ToListAsync(ct);
    return Results.Ok(entries.Select(a => new AuditEntryDto(a.Id, a.At, a.UserId, a.UserName, a.CallingService, a.Action, a.ResourceType,
        a.ResourceId, a.Detail, a.Outcome, a.CorrelationId)));
}).WithName("GetCaseAudit");

// ------------------------------------------------------------------ Documents

api.MapPost("/cases/{id:guid}/documents", async (Guid id, IFormFileCollection files, [FromQuery] bool? forceOcr,
    LawHiveDbContext db, IFileStore store, ProcessingQueue queue, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "upload documents", ct) is { } denied) return denied;
    if (!await db.Cases.AnyAsync(c => c.Id == id, ct)) return Results.NotFound();
    if (files.Count == 0) return Results.Problem("No files uploaded", statusCode: 400);

    var created = new List<DocumentDto>();
    foreach (var file in files.Where(f => f.Length > 0))
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));

        var duplicate = await db.Documents.FirstOrDefaultAsync(d => d.CaseId == id && d.Sha256 == sha, ct);
        if (duplicate is not null)
        {
            created.Add(duplicate.ToDto(await db.Facts.CountAsync(f => f.DocumentId == duplicate.Id, ct)));
            continue;
        }

        var docId = Guid.NewGuid();
        var safeName = Path.GetFileName(file.FileName);
        var entity = new DocumentEntity
        {
            Id = docId,
            CaseId = id,
            FileName = string.IsNullOrWhiteSpace(safeName) ? "document" : safeName,
            ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
            SizeBytes = bytes.LongLength,
            Sha256 = sha,
            StoragePath = await store.SaveAsync(id, docId, safeName, bytes, ct),
            Status = DocumentStatus.Queued,
            UploadedAt = DateTimeOffset.UtcNow
        };
        db.Documents.Add(entity);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditActions.DocumentUploaded, "document", docId, id, $"{entity.FileName} ({entity.SizeBytes} bytes, sha256 {sha})", ct: ct);
        await queue.EnqueueAsync(new ProcessingJob(docId, forceOcr ?? false), ct);
        created.Add(entity.ToDto(0));
    }
    return Results.Accepted($"/api/cases/{id}/documents", created);
}).DisableAntiforgery().WithName("UploadDocuments");

api.MapGet("/cases/{id:guid}/documents", async (Guid id, LawHiveDbContext db, CaseAccess access, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "list documents", ct) is { } denied) return denied;
    var docs = await db.Documents.Where(d => d.CaseId == id).OrderBy(d => d.UploadedAt).ToListAsync(ct);
    var counts = await db.Facts.Where(f => f.CaseId == id).GroupBy(f => f.DocumentId)
        .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
    return Results.Ok(docs.Select(d => d.ToDto(counts.GetValueOrDefault(d.Id))));
}).WithName("ListDocuments");

api.MapGet("/documents/{id:guid}", async (Guid id, LawHiveDbContext db, CaseAccess access, CancellationToken ct) =>
{
    var doc = await db.Documents.FindAsync([id], ct);
    if (doc is null) return Results.NotFound();
    if (await access.CheckAsync(doc.CaseId, CaseRole.Member, "view document metadata", ct) is { } denied) return denied;
    return Results.Ok(doc.ToDto(await db.Facts.CountAsync(f => f.DocumentId == id, ct)));
}).WithName("GetDocument");

api.MapGet("/documents/{id:guid}/text", async (Guid id, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var doc = await db.Documents.FindAsync([id], ct);
    if (doc is null) return Results.NotFound();
    if (await access.CheckAsync(doc.CaseId, CaseRole.Member, "view document text", ct) is { } denied) return denied;
    await audit.RecordAsync(AuditActions.DocumentViewed, "document", id, doc.CaseId, doc.FileName, ct: ct);
    var stored = Mapping.Deserialize<StoredExtraction>(doc.ExtractionJson);
    return Results.Ok(new DocumentTextDto(doc.Id, doc.FileName, stored?.Pages ?? [], stored?.Email));
}).WithName("GetDocumentText");

api.MapGet("/documents/{id:guid}/file", async (Guid id, LawHiveDbContext db, IFileStore store, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var doc = await db.Documents.FindAsync([id], ct);
    if (doc is null) return Results.NotFound();
    if (await access.CheckAsync(doc.CaseId, CaseRole.Member, "download document", ct) is { } denied) return denied;
    var bytes = await store.ReadAsync(doc.StoragePath, ct);
    await audit.RecordAsync(AuditActions.DocumentDownloaded, "document", id, doc.CaseId, doc.FileName, ct: ct);
    return Results.File(bytes, doc.ContentType, doc.FileName);
}).WithName("DownloadDocument");

api.MapPost("/documents/{id:guid}/reprocess", async (Guid id, [FromQuery] bool? forceOcr, LawHiveDbContext db, ProcessingQueue queue,
    CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var doc = await db.Documents.FindAsync([id], ct);
    if (doc is null) return Results.NotFound();
    if (await access.CheckAsync(doc.CaseId, CaseRole.Member, "reprocess document", ct) is { } denied) return denied;
    doc.Status = DocumentStatus.Queued;
    doc.Error = null;
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.DocumentReprocessed, "document", id, doc.CaseId, doc.FileName, ct: ct);
    await queue.EnqueueAsync(new ProcessingJob(id, forceOcr ?? false), ct);
    return Results.Accepted($"/api/documents/{id}", doc.ToDto(0));
}).WithName("ReprocessDocument");

api.MapDelete("/documents/{id:guid}", async (Guid id, LawHiveDbContext db, IFileStore store, IIndexClient index, CaseAccess access, AuditLog audit,
    ILogger<Program> logger, CancellationToken ct) =>
{
    var doc = await db.Documents.FindAsync([id], ct);
    if (doc is null) return Results.NotFound();
    if (await access.CheckAsync(doc.CaseId, CaseRole.Member, "delete document", ct) is { } denied) return denied;
    db.Documents.Remove(doc);
    await db.SaveChangesAsync(ct);
    store.Delete(doc.StoragePath);
    try { await index.DeleteDocumentAsync(doc.CaseId, id, ct); }
    catch (Exception ex) { logger.LogWarning(ex, "Index cleanup failed for document {Document}", id); }
    await audit.RecordAsync(AuditActions.DocumentDeleted, "document", id, doc.CaseId, doc.FileName, ct: ct);
    return Results.NoContent();
}).WithName("DeleteDocument");

// ------------------------------------------------------------------ Facts

api.MapGet("/cases/{id:guid}/facts", async (Guid id, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "view facts", ct) is { } denied) return denied;
    if (!await db.Cases.AnyAsync(c => c.Id == id, ct)) return Results.NotFound();
    var docs = await db.Documents.Where(d => d.CaseId == id).ToListAsync(ct);
    var names = docs.ToDictionary(d => d.Id, d => d.FileName);
    var facts = await db.Facts.Where(f => f.CaseId == id).ToListAsync(ct);
    await audit.RecordAsync(AuditActions.FactsViewed, "case", id, id, $"{facts.Count} facts", ct: ct);
    return Results.Ok(new CaseFactsDto(
        id,
        facts.OrderBy(f => names.GetValueOrDefault(f.DocumentId)).ThenBy(f => f.PageNumber).Select(f => f.ToContract(names.GetValueOrDefault(f.DocumentId))).ToList(),
        docs.Select(d => new DocumentSummaryDto(d.Id, d.FileName, d.DocumentType, d.DocumentDate, d.Summary, d.Parties)).ToList()));
}).WithName("GetCaseFacts");

// ------------------------------------------------------------------ Drafts

api.MapPost("/cases/{id:guid}/drafts", async (Guid id, DraftResponse draft, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "save draft", ct) is { } denied) return denied;
    if (!await db.Cases.AnyAsync(c => c.Id == id, ct)) return Results.NotFound();
    var draftId = draft.DraftId == Guid.Empty ? Guid.NewGuid() : draft.DraftId;
    // A client-chosen id must never collide with (or overwrite) a draft of another case.
    if (await db.Drafts.AnyAsync(d => d.Id == draftId, ct)) return Results.Problem("A draft with this id already exists.", statusCode: 409);
    var entity = new DraftEntity
    {
        Id = draftId,
        CaseId = id,
        DraftType = draft.DraftType,
        Title = draft.Title,
        Content = draft.Content,
        SourcesJson = Mapping.Serialize(draft.Sources),
        PlaceholdersJson = Mapping.Serialize(draft.Placeholders),
        VerificationJson = Mapping.Serialize(draft.Verification),
        CreatedAt = draft.CreatedAt == default ? DateTimeOffset.UtcNow : draft.CreatedAt,
        UpdatedAt = DateTimeOffset.UtcNow
    };
    db.Drafts.Add(entity);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.DraftSaved, "draft", entity.Id, id, entity.Title, ct: ct);
    return Results.Created($"/api/drafts/{entity.Id}", entity.ToDto());
}).WithName("SaveDraft");

api.MapGet("/cases/{id:guid}/drafts", async (Guid id, LawHiveDbContext db, CaseAccess access, CancellationToken ct) =>
{
    if (await access.CheckAsync(id, CaseRole.Member, "list drafts", ct) is { } denied) return denied;
    return Results.Ok((await db.Drafts.Where(d => d.CaseId == id).OrderByDescending(d => d.CreatedAt).ToListAsync(ct)).Select(d => d.ToDto()));
}).WithName("ListDrafts");

api.MapGet("/drafts/{id:guid}", async (Guid id, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var d = await db.Drafts.FindAsync([id], ct);
    if (d is null) return Results.NotFound();
    if (await access.CheckAsync(d.CaseId, CaseRole.Member, "view draft", ct) is { } denied) return denied;
    await audit.RecordAsync(AuditActions.DraftViewed, "draft", id, d.CaseId, d.Title, ct: ct);
    return Results.Ok(d.ToDto());
}).WithName("GetDraft");

api.MapPut("/drafts/{id:guid}", async (Guid id, UpdateDraftRequest request, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var d = await db.Drafts.FindAsync([id], ct);
    if (d is null) return Results.NotFound();
    if (await access.CheckAsync(d.CaseId, CaseRole.Member, "edit draft", ct) is { } denied) return denied;
    d.Title = request.Title;
    d.Content = request.Content;
    d.UpdatedAt = DateTimeOffset.UtcNow;
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.DraftUpdated, "draft", id, d.CaseId, d.Title, ct: ct);
    return Results.Ok(d.ToDto());
}).WithName("UpdateDraft");

api.MapDelete("/drafts/{id:guid}", async (Guid id, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var d = await db.Drafts.FindAsync([id], ct);
    if (d is null) return Results.NotFound();
    if (await access.CheckAsync(d.CaseId, CaseRole.Member, "delete draft", ct) is { } denied) return denied;
    db.Drafts.Remove(d);
    await db.SaveChangesAsync(ct);
    await audit.RecordAsync(AuditActions.DraftDeleted, "draft", id, d.CaseId, d.Title, ct: ct);
    return Results.NoContent();
}).WithName("DeleteDraft");

api.MapGet("/drafts/{id:guid}/docx", async (Guid id, [FromQuery] bool? clean, LawHiveDbContext db, CaseAccess access, AuditLog audit, CancellationToken ct) =>
{
    var d = await db.Drafts.FindAsync([id], ct);
    if (d is null) return Results.NotFound();
    if (await access.CheckAsync(d.CaseId, CaseRole.Member, "export draft", ct) is { } denied) return denied;
    var bytes = DocxExporter.Build(d.Title, d.Content, clean ?? false);
    var name = string.Concat(d.Title.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch))).Trim();
    await audit.RecordAsync(AuditActions.DraftExported, "draft", id, d.CaseId, $"docx clean={clean ?? false}", ct: ct);
    return Results.File(bytes, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", $"{(name.Length > 80 ? name[..80] : name)}.docx");
}).WithName("ExportDraftDocx");

app.Run();

static Task<bool> HasAnotherOwner(LawHiveDbContext db, Guid caseId, string userId, CancellationToken ct) =>
    db.CaseMembers.AnyAsync(m => m.CaseId == caseId && m.UserId != userId && m.Role == CaseRole.Owner, ct);

public sealed record CaseMemberDto(string UserId, string? DisplayName, string Role, DateTimeOffset AddedAt, string? AddedBy);
public sealed record SetCaseMemberRequest(string Role, string? DisplayName = null);
public sealed record AuditEntryDto(long Id, DateTimeOffset At, string UserId, string? UserName, string? CallingService, string Action,
    string ResourceType, string? ResourceId, string? Detail, string Outcome, string? CorrelationId);

public partial class Program;
