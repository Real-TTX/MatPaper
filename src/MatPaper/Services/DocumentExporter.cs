using System.Globalization;
using System.IO.Compression;
using System.Text;
using MatPaper.Configuration;
using MatPaper.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatPaper.Services;

/// <summary>
/// Hands the documents of a filter out as a whole: a ZIP with their files (and the XML of e-invoices) and a table of them, or the table
/// alone. The table is for people (a tax adviser, a spreadsheet): the language and the number format of the person who asks, the sums per
/// currency at the end. A file that cannot be read does not stop the export; the table says which one is missing.
/// </summary>
public sealed class DocumentExporter
{
    /// <summary>At most this many documents go into one ZIP (the table alone has no limit).</summary>
    public const int MaxDocuments = 2000;

    private readonly AppDbContext _db;
    private readonly DocumentStorageService _storage;
    private readonly AppConfig _config;
    private readonly Fmt _fmt;
    private readonly IStringLocalizer<SharedResource> _l;
    private readonly ILogger<DocumentExporter> _logger;

    public DocumentExporter(AppDbContext db, DocumentStorageService storage, AppConfig config, Fmt fmt, IStringLocalizer<SharedResource> l, ILogger<DocumentExporter> logger)
    {
        _db = db;
        _storage = storage;
        _config = config;
        _fmt = fmt;
        _l = l;
        _logger = logger;
    }

    /// <summary>One document as the export needs it (no OCR text: a large export would load all of it for nothing).</summary>
    public sealed record Row(
        long Id,
        Guid Token,
        string Title,
        DateTime? DocumentDate,
        DateTime CreateDate,
        string? Correspondent,
        string? DocumentType,
        IReadOnlyList<string> Tags,
        string? InvoiceNumber,
        decimal? NetAmount,
        decimal? TaxAmount,
        decimal? GrossAmount,
        string? Currency,
        DateTime? DueDate,
        bool IsEInvoice,
        bool HasEInvoiceXml,
        long? ArchiveSerialNumber,
        string? ArchiveNumberPrefix,
        string? Recipient,
        string OriginalFileName,
        string RelativePath,
        bool IsStaged,
        long? StorageLocationId);

    /// <summary>The rows of <paramref name="sorted"/> (already filtered, narrowed to what the person may see and sorted).</summary>
    public static Task<List<Row>> RowsAsync(IQueryable<Document> sorted, CancellationToken ct)
        => sorted.Select(d => new Row(
                d.Id,
                d.Token,
                d.Title,
                d.DocumentDate,
                d.CreateDate,
                d.Correspondent != null ? d.Correspondent.Name : null,
                d.DocumentType != null ? d.DocumentType.Name : null,
                d.DocumentTags.Where(t => t.Tag != null).Select(t => t.Tag!.Name).OrderBy(n => n).ToList(),
                d.InvoiceNumber,
                d.NetAmount,
                d.TaxAmount,
                d.GrossAmount,
                d.Currency,
                d.DueDate,
                d.IsEInvoice,
                d.HasEInvoiceXml,
                d.ArchiveSerialNumber,
                d.ArchiveNumberPrefix,
                d.Recipient != null ? d.Recipient.Name : null,
                d.OriginalFileName,
                d.RelativePath,
                d.IsStaged,
                d.StorageLocationId))
            .ToListAsync(ct);

    /// <summary>The table alone, as CSV (UTF-8 with a byte order mark, so a spreadsheet reads the umlauts).</summary>
    public async Task<byte[]> WriteCsvAsync(IQueryable<Document> sorted, CancellationToken ct)
    {
        var rows = await RowsAsync(sorted, ct);
        return Csv(rows, fileNames: null);
    }

