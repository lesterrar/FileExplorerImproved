using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExpImproved;

/// Writes one PDF page per picture. Each picture is flattened onto white and embedded as JPEG (DCTDecode),
/// so no PDF library is needed. Pages are sized at 96 dpi pixels, i.e. 0.75 pt per pixel.
internal static class PdfWriter
{
    public static void Save(IReadOnlyList<string> imagePaths, string outPath)
    {
        var pages = new List<(byte[] Jpeg, int W, int H)>();
        foreach (var path in imagePaths) pages.Add(Encode(path));

        var ms = new MemoryStream();
        var offsets = new List<long>();
        void Put(string s) { var b = Encoding.Latin1.GetBytes(s); ms.Write(b, 0, b.Length); }
        void Obj(int num, Action body) { offsets.Add(ms.Position); Put($"{num} 0 obj\n"); body(); Put("\nendobj\n"); }
        static string Pt(int px) => (px * 0.75).ToString("0.###", CultureInfo.InvariantCulture);

        Put("%PDF-1.4\n%âãÏÓ\n");
        int n = pages.Count;
        Obj(1, () => Put("<< /Type /Catalog /Pages 2 0 R >>"));
        var kids = new StringBuilder();
        for (int i = 0; i < n; i++) kids.Append($"{3 + 3 * i} 0 R ");
        Obj(2, () => Put($"<< /Type /Pages /Kids [{kids.ToString().TrimEnd()}] /Count {n} >>"));

        // Per page: 3 + 3i = page, 4 + 3i = content stream, 5 + 3i = image.
        for (int i = 0; i < n; i++)
        {
            var (jpeg, w, h) = pages[i];
            int pageNum = 3 + 3 * i, contentNum = 4 + 3 * i, imageNum = 5 + 3 * i;
            string box = $"0 0 {Pt(w)} {Pt(h)}";
            string content = $"q {Pt(w)} 0 0 {Pt(h)} 0 0 cm /Im0 Do Q";
            Obj(pageNum, () => Put($"<< /Type /Page /Parent 2 0 R /MediaBox [{box}] " +
                                   $"/Resources << /XObject << /Im0 {imageNum} 0 R >> >> /Contents {contentNum} 0 R >>"));
            Obj(contentNum, () => { Put($"<< /Length {content.Length} >>\nstream\n{content}\nendstream"); });
            Obj(imageNum, () =>
            {
                Put($"<< /Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB " +
                    $"/BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
                ms.Write(jpeg, 0, jpeg.Length);
                Put("\nendstream");
            });
        }

        long xref = ms.Position;
        int size = offsets.Count + 1;
        Put($"xref\n0 {size}\n0000000000 65535 f \n");
        foreach (var off in offsets) Put($"{off:D10} 00000 n \n");
        Put($"trailer\n<< /Size {size} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(outPath, ms.ToArray());
    }

    static (byte[] Jpeg, int W, int H) Encode(string path)
    {
        var src = new BitmapImage();
        src.BeginInit();
        src.UriSource = new Uri(path);
        src.CacheOption = BitmapCacheOption.OnLoad;
        src.EndInit();
        int w = src.PixelWidth, h = src.PixelHeight;

        // Flatten onto white so transparent PNGs do not turn black in JPEG.
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            dc.DrawImage(src, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);

        var enc = new JpegBitmapEncoder { QualityLevel = 90 };
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var outMs = new MemoryStream();
        enc.Save(outMs);
        return (outMs.ToArray(), w, h);
    }
}
