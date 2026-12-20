using MatPaper.Configuration;
using MatPaper.Services;
using MatPaper.Services.Barcodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatPaper.Pages.System.ArchiveNumbers;

/// <summary>One number range of the archive numbers: its letters, what it is for and the digits of its numbers; new (no prefix) or changed.</summary>
public class RangeModel(ArchiveNumberService numbers, AppConfig config, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>The letters of the range that is changed; empty: a new one.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Prefix { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>"labels": opened from the tab Labels – saving and Back go there, the new range chosen.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Back { get; set; }

    public bool BackToLabels => string.Equals(Back, "labels", StringComparison.Ordinal);

    /// <summary>Where Back leads.</summary>
    public string BackUrl => BackToLabels ? "/System/ArchiveNumbers#" + LabelsPanel : "/System/ArchiveNumbers";

    private const string LabelsPanel = "an-panel-labels";

    public bool IsEdit => !string.IsNullOrWhiteSpace(Prefix);

    /// <summary>It is the default range already (a switch that can only be turned on is not shown then).</summary>
    public bool IsDefault { get; private set; }

    /// <summary>How many documents have a number in it.</summary>
    public int Documents { get; private set; }

    public class InputModel
    {
        public string? Name { get; set; }
        public string? Prefix { get; set; }
        public int Digits { get; set; } = ArchiveNumberRange.DefaultDigits;
        public bool IsDefault { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await FillAsync(ct) is { } refused)
        {
            return refused;
        }

        if (config.ResolveBarcodeOptions().FindRange(Prefix) is { } range)
        {
            Input = new InputModel { Name = range.Name, Prefix = range.Prefix, Digits = range.Digits };
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return await FillAsync(ct) ?? Page();
        }

        var refusal = await numbers.SaveRangeAsync(IsEdit ? Prefix : null, new ArchiveNumberRangeInput(Input.Prefix, Input.Name, Input.Digits, Input.IsDefault), ct);
        return await AnswerAsync(refusal, "Number range saved.", Input.Prefix?.Trim(), ct);
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
        => await AnswerAsync(IsEdit ? await numbers.DeleteRangeAsync(Prefix!, ct) : null, "Number range deleted.", null, ct);

    /// <param name="chosen">The range the tab Labels chooses afterwards (when opened from there).</param>
    private async Task<IActionResult> AnswerAsync(ArchiveNumberRangeRefusal? refusal, string done, string? chosen, CancellationToken ct)
    {
        if (refusal is null)
        {
            this.Notify(l[done].Value);
            return BackToLabels
                ? RedirectToPage("Index", null, new { range = chosen }, LabelsPanel)
                : RedirectToPage("Index");
        }

        ModelState.AddModelError(refusal.Field.Length == 0 ? string.Empty : "Input." + refusal.Field, refusal.Message);
        return await FillAsync(ct) ?? Page();
    }

    /// <summary>What the page shows of the range; a 404 while the archive numbers are off or when the range is gone.</summary>
    private async Task<IActionResult?> FillAsync(CancellationToken ct)
    {
        if (!config.ArchiveNumbersEnabled)
        {
            return NotFound();
        }

        if (!IsEdit)
        {
            return null;
        }

        var range = (await numbers.ListAsync(ct)).FirstOrDefault(r => string.Equals(r.Range.Prefix, Prefix!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (range is null)
        {
            return NotFound();
        }

        IsDefault = range.IsDefault;
        Documents = range.Documents;
        return null;
    }
}