    /// <summary>
    /// The files and the table as a ZIP, written to a temporary file that goes away when the returned stream is closed (an export of a
    /// thousand PDFs does not fit into memory).
    /// </summary>
    public async Task<Stream> WriteZipAsync(IQueryable<Document> sorted, CancellationToken ct)
    {
        var rows = await RowsAsync(sorted.Take(MaxDocuments), ct);
        var locations = await _db.StorageLocations.AsNoTracking().Include(s => s.Connection).ToDictionaryAsync(s => s.Id, ct);

        var tmp = Path.Combine(AppInfo.DataDir, "tmp", "export-" + Guid.NewGuid().ToString("N") + ".zip");
        Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
        var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var fileNames = new Dictionary<long, string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
            {
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var document = AsDocument(row, locations);
                    var name = UniqueName(EntryName(row), Path.GetExtension(row.OriginalFileName), used);
                    try
                    {
                        await using var source = await _storage.OpenDocumentReadAsync(document, ct);
                        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                        await using (var target = entry.Open())
                        {
                            await source.CopyToAsync(target, ct);
                        }

                        fileNames[row.Id] = name;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "The file of document {DocumentId} could not be read for the export.", row.Id);
                        continue;
                    }

                    if (row.HasEInvoiceXml && await ReadXmlAsync(document, ct) is { } xml)
                    {
                        var xmlName = Path.ChangeExtension(name, ".xml");
                        if (used.Add(xmlName))
                        {
                            var entry = zip.CreateEntry(xmlName, CompressionLevel.Fastest);
                            await using var target = entry.Open();
                            await target.WriteAsync(xml, ct);
                        }
                    }
                }

