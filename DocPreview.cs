using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace FileExpImproved;

/// Preview text for Word and PowerPoint files, read from the XML inside the .docx/.pptx zip,
/// and the first page of a PDF rendered by Windows' own PDF engine. No Office install is needed.
internal static class DocPreview
{
    public const int MaxLines = 400;

    public static bool IsWordOrSlides(string ext) =>
        ext.Equals(".docx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase);

    public static string Text(string path, int limit = MaxLines)
    {
        string ext = Path.GetExtension(path);
        using var zip = ZipFile.OpenRead(path);
        return ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase) ? SlidesText(zip, limit) : WordText(zip, limit);
    }

    static string WordText(ZipArchive zip, int limit)
    {
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidDataException("Not a Word document.");
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var lines = new List<string>();
        foreach (var para in doc.Descendants(w + "p"))
        {
            string line = string.Concat(para.Descendants(w + "t").Select(t => t.Value));
            lines.Add(line);
            if (lines.Count >= limit) { lines.Add("… (preview shortened)"); break; }
        }
        return string.Join(Environment.NewLine, lines);
    }

    static string SlidesText(ZipArchive zip, int limit)
    {
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var slides = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => int.TryParse(new string(e.Name.Where(char.IsDigit).ToArray()), out int n) ? n : 0)
            .ToList();
        if (slides.Count == 0) throw new InvalidDataException("Not a PowerPoint presentation.");
        var sb = new StringBuilder();
        int number = 0;
        foreach (var slide in slides)
        {
            number++;
            sb.AppendLine($"— Slide {number} —");
            using var stream = slide.Open();
            var doc = XDocument.Load(stream);
            foreach (var para in doc.Descendants(a + "p"))
            {
                string line = string.Concat(para.Descendants(a + "t").Select(t => t.Value));
                if (line.Length > 0) sb.AppendLine(line);
            }
            sb.AppendLine();
            if (number >= limit) { sb.AppendLine("… (preview shortened)"); break; }
        }
        return sb.ToString().TrimEnd();
    }

    /// Every page of a PDF as PNG bytes, each rendered at the given width.
    public static async Task<List<byte[]>> PdfPages(string path, uint width)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var pdf = await PdfDocument.LoadFromFileAsync(file);
        var pages = new List<byte[]>();
        for (uint i = 0; i < pdf.PageCount; i++)
        {
            using var page = pdf.GetPage(i);
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = width });
            stream.Seek(0);
            using var copy = new MemoryStream();
            await stream.AsStream().CopyToAsync(copy);
            pages.Add(copy.ToArray());
        }
        return pages;
    }

    /// Renders one page (0-based) of a PDF at the given width. Returns the page count with the image.
    public static async Task<(BitmapImage Image, uint Pages)> PdfPage(string path, uint index, uint width)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var pdf = await PdfDocument.LoadFromFileAsync(file);
        using var page = pdf.GetPage(index);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = width });
        stream.Seek(0);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream.AsStream();
        bmp.EndInit();
        bmp.Freeze();
        return (bmp, pdf.PageCount);
    }

    /// Renders the first page of a PDF at the given width. Returns the page count with the image.
    public static async Task<(BitmapImage Image, uint Pages)> PdfFirstPage(string path, uint width)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var pdf = await PdfDocument.LoadFromFileAsync(file);
        using var page = pdf.GetPage(0);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = width });
        stream.Seek(0);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream.AsStream();
        bmp.EndInit();
        bmp.Freeze();
        return (bmp, pdf.PageCount);
    }
}
