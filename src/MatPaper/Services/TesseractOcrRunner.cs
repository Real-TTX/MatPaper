using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MatPaper.Services;

/// <summary>What was read from one picture. <see cref="Error"/> says why nothing was (one of <see cref="TextExtractionError"/>); an empty page is no error.</summary>
public sealed record OcrResult(string Text, int PageCount = 1, PageLayout? FirstPage = null, string? Error = null)
{
    public static OcrResult Failed(string error) => new(string.Empty, 0, null, error);
}

/// <summary>
/// Runs the installed <c>tesseract</c> on a picture: the text and, from the same run, where each word stands. Never throws except when cancelled; what went
/// wrong is in the result.
/// </summary>
public class TesseractOcrRunner(ILogger<TesseractOcrRunner> logger)
{
    /// <summary>A dense page takes a slow NAS most of a minute; a picture that takes longer than this is no page.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(4);

    private static readonly string[] Wanted = ["deu", "eng"];

    /// <summary>The language data that is installed ("deu", "eng", "osd" for the orientation), asked for once.</summary>
    private IReadOnlyCollection<string>? _languages;

    /// <param name="imagePath">The picture: PNG, TIFF … (whatever the installed tesseract reads).</param>
    /// <param name="dpi">The resolution to go by, or null: what the file says itself.</param>
    public virtual async Task<OcrResult> RunAsync(string imagePath, int? dpi, CancellationToken ct)
    {
        if (_languages is null)
        {
            var (list, problem) = await RunToolAsync(["--list-langs"], ct);
            if (problem is not null)
            {
                return OcrResult.Failed(problem);
            }

            _languages = Languages(list);
        }

        var languages = Wanted.Where(_languages.Contains).ToList();
        if (languages.Count == 0)
        {
            _languages = null; // looked for again next time: somebody may have installed it
            logger.LogWarning("tesseract has no data for German or English");
            return OcrResult.Failed(TextExtractionError.NoLanguage);
        }

        var orientation = _languages.Contains("osd");
        var result = await ReadAsync(imagePath, dpi, languages, orientation, ct);

        // telling the orientation is the step that gives up on odd pictures: without it the page is still read when it lies the right way
        return orientation && result.Error == TextExtractionError.Failed ? await ReadAsync(imagePath, dpi, languages, orientation: false, ct) : result;
    }

    private async Task<OcrResult> ReadAsync(string imagePath, int? dpi, IReadOnlyCollection<string> languages, bool orientation, CancellationToken ct)
    {
        // tesseract writes to "<outBase>.txt" and "<outBase>.tsv"
        var outBase = Path.Combine(Path.GetTempPath(), $"matpaper-ocr-{Guid.NewGuid():N}");
        try
        {
            var (_, problem) = await RunToolAsync(Arguments(imagePath, outBase, dpi, languages, orientation), ct);
            if (problem is not null)
            {
                return OcrResult.Failed(problem);
            }

            if (!File.Exists(outBase + ".txt"))
            {
                logger.LogWarning("tesseract wrote no text for {ImagePath}", imagePath);
                return OcrResult.Failed(TextExtractionError.Failed);
            }

            var text = await File.ReadAllTextAsync(outBase + ".txt", Encoding.UTF8, ct);
            var (pages, first) = TesseractTsv.Parse(File.Exists(outBase + ".tsv") ? await File.ReadAllTextAsync(outBase + ".tsv", Encoding.UTF8, ct) : null);
            return new OcrResult(text, Math.Max(pages, 1), first);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The result of tesseract could not be read for {ImagePath}", imagePath);
            return OcrResult.Failed(TextExtractionError.Failed);
        }
        finally
        {
            TryDelete(outBase + ".txt");
            TryDelete(outBase + ".tsv");
        }
    }

    /// <summary>
    /// The command line. Text and table are switched on by their variables, not by the config files "txt" and "tsv", which not every package ships.
    /// Segmentation 1 is the automatic one plus the orientation of the page.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string imagePath, string outBase, int? dpi, IReadOnlyCollection<string> languages, bool orientation)
    {
        List<string> arguments = [imagePath, outBase, "-l", string.Join('+', languages), "--psm", orientation ? "1" : "3"];
        if (dpi is int resolution)
        {
            arguments.AddRange(["--dpi", resolution.ToString()]);
        }

        arguments.AddRange(["-c", "tessedit_create_txt=1", "-c", "tessedit_create_tsv=1"]);
        return arguments;
    }

    /// <summary>The names in the answer to <c>--list-langs</c>: one per line below a headline.</summary>
    public static IReadOnlyCollection<string> Languages(string list)
        => list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.Contains(' '))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Runs tesseract to its end: what it wrote to both outputs, or the <see cref="TextExtractionError"/> that kept it from ending well.</summary>
    private async Task<(string Output, string? Problem)> RunToolAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("tesseract", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning(ex, "tesseract cannot be started: is it installed?");
            return (string.Empty, TextExtractionError.NotInstalled);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            // both outputs are drained while it runs, or it would block on a full pipe
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var said = await output + await errors;
            if (process.ExitCode == 0)
            {
                return (said, null);
            }

            logger.LogWarning("tesseract ended with code {ExitCode} for {ImagePath}: {Output}", process.ExitCode, arguments[0], said.Length > 2000 ? said[..2000] : said);
            return (said, TextExtractionError.Failed);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("tesseract took longer than {Timeout} for {ImagePath}", Timeout, arguments[0]);
            return (string.Empty, TextExtractionError.Timeout);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // it has ended by itself
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a temporary file: the system clears it away
        }
    }
}
