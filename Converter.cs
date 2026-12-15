using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExpImproved;

/// Converts pictures and text files to PDF, PNG, JPG, BMP, Word (.docx) and PowerPoint (.pptx).
/// Word and PowerPoint packages use the same part layout Office writes (checked against Office 2019 output):
/// styles, placeholders, settings and document properties. Written by hand, so no Office is needed.
/// Limits: existing .docx, .pptx and .pdf files are not converted, and text is set in a monospace font.
internal static class Converter
{
    public enum Target { Pdf, Png, Jpg, Bmp, Docx, Pptx, Txt }

    const int WrapColumns = 72;            // characters per line for text
    const int PdfLinesPerPage = 60;        // Courier 10 pt on A4
    const int RenderLinesPerPage = 46;     // rendered PNG/JPG/BMP pages
    const int PageW = 794, PageH = 1123;   // A4 at 96 dpi
    const int PageMarginPx = 56, LinePx = 22;
    const int SlideLines = 18;
    // 16:9 slide (EMU). The title sits in a band at the top; pictures and text fill the body below it.
    const int SlideBoxX = 457200, SlideBoxW = 11277600, BodyY = 1600200, BodyH = 4525963;
    const long MaxTextBytes = 5L * 1024 * 1024;

    const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    const string NsW = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    const string NsWp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    const string NsPic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    const string RelBase = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    const string CoreRel = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    const string CorePropsType = "application/vnd.openxmlformats-package.core-properties+xml";
    const string AppPropsType = "application/vnd.openxmlformats-officedocument.extended-properties+xml";
    const string WordType = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
    const string PptType = "application/vnd.openxmlformats-officedocument.presentationml.";
    const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";

