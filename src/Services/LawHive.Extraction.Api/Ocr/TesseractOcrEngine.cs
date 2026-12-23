using System.Collections.Concurrent;
using LawHive.Contracts;
using Microsoft.Extensions.Options;
using Tesseract;

namespace LawHive.Extraction.Api.Ocr;

/// <summary>
/// In-process Tesseract 5 LSTM OCR with a pool of warm engines (engine start-up is the expensive part)
/// and Leptonica pre-processing tuned for legal scans: greyscale, upscaling of low-res faxes, deskew,
/// and a Sauvola adaptive-binarisation second pass for faded, stained or unevenly lit historic paper.
/// </summary>
public sealed class TesseractOcrEngine : IOcrEngine, IDisposable
{
    private readonly ExtractionOptions _options;
    private readonly ILogger<TesseractOcrEngine> _logger;
    private readonly ConcurrentBag<TesseractEngine> _pool = new();
    private readonly SemaphoreSlim _gate;
    private readonly string? _dataPath;

    public TesseractOcrEngine(IOptions<ExtractionOptions> options, ILogger<TesseractOcrEngine> logger)
    {
        _options = options.Value;
        _logger = logger;
        _gate = new SemaphoreSlim(Math.Max(1, _options.MaxParallelPages));
        (_dataPath, UnavailableReason) = ResolveDataPath(_options);
        if (UnavailableReason is not null)
        {
            _logger.LogWarning("Tesseract OCR unavailable: {Reason}", UnavailableReason);
        }
    }

    public bool IsAvailable => UnavailableReason is null;
    public string? UnavailableReason { get; private set; }
    public string Description => $"Tesseract 5 LSTM ({_options.Languages})";

    internal static (string? Path, string? Error) ResolveDataPath(ExtractionOptions options)
    {
        var candidates = new List<string>();
        if (Path.IsPathRooted(options.TessDataPath)) candidates.Add(options.TessDataPath);
        else
        {
            candidates.Add(Path.Combine(AppContext.BaseDirectory, options.TessDataPath));
            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), options.TessDataPath));
        }
        var env = Environment.GetEnvironmentVariable("TESSDATA_PREFIX");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);

        var languages = options.Languages.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var dir in candidates.Distinct())
        {
            if (languages.All(l => File.Exists(Path.Combine(dir, $"{l}.traineddata")))) return (dir, null);
        }
        return (null, $"Missing {string.Join(", ", languages.Select(l => l + ".traineddata"))} in [{string.Join("; ", candidates.Distinct())}]. Run scripts/setup-models.ps1.");
    }

    public async Task<OcrResult> RecognizeAsync(byte[] image, CancellationToken cancellationToken)
    {
        if (!IsAvailable) throw new InvalidOperationException(UnavailableReason);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => Recognize(image), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private OcrResult Recognize(byte[] image)
    {
        var engine = Rent();
        try
        {
            var notes = new List<string>();
            using var source = Pix.LoadFromMemory(image);
            using var prepared = Preprocess(source, notes);

            var (text, confidence) = Run(engine, prepared);

            if (confidence < _options.BinarizationRetryThreshold && prepared.Depth == 8)
            {
                using var binarized = TryBinarize(prepared);
                if (binarized is not null)
                {
                    var (text2, confidence2) = Run(engine, binarized);
                    if (confidence2 > confidence + 0.01)
                    {
                        notes.Add($"Sauvola binarisation improved confidence {confidence:P0} → {confidence2:P0}");
                        (text, confidence) = (text2, confidence2);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                notes.Add("No text recognised on page");
                confidence = 0;
            }
            return new OcrResult(text, Math.Round(confidence, 3), ExtractionEngine.Tesseract, notes);
        }
        finally
        {
            _pool.Add(engine);
        }
    }

    private static (string Text, double Confidence) Run(TesseractEngine engine, Pix pix)
    {
        using var page = engine.Process(pix, PageSegMode.Auto);
        return (page.GetText() ?? "", page.GetMeanConfidence());
    }

    private Pix Preprocess(Pix source, List<string> notes)
    {
        var current = source.Depth == 32 ? source.ConvertRGBToGray() : source.Clone();
        try
        {
            if (current.XRes <= 0) { current.XRes = _options.RenderDpi; current.YRes = _options.RenderDpi; }

            // Low-resolution faxes / phone photos: Tesseract's sweet spot is ~30px x-height.
            if (current.Width < 1400 && current.Depth >= 8)
            {
                var scaled = current.Scale(2f, 2f);
                current.Dispose();
                current = scaled;
                notes.Add("Upscaled 2x (low resolution source)");
            }

            try
            {
                var deskewed = current.Deskew();
                current.Dispose();
                current = deskewed;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Deskew skipped");
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private Pix? TryBinarize(Pix gray)
    {
        try
        {
            var window = Math.Clamp(Math.Min(gray.Width, gray.Height) / 60, 15, 51);
            return gray.BinarizeSauvola(window, 0.34f, true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Sauvola binarisation failed");
            return null;
        }
    }

    private TesseractEngine Rent()
    {
        if (_pool.TryTake(out var engine)) return engine;
        engine = new TesseractEngine(_dataPath!, _options.Languages, EngineMode.LstmOnly);
        engine.SetVariable("preserve_interword_spaces", 1);
        engine.SetVariable("user_defined_dpi", _options.RenderDpi.ToString(System.Globalization.CultureInfo.InvariantCulture));
        engine.SetVariable("debug_file", OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
        return engine;
    }

    public void Dispose()
    {
        while (_pool.TryTake(out var engine)) engine.Dispose();
        _gate.Dispose();
    }
}