                var table = zip.CreateEntry(_l["Overview"].Value + ".csv", CompressionLevel.Fastest);
                await using (var target = table.Open())
                {
                    await target.WriteAsync(Csv(rows, fileNames), ct);
                }
            }

            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    /// <summary>The XML of an e-invoice that is kept next to its file, or null.</summary>
    public async Task<byte[]?> ReadXmlAsync(Document document, CancellationToken ct)
    {
        try
        {
            return document.IsStaged
                ? await _storage.ReadStagedCompanionAsync(document.RelativePath, DocumentStorageService.XmlCompanion, ct)
                : document.StorageLocation is null
                    ? null
                    : await _storage.ReadCompanionAsync(document.StorageLocation, document.RelativePath, DocumentStorageService.XmlCompanion, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The XML of document {DocumentId} could not be read.", document.Id);
            return null;
        }
    }

    /// <summary>A document with just what the storage needs to find its file.</summary>
    private static Document AsDocument(Row row, IReadOnlyDictionary<long, StorageLocation> locations) => new()
    {
        Id = row.Id,
        Token = row.Token,
        RelativePath = row.RelativePath,
        IsStaged = row.IsStaged,
        StorageLocationId = row.StorageLocationId,
        StorageLocation = row.StorageLocationId is long id && locations.TryGetValue(id, out var location) ? location : null,
        OriginalFileName = row.OriginalFileName,
        HasEInvoiceXml = row.HasEInvoiceXml,
    };

    /// <summary>2026-03-14 Stadtwerke - Abschlag März: the date first, so the files sort like the table.</summary>
    private string EntryName(Row row)
    {
        var date = _fmt.ToLocal(row.DocumentDate ?? row.CreateDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var parts = new List<string> { date };
        if (!string.IsNullOrWhiteSpace(row.Correspondent))
        {
            parts.Add(row.Correspondent!);
        }

        var name = string.Join(" ", parts) + " - " + (string.IsNullOrWhiteSpace(row.Title) ? Path.GetFileNameWithoutExtension(row.OriginalFileName) : row.Title);
        return Clean(name);
    }

    private static string UniqueName(string stem, string extension, HashSet<string> used)
    {
        var candidate = stem + extension;
        for (var i = 2; !used.Add(candidate); i++)
        {
            candidate = $"{stem} ({i}){extension}";
        }

        return candidate;
    }

    /// <summary>A file name that every system accepts: no path characters, no control characters, at most 150 characters.</summary>
    public static string Clean(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']));
        var cleaned = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return cleaned.Length > 150 ? cleaned[..150].TrimEnd() : cleaned.Length == 0 ? "document" : cleaned;
    }

    /// <summary>The table: one row per document, then the sums per currency. German: <c>;</c> and decimal comma, else <c>,</c> and decimal point.</summary>
    private byte[] Csv(IReadOnlyList<Row> rows, IReadOnlyDictionary<long, string>? fileNames)
    {
        var german = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
        var culture = CultureInfo.GetCultureInfo(german ? "de-DE" : "en-US");
        var separator = german ? ';' : ',';
        var numbers = _config.ResolveBarcodeOptions();

        string Day(DateTime? utc) => utc is null ? string.Empty : _fmt.ToLocal(utc.Value).ToString(german ? "dd.MM.yyyy" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
        string Amount(decimal? value) => value is decimal v ? v.ToString("0.00", culture) : string.Empty;

        var csv = new StringBuilder();
        void Line(IEnumerable<string> cells) => csv.Append(string.Join(separator, cells.Select(c => Cell(c, separator)))).Append("\r\n");

        var headers = new List<string>
        {
            _l["Date"].Value, _l["Correspondent"].Value, _l["Title"].Value, _l["Type"].Value, _l["Invoice no."].Value,
            _l["Net"].Value, _l["VAT"].Value, _l["Gross"].Value, _l["Currency"].Value, _l["Due date"].Value,
            _l["Tags"].Value, _l["E-invoice"].Value, _l["Archive no."].Value, _l["Recipient"].Value,
        };
        if (fileNames is not null)
        {
            headers.Add(_l["File"].Value);
        }

        headers.Add("ID");
        Line(headers);

        foreach (var row in rows)
        {
            var cells = new List<string>
            {
                Day(row.DocumentDate ?? row.CreateDate),
                row.Correspondent ?? string.Empty,
                row.Title,
                row.DocumentType ?? string.Empty,
                row.InvoiceNumber ?? string.Empty,
                Amount(row.NetAmount),
                Amount(row.TaxAmount),
                Amount(row.GrossAmount),
                row.Currency ?? string.Empty,
                Day(row.DueDate),
                string.Join(", ", row.Tags),
                row.IsEInvoice ? _l["Yes"].Value : string.Empty,
                row.ArchiveSerialNumber is long number ? numbers.AsnShort(row.ArchiveNumberPrefix, number) : string.Empty,
                row.Recipient ?? string.Empty,
            };
            if (fileNames is not null)
            {
                cells.Add(fileNames.TryGetValue(row.Id, out var file) ? file : _l["(file missing)"].Value);
            }

            cells.Add(row.Id.ToString(CultureInfo.InvariantCulture));
            Line(cells);
        }

        // the sums per currency, below an empty line: what a person adds up first
        var sums = rows.Where(r => r.GrossAmount != null).GroupBy(r => r.Currency ?? string.Empty).OrderByDescending(g => g.Count()).ToList();
        if (sums.Count > 0)
        {
            csv.Append("\r\n");
            foreach (var group in sums)
            {
                var cells = new List<string>
                {
                    _l["Total"].Value, string.Empty, _l["{0} of {1} documents with an amount", group.Count(), rows.Count].Value, string.Empty, string.Empty,
                    group.All(r => r.NetAmount != null) ? Amount(group.Sum(r => r.NetAmount)) : string.Empty,
                    group.All(r => r.TaxAmount != null) ? Amount(group.Sum(r => r.TaxAmount)) : string.Empty,
                    Amount(group.Sum(r => r.GrossAmount)),
                    group.Key,
                };
                Line(cells);
            }
        }

        var bom = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(csv.ToString());
        return [.. bom, .. body];
    }

    /// <summary>
    /// One cell: quoted when it holds the separator, a quote or a line break; a text that a spreadsheet would run as a formula
    /// (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c> at the start) gets a leading apostrophe. Numbers are written by this class and never start like that,
    /// except negative amounts, which are numbers.
    /// </summary>
    private static string Cell(string value, char separator)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && "=+-@\t\r".Contains(text[0]) && !decimal.TryParse(text, NumberStyles.Number, CultureInfo.GetCultureInfo("de-DE"), out _)
            && !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
        {
            text = "'" + text;
        }

        return text.IndexOfAny([separator, '"', '\r', '\n']) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }
}