    static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };
    static readonly string[] TextExts =
    {
        ".txt", ".md", ".log", ".csv", ".json", ".xml", ".cs", ".py", ".ps1", ".bat", ".ini", ".cfg",
        ".yml", ".yaml", ".html", ".htm", ".css", ".js", ".ts", ".sql", ".vb", ".cpp", ".h", ".java", ".sh",
    };

    public static bool IsImage(string path) => ImageExts.Contains(Path.GetExtension(path).ToLowerInvariant());
    public static bool IsText(string path) => TextExts.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// The conversions that make sense for one file: pictures can become images, PDF and Office documents;
    /// text can become PDF and Office documents. Folders, programs and other files have none.
    public static Target[] TargetsFor(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (IsImage(path)) return new[] { Target.Pdf, Target.Png, Target.Jpg, Target.Docx, Target.Pptx };
        if (IsText(path)) return new[] { Target.Pdf, Target.Docx, Target.Pptx };
        if (ext == ".pdf") return new[] { Target.Png, Target.Jpg, Target.Pptx, Target.Txt, Target.Docx }; // pictures: one per page
        if (ext == ".docx") return new[] { Target.Pdf, Target.Png, Target.Jpg, Target.Txt };
        if (ext == ".pptx") return new[] { Target.Pdf, Target.Png, Target.Jpg }; // pictures: one per slide
        return Array.Empty<Target>();
    }

    /// Converts the supported files in sources into outDir. Returns the created files and how many items were skipped.
    /// Throws ArgumentException for a mix that the target cannot hold (PDF needs all pictures or all text).
    public static (List<string> Created, int Skipped) Run(IReadOnlyList<string> sources, Target target, string outDir)
    {
        // PDF, Word and PowerPoint files don't go through the picture and text path.
        if (sources.Count > 0 && sources.All(p => Ext(p) == ".pdf"))
        {
            if (target is Target.Png or Target.Jpg) return (sources.SelectMany(p => RenderPdf(p, target, outDir)).ToList(), 0);
            if (target == Target.Pptx) return (sources.Select(p => PdfToPptx(p, outDir)).ToList(), 0);
            if (target == Target.Txt) return (sources.Select(p => PdfToText(p, outDir)).ToList(), 0);
            if (target == Target.Docx) return (sources.Select(p => PdfToWord(p, outDir)).ToList(), 0);
        }
        if (sources.Count > 0 && sources.All(p => Ext(p) is ".docx" or ".pptx"))
        {
            if (target == Target.Pdf) return (sources.Select(p => OfficeToPdf(p, outDir)).ToList(), 0);
            if (target is Target.Png or Target.Jpg) return (sources.SelectMany(p => OfficeToPictures(p, target, outDir)).ToList(), 0);
        }
        if (sources.Count > 0 && target == Target.Txt && sources.All(p => Ext(p) == ".docx"))
            return (sources.Select(p => WordToText(p, outDir)).ToList(), 0);
        var items = sources.Where(p => File.Exists(p) && (IsImage(p) || IsText(p))).ToList();
        if (items.Count == 0)
            throw new NotSupportedException("None of the selected items can be converted. Pictures and text files work.");
        string stem = items.Count == 1 ? Path.GetFileNameWithoutExtension(items[0]) : "Combined";
        var created = new List<string>();
        switch (target)
        {
            case Target.Pdf:
                if (items.All(IsImage))
                {
                    string pdf = Unique(outDir, stem + ".pdf");
                    PdfWriter.Save(items, pdf);
                    created.Add(pdf);
                }
                else if (items.All(IsText))
                {
                    string pdf = Unique(outDir, stem + ".pdf");
                    WriteTextPdf(items.SelectMany(f => ReadLines(f, true)).ToList(), pdf);
                    created.Add(pdf);
                }
                else
                {
                    throw new ArgumentException("A PDF needs only pictures or only text files. Select one kind and try again.");
                }
                break;
            case Target.Png:
            case Target.Jpg:
            case Target.Bmp:
                foreach (string f in items) created.AddRange(ToRaster(f, target, outDir));
                break;
            case Target.Docx:
                {
                    string docx = Unique(outDir, stem + ".docx");
                    WriteDocx(items, docx);
                    created.Add(docx);
                    break;
                }
            case Target.Pptx:
                {
                    string pptx = Unique(outDir, stem + ".pptx");
                    WritePptx(items, pptx);
                    created.Add(pptx);
                    break;
                }
        }
        return (created, sources.Count - items.Count);
    }

    static string Ext(string path) => Path.GetExtension(path).ToLowerInvariant();

    // Each PDF page becomes one picture: name.png for a one-page PDF, otherwise name_page1.png, name_page2.png, ...
    static List<string> RenderPdf(string pdfPath, Target target, string outDir)
    {
        string ext = target == Target.Jpg ? ".jpg" : ".png";
        string stem = Path.GetFileNameWithoutExtension(pdfPath);
        // Waited on a worker thread: the PDF engine's continuations can't run on a thread that is blocked waiting.
        var pages = Task.Run(() => DocPreview.PdfPages(pdfPath, 1600)).GetAwaiter().GetResult();
        var made = new List<string>();
        for (int i = 0; i < pages.Count; i++)
        {
            using var ms = new MemoryStream(pages[i]);
            var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            frame.Freeze();
            string o = Unique(outDir, pages.Count == 1 ? stem + ext : $"{stem}_page{i + 1}{ext}");
            File.WriteAllBytes(o, Encode(frame, target));
            made.Add(o);
        }
        return made;
    }

    // The whole text of a Word file, not the shortened preview.
    static string WordToText(string docxPath, string outDir)
    {
        string txt = Unique(outDir, Path.GetFileNameWithoutExtension(docxPath) + ".txt");
        File.WriteAllText(txt, DocPreview.Text(docxPath, int.MaxValue), System.Text.Encoding.UTF8);
        return txt;
    }

    // Word and PowerPoint lay out their own pages, so PDF export is done by the installed Office through its
    // automation interface. Office is driven on a single-threaded apartment thread, as it expects.
    static string OfficeToPdf(string src, string outDir)
    {
        bool word = Ext(src) == ".docx";
        string progId = word ? "Word.Application" : "PowerPoint.Application";
        var type = Type.GetTypeFromProgID(progId)
            ?? throw new NotSupportedException(word
                ? "Word to PDF needs Microsoft Word installed."
                : "PowerPoint to PDF needs Microsoft PowerPoint installed.");
        string pdf = Unique(outDir, Path.GetFileNameWithoutExtension(src) + ".pdf");
        Exception error = null;
        var thread = new Thread(() =>
        {
            dynamic app = null;
            try
            {
                app = Activator.CreateInstance(type);
                if (word)
                {
                    app.Visible = false;
                    app.DisplayAlerts = 0; // wdAlertsNone
                    dynamic doc = app.Documents.Open(src, ReadOnly: true, AddToRecentFiles: false);
                    doc.SaveAs2(pdf, 17); // wdFormatPDF
                    doc.Close(false);
                }
                else
                {
                    dynamic pres = app.Presentations.Open(src, ReadOnly: -1, Untitled: 0, WithWindow: 0);
                    pres.SaveAs(pdf, 32); // ppSaveAsPDF
                    pres.Close();
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                try { app?.Quit(); } catch { /* Office already closed */ }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new IOException($"Office could not export {Path.GetFileName(src)} to PDF. {error.Message}", error);
        return pdf;
    }

    // Runs work against an Office application on its own single-threaded thread, then quits it.
    static void RunOffice(string progId, string appName, Action<dynamic> work)
    {
        var type = Type.GetTypeFromProgID(progId) ?? throw new NotSupportedException($"This needs {appName} installed.");
        Exception error = null;
        var thread = new Thread(() =>
        {
            dynamic app = null;
            try
            {
                app = Activator.CreateInstance(type);
                work(app);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                try { app?.Quit(); } catch { /* Office already closed */ }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new IOException($"{appName} could not convert the file. {error.Message}", error);
    }

    // PDF to Word: Word opens the PDF as an editable document and saves it as .docx.
    static string PdfToWord(string pdfPath, string outDir)
    {
        string docx = Unique(outDir, Path.GetFileNameWithoutExtension(pdfPath) + ".docx");
        RunOffice("Word.Application", "Microsoft Word", app =>
        {
            app.Visible = false;
            app.DisplayAlerts = 0;
            dynamic doc = app.Documents.Open(pdfPath, ReadOnly: true, AddToRecentFiles: false, ConfirmConversions: false);
            doc.SaveAs2(docx, 16); // wdFormatXMLDocument
            doc.Close(false);
        });
        return docx;
    }

    // Renders every page of a PDF to PNG files in tmp and returns their paths. Runs on a worker thread.
    static List<string> PagePngs(string pdf, string tmp, CancellationToken ct)
    {
        var pages = Task.Run(() => DocPreview.PdfPages(pdf, 1600)).GetAwaiter().GetResult();
        var files = new List<string>();
        foreach (var bytes in pages)
        {
            ct.ThrowIfCancellationRequested();
            string f = Path.Combine(tmp, Guid.NewGuid().ToString("N") + ".png"); // unique, so pages of several PDFs never clash
            File.WriteAllBytes(f, bytes);
            files.Add(f);
        }
        return files;
    }

    /// Merges PDFs in order into one new PDF. Pages are kept as pictures, so text is not selectable in the result.
    public static string MergePdfs(IReadOnlyList<string> pdfs, string outDir, IProgress<int> progress, CancellationToken ct)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "fe-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var pngs = new List<string>();
            foreach (var pdf in pdfs)
            {
                pngs.AddRange(PagePngs(pdf, tmp, ct));
                progress?.Report(pngs.Count);
            }
            string outPdf = Unique(outDir, pdfs.Count == 1 ? Path.GetFileNameWithoutExtension(pdfs[0]) + " - merged.pdf" : "Merged.pdf");
            ct.ThrowIfCancellationRequested();
            PdfWriter.Save(pngs, outPdf);
            return outPdf;
        }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } }
    }

    /// Writes each page of one PDF to its own PDF. Pages are kept as pictures. A cancel removes the files already written.
    public static List<string> SplitPdf(string pdf, string outDir, IProgress<int> progress, CancellationToken ct)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "fe-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var created = new List<string>();
        try
        {
            var pngs = PagePngs(pdf, tmp, ct);
            string stem = Path.GetFileNameWithoutExtension(pdf);
            for (int i = 0; i < pngs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string outPdf = Unique(outDir, $"{stem} - page {i + 1}.pdf");
                PdfWriter.Save(new[] { pngs[i] }, outPdf);
                created.Add(outPdf);
                progress?.Report(i + 1);
            }
            return created;
        }
        catch (OperationCanceledException)
        {
            foreach (var f in created) { try { File.Delete(f); } catch (IOException) { } }
            throw;
        }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } }
    }

    // PDF to text: Word opens the PDF as an editable document and saves it as plain text.
    static string PdfToText(string pdfPath, string outDir)
    {
        string txt = Unique(outDir, Path.GetFileNameWithoutExtension(pdfPath) + ".txt");
        RunOffice("Word.Application", "Microsoft Word", app =>
        {
            app.Visible = false;
            app.DisplayAlerts = 0;
            dynamic doc = app.Documents.Open(pdfPath, ReadOnly: true, AddToRecentFiles: false, ConfirmConversions: false);
            doc.SaveAs2(txt, 2); // wdFormatText
            doc.Close(false);
        });
        return txt;
    }

    // PDF to PowerPoint: each page is rendered as a picture and placed, centred and scaled, on its own slide.
    static string PdfToPptx(string pdfPath, string outDir)
    {
        string pptx = Unique(outDir, Path.GetFileNameWithoutExtension(pdfPath) + ".pptx");
        var pages = Task.Run(() => DocPreview.PdfPages(pdfPath, 1600)).GetAwaiter().GetResult();
        string tmp = Path.Combine(Path.GetTempPath(), "FileExpImproved", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var files = new List<string>();
            var sizes = new List<(int W, int H)>();
            for (int i = 0; i < pages.Count; i++)
            {
                string f = Path.Combine(tmp, $"page{i + 1}.png");
                File.WriteAllBytes(f, pages[i]);
                files.Add(f);
                using var ms = new MemoryStream(pages[i]);
                var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                sizes.Add((frame.PixelWidth, frame.PixelHeight));
            }
            RunOffice("PowerPoint.Application", "Microsoft PowerPoint", app =>
            {
                dynamic pres = app.Presentations.Add(0); // no window
                double slideW = pres.PageSetup.SlideWidth, slideH = pres.PageSetup.SlideHeight;
                for (int i = 0; i < files.Count; i++)
                {
                    dynamic slide = pres.Slides.Add(i + 1, 12); // ppLayoutBlank
                    double scale = Math.Min(slideW / sizes[i].W, slideH / sizes[i].H);
                    double w = sizes[i].W * scale, h = sizes[i].H * scale;
                    slide.Shapes.AddPicture(files[i], 0, -1, (slideW - w) / 2, (slideH - h) / 2, w, h);
                }
                pres.SaveAs(pptx, 24); // ppSaveAsOpenXMLPresentation
                pres.Close();
            });
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
        return pptx;
    }

    // Word or PowerPoint to pictures: export to PDF in a temporary folder, then render each page.
    static List<string> OfficeToPictures(string src, Target target, string outDir)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "FileExpImproved", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string pdf = OfficeToPdf(src, tmp);
            return RenderPdf(pdf, target, outDir);
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
    }

    /// A free file name in dir: "name.ext", then "name (2).ext", and so on. Never overwrites.
    public static string Unique(string dir, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        string path = Path.Combine(dir, name);
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{stem} ({n}){ext}");
        return path;
    }

    // ---- pictures and text as bitmaps ------------------------------------------------

    static List<string> ToRaster(string file, Target target, string outDir)
    {
        string ext = target == Target.Jpg ? ".jpg" : target == Target.Bmp ? ".bmp" : ".png";
        string stem = Path.GetFileNameWithoutExtension(file);
        var made = new List<string>();
        if (IsImage(file))
        {
            string o = Unique(outDir, stem + ext);
            File.WriteAllBytes(o, Encode(LoadPicture(file), target));
            made.Add(o);
            return made;
        }
        var pages = RenderPages(ReadLines(file, true));
        for (int i = 0; i < pages.Count; i++)
        {
            string o = Unique(outDir, pages.Count == 1 ? stem + ext : $"{stem}_page{i + 1}{ext}");
            File.WriteAllBytes(o, Encode(pages[i], target));
            made.Add(o);
        }
        return made;
    }

    static BitmapSource LoadPicture(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }

    static byte[] Encode(BitmapSource source, Target target)
    {
        BitmapEncoder encoder = target switch
        {
            Target.Jpg => new JpegBitmapEncoder { QualityLevel = 90 },
            Target.Bmp => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder(),
        };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    static List<BitmapSource> RenderPages(List<string> lines)
    {
        var typeface = new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        int pageCount = Math.Max(1, (lines.Count + RenderLinesPerPage - 1) / RenderLinesPerPage);
        var pages = new List<BitmapSource>();
        for (int p = 0; p < pageCount; p++)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, PageW, PageH));
                int first = p * RenderLinesPerPage, last = Math.Min(lines.Count, first + RenderLinesPerPage);
                for (int i = first; i < last; i++)
                {
                    string text = lines[i].Length == 0 ? " " : lines[i];
                    var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        typeface, 15, Brushes.Black, 1.0);
                    dc.DrawText(ft, new Point(PageMarginPx, PageMarginPx + (i - first) * LinePx));
                }
            }
            var bitmap = new RenderTargetBitmap(PageW, PageH, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            pages.Add(bitmap);
        }
        return pages;
    }

    // ---- text ----------------------------------------------------------------------

    static List<string> ReadLines(string path, bool wrap)
    {
        if (new FileInfo(path).Length > MaxTextBytes)
            throw new NotSupportedException($"{Path.GetFileName(path)} is larger than 5 MB.");
        var result = new List<string>();
        foreach (string raw in File.ReadAllText(path).Replace("\r", "").Split('\n'))
        {
            string line = Clean(raw.Replace("\t", "    "));
            if (!wrap || line.Length <= WrapColumns) { result.Add(line); continue; }
            for (int i = 0; i < line.Length; i += WrapColumns)
                result.Add(line.Substring(i, Math.Min(WrapColumns, line.Length - i)));
        }
        return result;
    }

    // Drops control characters, which PDF and XML cannot hold.
    static string Clean(string s) => new string(s.Where(c => c >= ' ').ToArray());

    static string Esc(string s) => SecurityElement.Escape(Clean(s)) ?? "";

    // ---- PDF (text) ----------------------------------------------------------------

    static void WriteTextPdf(List<string> lines, string path)
    {
        int pageCount = Math.Max(1, (lines.Count + PdfLinesPerPage - 1) / PdfLinesPerPage);
        var contents = new List<string>();
        for (int p = 0; p < pageCount; p++)
        {
            var sb = new StringBuilder("BT /F1 10 Tf 12 TL 50 790 Td\n");
            int last = Math.Min(lines.Count, (p + 1) * PdfLinesPerPage);
            for (int i = p * PdfLinesPerPage; i < last; i++)
                sb.Append('(').Append(PdfText(lines[i])).Append(") Tj T*\n");
            sb.Append("ET");
            contents.Add(sb.ToString());
        }

        var kids = string.Join(" ", Enumerable.Range(0, pageCount).Select(i => $"{4 + 2 * i} 0 R"));
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [ {kids} ] /Count {pageCount} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>",
        };
        for (int p = 0; p < pageCount; p++)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + 2 * p} 0 R >>");
            objects.Add($"<< /Length {contents[p].Length} >>\nstream\n{contents[p]}\nendstream");
        }

        using var ms = new MemoryStream();
        void Write(string s) { var b = Encoding.Latin1.GetBytes(s); ms.Write(b, 0, b.Length); }
        Write("%PDF-1.4\n%âãÏÓ\n");
        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        long xref = ms.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (long off in offsets) Write($"{off:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, ms.ToArray());
    }

    // Maps text to the WinAnsi characters the base PDF font has. Anything else becomes '?'.
    static string PdfText(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            bool printable = (c >= ' ' && c <= '~') || (c >= ' ' && c <= 'ÿ');
            if (!printable) { sb.Append('?'); continue; }
            if (c == '(' || c == ')' || c == '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ---- Word (.docx) --------------------------------------------------------------

    static void WriteDocx(List<string> items, string path)
    {
        var body = new StringBuilder();
        var media = new List<(string Name, byte[] Data)>();
        var rels = new List<(string Id, string Type, string Target)>
        {
            ("rIdSt", RelBase + "styles", "styles.xml"),
            ("rIdSe", RelBase + "settings", "settings.xml"),
            ("rIdFt", RelBase + "fontTable", "fontTable.xml"),
        };
        foreach (string f in items)
        {
            if (IsImage(f))
            {
                var pic = LoadPicture(f);
                int n = media.Count + 1;
                media.Add(($"image{n}.png", Encode(pic, Target.Png)));
                string rid = $"rIdImg{n}";
                rels.Add((rid, RelBase + "image", $"media/image{n}.png"));
                double scale = Math.Min(1.0, 576.0 / pic.PixelWidth); // at most 6 inches wide (576 px at 96 dpi)
                body.Append(DocxPicture(rid, (long)(pic.PixelWidth * scale * 9525), (long)(pic.PixelHeight * scale * 9525), n));
            }
            else
            {
                body.Append(DocxPara(Path.GetFileName(f), "Heading1"));
                foreach (string line in ReadLines(f, false)) body.Append(DocxPara(line, "Code"));
                body.Append(DocxPara(""));
            }
        }

        string doc = $"{Xml}<w:document xmlns:w=\"{NsW}\" xmlns:r=\"{NsR}\" xmlns:wp=\"{NsWp}\" xmlns:a=\"{NsA}\" xmlns:pic=\"{NsPic}\"><w:body>{body}"
            + "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/><w:cols w:space=\"708\"/><w:docGrid w:linePitch=\"360\"/></w:sectPr></w:body></w:document>";

        var parts = new List<(string Name, byte[] Data)>
        {
            ("[Content_Types].xml", Utf8(ContentTypes(new[]
            {
                ("/word/document.xml", WordType + "document.main+xml"),
                ("/word/styles.xml", WordType + "styles+xml"),
                ("/word/settings.xml", WordType + "settings+xml"),
                ("/word/fontTable.xml", WordType + "fontTable+xml"),
                ("/docProps/core.xml", CorePropsType),
                ("/docProps/app.xml", AppPropsType),
            }))),
            ("_rels/.rels", Utf8(Rels(
                ("rId1", RelBase + "officeDocument", "word/document.xml"),
                ("rId2", CoreRel, "docProps/core.xml"),
                ("rId3", RelBase + "extended-properties", "docProps/app.xml")))),
            ("word/document.xml", Utf8(doc)),
            ("word/styles.xml", Utf8(DocxStyles)),
            ("word/settings.xml", Utf8(DocxSettings)),
            ("word/fontTable.xml", Utf8(DocxFonts)),
            ("word/_rels/document.xml.rels", Utf8(Rels(rels.ToArray()))),
            ("docProps/core.xml", Utf8(CoreProps(Path.GetFileNameWithoutExtension(path)))),
            ("docProps/app.xml", Utf8(AppProps)),
        };
        parts.AddRange(media.Select(m => ($"word/media/{m.Name}", m.Data)));
        WriteZip(path, parts);
    }

    // style: a paragraph style id from DocxStyles ("Heading1", "Code"), or null for Normal.
    static string DocxPara(string text, string style = null) =>
        "<w:p>" + (style == null ? "" : $"<w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>") +
        $"<w:r><w:t xml:space=\"preserve\">{Esc(text)}</w:t></w:r></w:p>";

    static string DocxPicture(string rid, long cx, long cy, int n) =>
        "<w:p><w:r><w:drawing>" +
        $"<wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent cx=\"{cx}\" cy=\"{cy}\"/>" +
        $"<wp:docPr id=\"{n}\" name=\"Picture {n}\"/><wp:cNvGraphicFramePr/>" +
        "<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\">" +
        $"<pic:pic><pic:nvPicPr><pic:cNvPr id=\"{n}\" name=\"image{n}.png\"/><pic:cNvPicPr/></pic:nvPicPr>" +
        $"<pic:blipFill><a:blip r:embed=\"{rid}\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>" +
        $"<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr>" +
        "</pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>";

    static readonly string DocxStyles = Xml +
        $"<w:styles xmlns:w=\"{NsW}\">" +
        "<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:eastAsia=\"Calibri\" w:cs=\"Calibri\"/>" +
        "<w:sz w:val=\"22\"/><w:szCs w:val=\"22\"/><w:lang w:val=\"en-US\"/></w:rPr></w:rPrDefault>" +
        "<w:pPrDefault><w:pPr><w:spacing w:after=\"160\" w:line=\"259\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults>" +
        "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/><w:qFormat/></w:style>" +
        "<w:style w:type=\"paragraph\" w:styleId=\"Heading1\"><w:name w:val=\"heading 1\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/>" +
        "<w:uiPriority w:val=\"9\"/><w:qFormat/><w:pPr><w:keepNext/><w:spacing w:before=\"240\" w:after=\"120\"/><w:outlineLvl w:val=\"0\"/></w:pPr>" +
        "<w:rPr><w:b/><w:color w:val=\"1F6FEB\"/><w:sz w:val=\"28\"/><w:szCs w:val=\"28\"/></w:rPr></w:style>" +
        "<w:style w:type=\"paragraph\" w:customStyle=\"1\" w:styleId=\"Code\"><w:name w:val=\"Code\"/><w:basedOn w:val=\"Normal\"/><w:qFormat/>" +
        "<w:pPr><w:spacing w:after=\"0\" w:line=\"240\" w:lineRule=\"auto\"/></w:pPr>" +
        "<w:rPr><w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\" w:cs=\"Consolas\"/><w:sz w:val=\"20\"/><w:szCs w:val=\"20\"/></w:rPr></w:style>" +
        "</w:styles>";

    static readonly string DocxSettings = Xml +
        $"<w:settings xmlns:w=\"{NsW}\"><w:defaultTabStop w:val=\"720\"/><w:characterSpacingControl w:val=\"doNotCompress\"/>" +
        "<w:compat><w:compatSetting w:name=\"compatibilityMode\" w:uri=\"http://schemas.microsoft.com/office/word\" w:val=\"15\"/></w:compat></w:settings>";

    static readonly string DocxFonts = Xml +
        $"<w:fonts xmlns:w=\"{NsW}\"><w:font w:name=\"Calibri\"/><w:font w:name=\"Consolas\"/></w:fonts>";

    // ---- PowerPoint (.pptx) --------------------------------------------------------
    // Same part layout Office writes: a master and a layout with title and body placeholders, and slides that fill them.

    static void WritePptx(List<string> items, string path)
    {
        var slides = new List<(string Xml, string Image)>();
        var media = new List<(string Name, byte[] Data)>();
        foreach (string f in items)
        {
            string title = Esc(Path.GetFileName(f));
            if (IsImage(f))
            {
                var pic = LoadPicture(f);
                int n = media.Count + 1;
                media.Add(($"image{n}.png", Encode(pic, Target.Png)));
                double fit = Math.Min((double)SlideBoxW / pic.PixelWidth, (double)BodyH / pic.PixelHeight);
                long cx = (long)(pic.PixelWidth * fit), cy = (long)(pic.PixelHeight * fit);
                long x = SlideBoxX + (SlideBoxW - cx) / 2, y = BodyY + (BodyH - cy) / 2;
                slides.Add((SlideXml(TitlePh(title) + PictureShape(3, "rIdP1", x, y, cx, cy)), $"image{n}.png"));
            }
            else
            {
                var lines = ReadLines(f, true);
                for (int s = 0; s == 0 || s < lines.Count; s += SlideLines)
                    slides.Add((SlideXml(TitlePh(title) + BodyPh(lines.Skip(s).Take(SlideLines).ToList())), null));
            }
        }

        var overrides = new List<(string Part, string Type)>
        {
            ("/ppt/presentation.xml", PptType + "presentation.main+xml"),
            ("/ppt/slideMasters/slideMaster1.xml", PptType + "slideMaster+xml"),
            ("/ppt/slideLayouts/slideLayout1.xml", PptType + "slideLayout+xml"),
            ("/ppt/theme/theme1.xml", "application/vnd.openxmlformats-officedocument.theme+xml"),
            ("/ppt/presProps.xml", PptType + "presProps+xml"),
            ("/ppt/viewProps.xml", PptType + "viewProps+xml"),
            ("/ppt/tableStyles.xml", PptType + "tableStyles+xml"),
            ("/docProps/core.xml", CorePropsType),
            ("/docProps/app.xml", AppPropsType),
        };
        for (int i = 0; i < slides.Count; i++)
            overrides.Add(($"/ppt/slides/slide{i + 1}.xml", PptType + "slide+xml"));

        string sldIds = string.Concat(Enumerable.Range(0, slides.Count).Select(i => $"<p:sldId id=\"{256 + i}\" r:id=\"rIdS{i + 1}\"/>"));
        string presentation = $"{Xml}<p:presentation xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\" saveSubsetFonts=\"1\">" +
            "<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>" +
            $"<p:sldIdLst>{sldIds}</p:sldIdLst><p:sldSz cx=\"12192000\" cy=\"6858000\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/>" +
            "<p:defaultTextStyle><a:defPPr><a:defRPr lang=\"en-US\"/></a:defPPr></p:defaultTextStyle></p:presentation>";

        var presRels = new List<(string Id, string Type, string Target)>
        {
            ("rId1", RelBase + "slideMaster", "slideMasters/slideMaster1.xml"),
            ("rId2", RelBase + "presProps", "presProps.xml"),
            ("rId3", RelBase + "viewProps", "viewProps.xml"),
            ("rId4", RelBase + "tableStyles", "tableStyles.xml"),
        };
        for (int i = 0; i < slides.Count; i++)
            presRels.Add(($"rIdS{i + 1}", RelBase + "slide", $"slides/slide{i + 1}.xml"));

        var parts = new List<(string Name, byte[] Data)>
        {
            ("[Content_Types].xml", Utf8(ContentTypes(overrides))),
            ("_rels/.rels", Utf8(Rels(
                ("rId1", RelBase + "officeDocument", "ppt/presentation.xml"),
                ("rId2", CoreRel, "docProps/core.xml"),
                ("rId3", RelBase + "extended-properties", "docProps/app.xml")))),
            ("ppt/presentation.xml", Utf8(presentation)),
            ("ppt/_rels/presentation.xml.rels", Utf8(Rels(presRels.ToArray()))),
            ("ppt/presProps.xml", Utf8(PresProps)),
            ("ppt/viewProps.xml", Utf8(ViewProps)),
            ("ppt/tableStyles.xml", Utf8(TableStyles)),
            ("ppt/slideMasters/slideMaster1.xml", Utf8(MasterXml)),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", Utf8(Rels(
                ("rId1", RelBase + "slideLayout", "../slideLayouts/slideLayout1.xml"),
                ("rId2", RelBase + "theme", "../theme/theme1.xml")))),
            ("ppt/slideLayouts/slideLayout1.xml", Utf8(LayoutXml)),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", Utf8(Rels(
                ("rId1", RelBase + "slideMaster", "../slideMasters/slideMaster1.xml")))),
            ("ppt/theme/theme1.xml", Utf8(ThemeXml)),
            ("docProps/core.xml", Utf8(CoreProps(Path.GetFileNameWithoutExtension(path)))),
            ("docProps/app.xml", Utf8(AppProps)),
        };
        for (int i = 0; i < slides.Count; i++)
        {
            parts.Add(($"ppt/slides/slide{i + 1}.xml", Utf8(slides[i].Xml)));
            var r = new List<(string Id, string Type, string Target)>
            {
                ("rId1", RelBase + "slideLayout", "../slideLayouts/slideLayout1.xml"),
            };
            if (slides[i].Image != null) r.Add(("rIdP1", RelBase + "image", $"../media/{slides[i].Image}"));
            parts.Add(($"ppt/slides/_rels/slide{i + 1}.xml.rels", Utf8(Rels(r.ToArray()))));
        }
        parts.AddRange(media.Select(m => ($"ppt/media/{m.Name}", m.Data)));
        WriteZip(path, parts);
    }

    static string SlideXml(string shapes) =>
        $"{Xml}<p:sld xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\"><p:cSld><p:spTree>" +
        "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>" +
        $"{shapes}</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>";

    // Title placeholder: the text fills it, its position comes from the layout.
    static string TitlePh(string escapedText) =>
        "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Title 1\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr>" +
        "<p:nvPr><p:ph type=\"title\"/></p:nvPr></p:nvSpPr><p:spPr/>" +
        $"<p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang=\"en-US\"/><a:t>{escapedText}</a:t></a:r></a:p></p:txBody></p:sp>";

    // Body placeholder holding the text lines, in Consolas 16 pt.
    static string BodyPh(List<string> lines)
    {
        var paras = new StringBuilder();
        foreach (string line in lines)
        {
            paras.Append(line.Length == 0
                ? "<a:p><a:endParaRPr lang=\"en-US\" sz=\"1600\"/></a:p>"
                : "<a:p><a:r><a:rPr lang=\"en-US\" sz=\"1600\"><a:latin typeface=\"Consolas\"/></a:rPr>" +
                  $"<a:t>{Esc(line)}</a:t></a:r></a:p>");
        }
        return "<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"Content Placeholder 2\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr>" +
            "<p:nvPr><p:ph idx=\"1\"/></p:nvPr></p:nvSpPr><p:spPr/>" +
            $"<p:txBody><a:bodyPr><a:normAutofit/></a:bodyPr><a:lstStyle/>{paras}</p:txBody></p:sp>";
    }

    static string PictureShape(int id, string rid, long x, long y, long cx, long cy) =>
        $"<p:pic><p:nvPicPr><p:cNvPr id=\"{id}\" name=\"Picture {id}\"/><p:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>" +
        $"<p:blipFill><a:blip r:embed=\"{rid}\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>" +
        $"<p:spPr><a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr></p:pic>";

    // One placeholder shape for the master or layout. geometry is "" to inherit the position from the master.
    static string Ph(int id, string name, string ph, string geometry, string prompt) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{name}\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr>{ph}</p:nvPr></p:nvSpPr>" +
        $"<p:spPr>{geometry}</p:spPr><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang=\"en-US\"/><a:t>{prompt}</a:t></a:r></a:p></p:txBody></p:sp>";

    static string Geo(long x, long y, long cx, long cy) =>
        $"<a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>";

    static readonly string MasterXml = Xml +
        $"<p:sldMaster xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\">" +
        "<p:cSld><p:bg><p:bgRef idx=\"1001\"><a:schemeClr val=\"bg1\"/></p:bgRef></p:bg><p:spTree>" +
        "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>" +
        Ph(2, "Title Placeholder 1", "<p:ph type=\"title\"/>", Geo(SlideBoxX, 228600, SlideBoxW, 1143000), "Click to edit Master title style") +
        Ph(3, "Text Placeholder 2", "<p:ph type=\"body\" idx=\"1\"/>", Geo(SlideBoxX, BodyY, SlideBoxW, BodyH), "Click to edit Master text styles") +
        "</p:spTree></p:cSld>" +
        "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
        "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst></p:sldMaster>";

    static readonly string LayoutXml = Xml +
        $"<p:sldLayout xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\" type=\"obj\" preserve=\"1\">" +
        "<p:cSld name=\"Title and Content\"><p:spTree>" +
        "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>" +
        Ph(2, "Title 1", "<p:ph type=\"title\"/>", "", "Click to edit Master title style") +
        Ph(3, "Content Placeholder 2", "<p:ph idx=\"1\"/>", "", "Click to edit Master text styles") +
        "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>";

    static readonly string PresProps = Xml + $"<p:presentationPr xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\"/>";

    static readonly string ViewProps = Xml +
        $"<p:viewPr xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\"><p:normalViewPr><p:restoredLeft sz=\"15620\"/><p:restoredTop sz=\"94660\"/>" +
        "</p:normalViewPr><p:gridSpacing cx=\"76200\" cy=\"76200\"/></p:viewPr>";

    static readonly string TableStyles = Xml +
        $"<a:tblStyleLst xmlns:a=\"{NsA}\" def=\"{{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}}\"/>";

    const string ThemeXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
        "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"File Exp\"><a:themeElements>" +
        "<a:clrScheme name=\"File Exp\">" +
        "<a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:sysClr val=\"window\" lastClr=\"FFFFFF\"/></a:lt1>" +
        "<a:dk2><a:srgbClr val=\"1F2328\"/></a:dk2><a:lt2><a:srgbClr val=\"F3F4F6\"/></a:lt2>" +
        "<a:accent1><a:srgbClr val=\"1F6FEB\"/></a:accent1><a:accent2><a:srgbClr val=\"00897B\"/></a:accent2>" +
        "<a:accent3><a:srgbClr val=\"8E44AD\"/></a:accent3><a:accent4><a:srgbClr val=\"E67E22\"/></a:accent4>" +
        "<a:accent5><a:srgbClr val=\"2E86C1\"/></a:accent5><a:accent6><a:srgbClr val=\"7F8C8D\"/></a:accent6>" +
        "<a:hlink><a:srgbClr val=\"1F6FEB\"/></a:hlink><a:folHlink><a:srgbClr val=\"8E44AD\"/></a:folHlink></a:clrScheme>" +
        "<a:fontScheme name=\"File Exp\"><a:majorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont>" +
        "<a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme>" +
        "<a:fmtScheme name=\"File Exp\">" +
        "<a:fillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:fillStyleLst>" +
        "<a:lnStyleLst><a:ln w=\"6350\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"12700\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"19050\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln></a:lnStyleLst>" +
        "<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>" +
        "<a:bgFillStyleLst><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:bgFillStyleLst>" +
        "</a:fmtScheme></a:themeElements></a:theme>";

    // ---- package helpers (both Word and PowerPoint are zip packages of XML parts) ---

    static string CoreProps(string title)
    {
        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return Xml +
            "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" " +
            "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:dcterms=\"http://purl.org/dc/terms/\" " +
            "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
            $"<dc:title>{Esc(title)}</dc:title><dc:creator>File Exp Improved</dc:creator>" +
            $"<dcterms:created xsi:type=\"dcterms:W3CDTF\">{now}</dcterms:created>" +
            $"<dcterms:modified xsi:type=\"dcterms:W3CDTF\">{now}</dcterms:modified></cp:coreProperties>";
    }

    static readonly string AppProps = Xml +
        "<Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\">" +
        "<Application>File Exp Improved</Application></Properties>";

    static string ContentTypes(IEnumerable<(string Part, string Type)> overrides) =>
        $"{Xml}<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
        "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
        "<Default Extension=\"png\" ContentType=\"image/png\"/>" +
        string.Concat(overrides.Select(o => $"<Override PartName=\"{o.Part}\" ContentType=\"{o.Type}\"/>")) +
        "</Types>";

    static string Rels(params (string Id, string Type, string Target)[] items) =>
        $"{Xml}<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
        string.Concat(items.Select(i => $"<Relationship Id=\"{i.Id}\" Type=\"{i.Type}\" Target=\"{i.Target}\"/>")) +
        "</Relationships>";

    static void WriteZip(string path, IEnumerable<(string Name, byte[] Data)> parts)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in parts)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            stream.Write(data, 0, data.Length);
        }
    }

    static byte[] Utf8(string s) => new UTF8Encoding(false).GetBytes(s);
}
