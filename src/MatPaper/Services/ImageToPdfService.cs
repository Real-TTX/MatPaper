using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace MatPaper.Services;

/// <summary>
/// Builds a single PDF from a set of images (e.g. camera scans), placing one
/// image per page, fit to the page with a small margin. A sheet lies as it was
/// taken, a till receipt gets a page of its own shape instead of being shrunk
/// to the height of A4. The QuestPDF community license is assumed to be
/// configured by the application startup.
/// </summary>
public sealed class ImageToPdfService
{
    // The paper of a till, in millimetres; a page of a PDF cannot be longer than five metres.
    private const float ReceiptWidth = 80;
    private const float MaxReceiptLength = 5000;

    /// <summary>
    /// Renders the supplied images into a PDF, one image per page.
    /// </summary>
    /// <param name="images">The raw image bytes, in the desired page order.</param>
    /// <returns>The generated PDF as a byte array.</returns>
    /// <param name="fullPage">True for images the scanner already cropped to the sheet: they fill the page edge to edge instead of sitting in a margin.</param>
    public byte[] Build(IReadOnlyList<byte[]> images, bool fullPage = false)
    {
        ArgumentNullException.ThrowIfNull(images);

        return Document.Create(container =>
        {
            foreach (var image in images)
            {
                if (image is null || image.Length == 0)
                {
                    continue;
                }

                var (content, width, height) = PictureReader.Upright(image);
                container.Page(page =>
                {
                    page.Size(PageFor(width, height));
                    page.Margin(fullPage ? 0 : 20);
                    page.Content()
                        .AlignCenter()
                        .AlignMiddle()
                        .Image(content)
                        .FitArea();
                });
            }
        }).GeneratePdf();
    }

    private static PageSize PageFor(int width, int height)
        => height > width * 2 ? new PageSize(ReceiptWidth, Math.Min(ReceiptWidth * height / width, MaxReceiptLength), Unit.Millimetre)
            : width > height ? PageSizes.A4.Landscape()
            : PageSizes.A4;
}
