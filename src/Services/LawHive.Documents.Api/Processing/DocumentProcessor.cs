using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using LawHive.Contracts;
using LawHive.Documents.Api.Clients;
using LawHive.Documents.Api.Data;
using LawHive.Documents.Api.Storage;
using LawHive.ServiceDefaults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LawHive.Documents.Api.Processing;

public sealed record ProcessingJob(Guid DocumentId, bool ForceOcr);

/// <summary>In-process work queue. Uploads return immediately; workers drain the queue in the background.</summary>
public sealed class ProcessingQueue
{
    private readonly Channel<ProcessingJob> _channel = Channel.CreateUnbounded<ProcessingJob>(new UnboundedChannelOptions { SingleReader = false });

    public ValueTask EnqueueAsync(ProcessingJob job, CancellationToken ct = default) => _channel.Writer.WriteAsync(job, ct);
    public IAsyncEnumerable<ProcessingJob> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public sealed record StoredExtraction(IReadOnlyList<ExtractedPage> Pages, EmailMetadata? Email, string DetectedFormat);

/// <summary>
/// The document pipeline: Extraction service (text/OCR) → Index service (chunks + embeddings) →
/// Agents service (classification + verified facts). Each stage's outcome is persisted so the UI can show progress,
/// and a failure in a later stage never discards the text already recovered.
/// </summary>
public sealed class DocumentProcessor(
    ProcessingQueue queue,
    IServiceScopeFactory scopes,
    IOptions<DocumentsOptions> options,
    ILogger<DocumentProcessor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RequeueUnfinishedAsync(stoppingToken);
        var workers = Enumerable.Range(0, Math.Max(1, options.Value.MaxConcurrentDocuments))
            .Select(_ => Task.Run(() => WorkAsync(stoppingToken), stoppingToken));
        await Task.WhenAll(workers);
    }

    private async Task WorkAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in queue.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessAsync(job, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Unhandled failure processing document {Document}", job.DocumentId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RequeueUnfinishedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LawHiveDbContext>();
        var pending = await db.Documents
            .Where(d => d.Status != DocumentStatus.Ready && d.Status != DocumentStatus.Failed)
            .Select(d => d.Id)
            .ToListAsync(ct);
        foreach (var id in pending) await queue.EnqueueAsync(new ProcessingJob(id, false), ct);
        if (pending.Count > 0) logger.LogInformation("Re-queued {Count} unfinished document(s)", pending.Count);
    }

    public async Task ProcessAsync(ProcessingJob job, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<LawHiveDbContext>();
        var doc = await db.Documents.FirstOrDefaultAsync(d => d.Id == job.DocumentId, ct);
        if (doc is null) return;

        CorrelationContext.Current = $"doc-{doc.Id:N}";
        using var _ = logger.BeginScope("doc:{DocumentId}", doc.Id);
        var sw = Stopwatch.StartNew();
        var warnings = new List<string>();

        try
        {
            // 1. Extraction / OCR
            await SetStatusAsync(db, doc, DocumentStatus.Extracting, ct);
            var bytes = await services.GetRequiredService<IFileStore>().ReadAsync(doc.StoragePath, ct);
            var extraction = await services.GetRequiredService<IExtractionClient>().ExtractAsync(bytes, doc.FileName, doc.ContentType, job.ForceOcr, ct);
            var pages = extraction.FlattenPages();
            var threshold = options.Value.LowConfidenceThreshold;

            doc.DetectedFormat = extraction.DetectedFormat;
            doc.PageCount = pages.Count;
            doc.OcrConfidence = extraction.OverallConfidence;
            doc.LowConfidencePages = pages.Where(p => p.Engine != ExtractionEngine.Native && p.Confidence < threshold).Select(p => p.PageNumber).ToList();
            doc.ExtractionJson = JsonSerializer.Serialize(new StoredExtraction(pages, extraction.Email, extraction.DetectedFormat), ServiceDefaultsExtensions.JsonOptions);
            warnings.AddRange(SummarizePageWarnings(pages));

            if (pages.All(p => string.IsNullOrWhiteSpace(p.Text)))
            {
                doc.Status = DocumentStatus.Failed;
                doc.Error = "No text could be extracted from this file.";
                doc.Warnings = warnings;
                doc.ProcessedAt = DateTimeOffset.UtcNow;
                doc.ProcessingMs = sw.ElapsedMilliseconds;
                await db.SaveChangesAsync(ct);
                return;
            }

            var pageTexts = pages.Select(p => new PageText(p.PageNumber, p.Text, p.Confidence)).ToList();

            // 2. Indexing (chunk + embed)
            await SetStatusAsync(db, doc, DocumentStatus.Indexing, ct);
            try
            {
                var indexed = await services.GetRequiredService<IIndexClient>().IndexAsync(new IndexDocumentRequest(doc.CaseId, doc.Id, doc.FileName, pageTexts), ct);
                warnings.AddRange(indexed.Warnings);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Indexing failed for {File}", doc.FileName);
                warnings.Add($"Search indexing failed: {ex.Message}");
            }

            // 3. Agents: classification + verified fact extraction
            await SetStatusAsync(db, doc, DocumentStatus.Analyzing, ct);
            try
            {
                var intake = await services.GetRequiredService<IAgentsClient>().IntakeAsync(new IntakeRequest(doc.CaseId, doc.Id, doc.FileName, pageTexts), ct);
                ApplyIntake(db, doc, intake);
                warnings.AddRange(intake.Trace.Where(t => t.Status != "ok").Select(t => $"{t.Agent} agent: {t.Note}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Agent intake failed for {File}", doc.FileName);
                warnings.Add($"AI analysis unavailable: {ex.Message}. Text and search still work; use Reprocess once the model is available.");
            }

            doc.Status = DocumentStatus.Ready;
            doc.Error = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Processing failed for {File}", doc.FileName);
            doc.Status = DocumentStatus.Failed;
            doc.Error = ex.Message;
        }

        doc.Warnings = warnings.Distinct().Take(20).ToList();
        doc.ProcessedAt = DateTimeOffset.UtcNow;
        doc.ProcessingMs = sw.ElapsedMilliseconds;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Document {File} → {Status} in {Elapsed} ms", doc.FileName, doc.Status, sw.ElapsedMilliseconds);
    }

    private static void ApplyIntake(LawHiveDbContext db, DocumentEntity doc, IntakeResponse intake)
    {
        doc.DocumentType = intake.Profile.DocumentType;
        doc.DocumentDate = intake.Profile.DocumentDate;
        doc.Summary = intake.Profile.Summary;
        doc.Parties = intake.Profile.Parties.ToList();
        doc.Language = intake.Profile.Language;

        db.Facts.RemoveRange(db.Facts.Where(f => f.DocumentId == doc.Id));
        db.Facts.AddRange(intake.Facts.Select(f => new FactEntity
        {
            DocumentId = doc.Id,
            CaseId = doc.CaseId,
            Kind = f.Kind,
            Label = f.Label,
            Value = f.Value,
            NormalizedValue = f.NormalizedValue,
            Evidence = f.Evidence,
            PageNumber = f.PageNumber,
            Confidence = f.Confidence,
            Source = f.Source
        }));
    }

    internal static IEnumerable<string> SummarizePageWarnings(IReadOnlyList<ExtractedPage> pages) =>
        pages.SelectMany(p => p.Warnings.Select(w => (p.PageNumber, Warning: w)))
            .GroupBy(x => x.Warning)
            .Select(g =>
            {
                var pageList = g.Select(x => x.PageNumber).Distinct().OrderBy(n => n).ToList();
                var label = pageList.Count == 1 ? $"p.{pageList[0]}" : $"pp.{string.Join(",", pageList.Take(12))}{(pageList.Count > 12 ? "…" : "")}";
                return $"{label}: {g.Key}";
            });

    private static async Task SetStatusAsync(LawHiveDbContext db, DocumentEntity doc, DocumentStatus status, CancellationToken ct)
    {
        doc.Status = status;
        await db.SaveChangesAsync(ct);
    }
}
