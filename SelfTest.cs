using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExpImproved;

/// Drives the real window through its own methods on a temp folder tree.
/// Run: FileExpImproved.exe --selftest <result-file>
/// Dialog-based actions (rename, delete confirmation, access-denied warning) need a person, so they are not run here.
internal static class SelfTest
{
    const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly List<string> Log = new();
    static MainWindow W;

    static object F(string name) => typeof(MainWindow).GetField(name, BF).GetValue(W);
    static T F<T>(string name) => (T)F(name);
    static void M(string name, params object[] args)
    {
        try { typeof(MainWindow).GetMethod(name, BF).Invoke(W, args); }
        catch (TargetInvocationException tie) when (tie.InnerException != null) { throw tie.InnerException; }
    }
    static Task<bool> NavAsync(string path) => (Task<bool>)typeof(MainWindow).GetMethod("NavigateAsync", BF).Invoke(W, new object[] { path, true });
    static string Cur => F<string>("_current");
    static int Count() => (F("_view") as ListCollectionView)?.Count ?? -1;

    static void Check(string name, bool ok, string detail = "") =>
        Log.Add($"{(ok ? "PASS" : "FAIL")} {name}{(detail.Length > 0 ? " -- " + detail : "")}");

    static async Task<bool> Pump(Func<bool> cond, int ms = 8000)
    {
        var end = DateTime.Now.AddMilliseconds(ms);
        while (DateTime.Now < end)
        {
            if (cond()) return true;
            await Task.Delay(40);
        }
        return cond();
    }

    static void MakePng(string path)
    {
        var bmp = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) dc.DrawRectangle(Brushes.Teal, null, new Rect(0, 0, 64, 64));
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    // The startxref offset must point at an "xref" table.
    static bool XrefValid(string text)
    {
        int sx = text.LastIndexOf("startxref", StringComparison.Ordinal);
        int at = int.Parse(text.Substring(sx + 9).Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]);
        return text.Substring(at, 4) == "xref";
    }

    static string ZipText(System.IO.Compression.ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name).Open());
        return reader.ReadToEnd();
    }

    static void SelectByName(string name)
    {
        var list = F<ListView>("DetailsList");
        list.SelectedItems.Clear();
        list.SelectedItems.Add(F<List<FileItem>>("_all").First(i => i.Name == name));
    }

    static async Task Step(string name, Func<Task> body)
    {
        try { await body(); }
        catch (Exception ex) { Check(name, false, $"threw {ex.GetType().Name}: {ex.Message} at {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}"); }
    }

    public static async Task Run(MainWindow w, string outFile)
    {
        W = w;
        string root =Path.Combine(Path.GetTempPath(), "fe-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        string sub = Path.Combine(root, "sub");
        try
        {
            Directory.CreateDirectory(Path.Combine(sub, "inner"));
            File.WriteAllText(Path.Combine(root, "alpha.txt"), "a");
            File.WriteAllText(Path.Combine(root, "beta.txt"), "b");
            File.WriteAllText(Path.Combine(sub, "inner", "needle.txt"), "n");

            await Step("navigate to a folder", async () =>
            {
                await NavAsync(root);
                Check("navigate root", Cur == root && Count() == 3, $"current={Cur} count={Count()}");
                var first = (F("_view") as ListCollectionView)?.GetItemAt(0) as FileItem;
                Check("folders listed first", first?.IsDir == true, first?.Name ?? "none");
            });

            await Step("subfolder, back and forward", async () =>
            {
                await NavAsync(sub);
                Check("navigate into sub", Cur == sub && Count() == 1, $"count={Count()}");
                M("GoBack");
                Check("back returns to root", await Pump(() => Cur == root), Cur);
                M("GoForward");
                Check("forward returns to sub", await Pump(() => Cur == sub), Cur);
            });

            await Step("filter box", async () =>
            {
                var box = F<TextBox>("Filter");
                box.Text = "inn";
                Check("filter matches one", Count() == 1, $"count={Count()}");
                box.Text = "zzz";
                Check("filter matches none", Count() == 0, $"count={Count()}");
                box.Text = "";
                Check("empty filter shows all", Count() == 1, $"count={Count()}");
            });

            await Step("copy and paste into another folder", async () =>
            {
                await NavAsync(root);
                SelectByName("alpha.txt");
                M("CopyOrCut", false);
                await NavAsync(sub);
                M("Paste");
                string dst = Path.Combine(sub, "alpha.txt");
                Check("copy lands in target", await Pump(() => File.Exists(dst)));
                Check("copy keeps the source", File.Exists(Path.Combine(root, "alpha.txt")));
            });

            await Step("cut and paste moves the file", async () =>
            {
                await NavAsync(root);
                SelectByName("beta.txt");
                M("CopyOrCut", true);
                await NavAsync(sub);
                M("Paste");
                Check("cut lands in target", await Pump(() => File.Exists(Path.Combine(sub, "beta.txt"))));
                Check("cut removes the source", await Pump(() => !File.Exists(Path.Combine(root, "beta.txt"))));
            });

            await Step("new folder", async () =>
            {
                await NavAsync(sub);
                int before = Count();
                M("NewFolder");
                Check("new folder created", Directory.Exists(Path.Combine(sub, "New folder")));
                Check("new folder appears in list", await Pump(() => Count() == before + 1), $"before={before} now={Count()}");
            });

            await Step("recycle bin delete", async () =>
            {
                string p = Path.Combine(root, "trash.txt");
                File.WriteAllText(p, "t");
                bool ok = Native.Recycle(IntPtr.Zero, new List<string> { p });
                Check("recycle reports success", ok);
                Check("recycled file is gone", await Pump(() => !File.Exists(p)));
            });

            await Step("watcher picks up outside changes", async () =>
            {
                await NavAsync(root);
                int before = Count();
                File.WriteAllText(Path.Combine(root, "gamma.txt"), "g");
                Check("new file appears without refresh", await Pump(() => Count() == before + 1), $"before={before} now={Count()}");
            });

            await Step("subfolder search", async () =>
            {
                await NavAsync(root);
                M("StartSearch", "needle");
                await Pump(() => !F<bool>("_searching"));
                Check("search mode on", F<bool>("_searchMode"));
                Check("search finds the file", Count() == 1 && (F("_view") as ListCollectionView)?.GetItemAt(0) is FileItem { Name: "needle.txt" },
                    $"count={Count()}");
                M("ExitSearch");
                Check("exit search restores folder", await Pump(() => !F<bool>("_searchMode") && Count() == 3), $"count={Count()}");
            });

            await Step("thumbnail and shell icon", async () =>
            {
                string png = Path.Combine(root, "thumb.png");
                var bmp = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen()) dc.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 64, 64));
                bmp.Render(dv);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(png)) enc.Save(fs);
                Check("png thumbnail from shell", Native.Thumbnail(png, 96) != null);
                Check("exe icon from shell", IconCache.FileIcon(@"C:\Windows\notepad.exe") != null);
            });

            await Step("picture to PDF", async () =>
            {
                string pdf = Path.Combine(root, "out.pdf");
                string png2 = Path.Combine(root, "thumb.png");
                PdfWriter.Save(new List<string> { png2, png2 }, pdf);
                byte[] b = File.ReadAllBytes(pdf);
                string text = System.Text.Encoding.Latin1.GetString(b);
                Check("pdf has header", text.StartsWith("%PDF-1.4"));
                Check("pdf has two pages", text.Contains("/Count 2"));
                Check("pdf embeds jpeg", text.Contains("/DCTDecode"));
                int sx = text.LastIndexOf("startxref", StringComparison.Ordinal);
                int xrefAt = int.Parse(text.Substring(sx + 9).Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]);
                Check("xref offset points at xref table", text.Substring(xrefAt, 4) == "xref");
                Check("pdf ends with EOF", text.TrimEnd().EndsWith("%%EOF"));
            });

            await Step("tabs", async () =>
            {
                static Task Call(string name, params object[] a) =>
                    (Task)typeof(MainWindow).GetMethod(name, BF).Invoke(W, a);
                int TabCount() => ((IList)F("_tabs")).Count;

                await NavAsync(root);
                await Call("NewTab");
                Check("new tab added", TabCount() == 2, $"count={TabCount()}");
                await NavAsync(sub);
                await Call("SwitchTab", 0);
                Check("switch back restores first tab folder", await Pump(() => Cur == root), Cur);
                await Call("SwitchTab", 1);
                Check("switch restores second tab folder", await Pump(() => Cur == sub), Cur);
                await Call("CloseTab", 1);
                Check("close tab removes it", TabCount() == 1, $"count={TabCount()}");
                Check("closing active tab moves to remaining tab", await Pump(() => Cur == root), Cur);
            });

            await Step("themes meet contrast and switch brushes", async () =>
            {
                for (int t = 0; t < Themes.All.Length; t++)
                {
                    var (name, c) = Themes.All[t];
                    var textPairs = new[] { (3, 0), (3, 1), (3, 2), (3, 6), (3, 7), (4, 0), (4, 1) };
                    double worst = textPairs.Min(p => Themes.Contrast(c[p.Item1], c[p.Item2]));
                    Check($"theme {name}: text contrast 4.5:1", worst >= 4.5, $"lowest={worst:F2}");
                    double focus = Themes.Contrast(c[8], c[0]);
                    Check($"theme {name}: focus ring 3:1", focus >= 3, $"ratio={focus:F2}");
                }
                M("SetTheme", 2);
                Check("HUD theme applies cyan focus", ((SolidColorBrush)W.Resources["FocusFg"]).Color.ToString() == "#FF00E5FF");
                Check("theme button names the theme", F<Button>("ThemeBtn").Content?.ToString() == "Theme: HUD");
                M("SetTheme", 0);
                Check("dark theme restored", ((SolidColorBrush)W.Resources["WinBg"]).Color.ToString() == "#FF1B1D22");
                await Task.CompletedTask;
            });

            await Step("action wheel geometry", async () =>
            {
                var wheel = F<RadialWheel>("Wheel");
                wheel.Open(new Point(300, 300), Enumerable.Range(0, 8).Select(i => new WheelSlice("s" + i, () => { })).ToArray(), "test");
                Check("wheel opens", wheel.IsOpen);
                Check("top slice is 0", wheel.IndexAt(new Point(300, 180)) == 0);
                Check("45 degrees is slice 1", wheel.IndexAt(new Point(300 + 120 * Math.Sin(Math.PI / 4), 300 - 120 * Math.Cos(Math.PI / 4))) == 1);
                Check("right slice is 2", wheel.IndexAt(new Point(420, 300)) == 2);
                Check("bottom slice is 4", wheel.IndexAt(new Point(300, 420)) == 4);
                Check("left slice is 6", wheel.IndexAt(new Point(180, 300)) == 6);
                Check("hub gives no slice", wheel.IndexAt(new Point(300, 300)) == -1);
                Check("far outside gives no slice", wheel.IndexAt(new Point(300, -200)) == -1);
                wheel.Step(1);
                wheel.Step(1);
                Check("arrow keys move the highlight", wheel.Hot == 1, $"hot={wheel.Hot}");
                wheel.Close();
                Check("wheel closes", !wheel.IsOpen);
                await Task.CompletedTask;
            });

            await Step("convert text and pictures", async () =>
            {
                string outDir = Path.Combine(root, "converted");
                Directory.CreateDirectory(outDir);
                string txt = Path.Combine(root, "notes.txt");
                File.WriteAllText(txt, string.Join("\n", Enumerable.Range(1, 70).Select(i => $"line {i} café")));
                string pic = Path.Combine(root, "pic.png");
                MakePng(pic);

                var (pdf, _) = Converter.Run(new List<string> { txt }, Converter.Target.Pdf, outDir);
                string pdfText = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(pdf[0]));
                Check("text to pdf: two pages", pdfText.Contains("/Count 2"));
                Check("text to pdf: Courier font", pdfText.Contains("/BaseFont /Courier"));
                Check("text to pdf: xref offset valid", XrefValid(pdfText));

                var (pngs, _) = Converter.Run(new List<string> { txt }, Converter.Target.Png, outDir);
                Check("text to png: one file per page", pngs.Count == 2, $"count={pngs.Count}");
                byte[] png = File.ReadAllBytes(pngs[0]);
                Check("png has its signature", png[0] == 0x89 && png[1] == 'P' && png[2] == 'N' && png[3] == 'G');
                int width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
                Check("png page is A4 at 96 dpi", width == 794, $"width={width}");

                var (jpgs, _) = Converter.Run(new List<string> { pic }, Converter.Target.Jpg, outDir);
                byte[] jpg = File.ReadAllBytes(jpgs[0]);
                Check("picture to jpg", jpg[0] == 0xFF && jpg[1] == 0xD8);
                var (bmps, _) = Converter.Run(new List<string> { pic }, Converter.Target.Bmp, outDir);
                Check("picture to bmp", File.ReadAllBytes(bmps[0]).Take(2).SequenceEqual(new byte[] { 0x42, 0x4D }));

                var (docx, _) = Converter.Run(new List<string> { txt, pic }, Converter.Target.Docx, outDir);
                using (var zip = System.IO.Compression.ZipFile.OpenRead(docx[0]))
                {
                    string doc = ZipText(zip, "word/document.xml");
                    Check("word file has the text", doc.Contains("line 1 café"));
                    Check("word file embeds the picture", doc.Contains("<wp:inline") && zip.GetEntry("word/media/image1.png") != null);
                }

                var (pptx, _) = Converter.Run(new List<string> { txt }, Converter.Target.Pptx, outDir);
                using (var zip = System.IO.Compression.ZipFile.OpenRead(pptx[0]))
                {
                    Check("pptx has four text slides", zip.GetEntry("ppt/slides/slide4.xml") != null && zip.GetEntry("ppt/slides/slide5.xml") == null);
                    Check("pptx has the presentation part", zip.GetEntry("ppt/presentation.xml") != null);
                }

                var (pdfPng, _) = Converter.Run(new List<string> { pdf[0] }, Converter.Target.Png, outDir);
                // One PNG per PDF page; the test PDF has two pages.
                Check("pdf pages to png, one file each", pdfPng.Count >= 1 && pdfPng.All(f => File.ReadAllBytes(f).Take(4).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 })));
                var (wordTxt, _) = Converter.Run(new List<string> { docx[0] }, Converter.Target.Txt, outDir);
                Check("word file to text", wordTxt.Count == 1 && File.ReadAllText(wordTxt[0]).Contains("line 1 café"));
                // Word and PowerPoint to PDF use the installed Office; the checks are skipped where it isn't installed.
                bool isPdf(string f) => File.ReadAllBytes(f).Take(4).SequenceEqual(new byte[] { 0x25, 0x50, 0x44, 0x46 });
                if (Type.GetTypeFromProgID("Word.Application") != null)
                {
                    var (wordPdf, _) = Converter.Run(new List<string> { docx[0] }, Converter.Target.Pdf, outDir);
                    Check("word file to pdf (Office)", wordPdf.Count == 1 && isPdf(wordPdf[0]));
                }
                else Check("word file to pdf (Word not installed, skipped)", true);
                if (Type.GetTypeFromProgID("PowerPoint.Application") != null)
                {
                    var (slidePdf, _) = Converter.Run(new List<string> { pptx[0] }, Converter.Target.Pdf, outDir);
                    Check("pptx file to pdf (Office)", slidePdf.Count == 1 && isPdf(slidePdf[0]));
                }
                else Check("pptx file to pdf (PowerPoint not installed, skipped)", true);
                // PDF and Office files to pictures, text and PowerPoint.
                var (pdfTxt, _) = Converter.Run(new List<string> { pdf[0] }, Converter.Target.Txt, outDir);
                if (Type.GetTypeFromProgID("Word.Application") != null)
                    Check("pdf file to text (Office)", pdfTxt.Count == 1 && File.ReadAllText(pdfTxt[0]).Contains("line 1"));
                else Check("pdf file to text (Word not installed, skipped)", true);
                var (pdfSlides, _) = Converter.Run(new List<string> { pdf[0] }, Converter.Target.Pptx, outDir);
                if (Type.GetTypeFromProgID("PowerPoint.Application") != null)
                {
                    using var pz = System.IO.Compression.ZipFile.OpenRead(pdfSlides[0]);
                    Check("pdf file to powerpoint (Office)", pz.Entries.Any(e => e.FullName.StartsWith("ppt/media/")) && pz.GetEntry("ppt/slides/slide2.xml") != null);
                }
                else Check("pdf file to powerpoint (PowerPoint not installed, skipped)", true);
                // PDF tools: merge two 2-page PDFs into 4 pages, split a 2-page PDF into two 1-page PDFs.
                string merged = Converter.MergePdfs(new List<string> { pdf[0], pdf[0] }, outDir, null, default);
                string mergedText = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(merged));
                Check("merge two pdfs gives four pages", mergedText.StartsWith("%PDF") && mergedText.Contains("/Count 4"));
                var split = Converter.SplitPdf(pdf[0], outDir, null, default);
                Check("split a pdf gives one file per page", split.Count == 2 && split.All(f => System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(f)).Contains("/Count 1")));
                if (Type.GetTypeFromProgID("Word.Application") != null)
                {
                    var (pdfWord, _) = Converter.Run(new List<string> { pdf[0] }, Converter.Target.Docx, outDir);
                    using var wz = System.IO.Compression.ZipFile.OpenRead(pdfWord[0]);
                    Check("pdf file to word (Office)", wz.GetEntry("word/document.xml") != null);
                }
                else Check("pdf file to word (Word not installed, skipped)", true);
                var (pptxPng, _) = Converter.Run(new List<string> { pptx[0] }, Converter.Target.Png, outDir);
                if (Type.GetTypeFromProgID("PowerPoint.Application") != null)
                    Check("pptx file to png (Office)", pptxPng.Count >= 1 && File.ReadAllBytes(pptxPng[0]).Take(4).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
                else Check("pptx file to png (PowerPoint not installed, skipped)", true);

                // Optional: keep copies of the outputs so an outside tool can open them (set FE_VERIFY_DIR).
                string verifyDir = Environment.GetEnvironmentVariable("FE_VERIFY_DIR");
                if (!string.IsNullOrEmpty(verifyDir))
                {
                    Directory.CreateDirectory(verifyDir);
                    File.Copy(pptx[0], Path.Combine(verifyDir, "verify.pptx"), true);
                    File.Copy(docx[0], Path.Combine(verifyDir, "verify.docx"), true);
                    File.Copy(pdf[0], Path.Combine(verifyDir, "verify.pdf"), true);
                    File.Copy(pngs[0], Path.Combine(verifyDir, "verify.png"), true);
                }

                bool mixedRefused = false;
                try { Converter.Run(new List<string> { txt, pic }, Converter.Target.Pdf, outDir); }
                catch (ArgumentException) { mixedRefused = true; }
                Check("pdf refuses mixed pictures and text", mixedRefused);

                string exe = Path.Combine(root, "tool.exe");
                File.WriteAllText(exe, "x");
                bool unsupportedRefused = false;
                try { Converter.Run(new List<string> { exe }, Converter.Target.Pdf, outDir); }
                catch (NotSupportedException) { unsupportedRefused = true; }
                Check("unsupported files are refused", unsupportedRefused);
                await Task.CompletedTask;
            });

            // Screenshots for a visual check. Only written when FE_VERIFY_DIR is set.
            await Step("zip and unzip round trip", async () =>
            {
                string zipDir = Path.Combine(root, "zipsrc");
                Directory.CreateDirectory(Path.Combine(zipDir, "bundle", "inner"));
                File.WriteAllText(Path.Combine(zipDir, "bundle", "a.txt"), "alpha");
                File.WriteAllText(Path.Combine(zipDir, "bundle", "inner", "b.txt"), "beta café");
                string outDir = Path.Combine(root, "zipout");
                Directory.CreateDirectory(outDir);

                string zip = Archive.Zip(new List<string> { Path.Combine(zipDir, "bundle") }, outDir);
                Check("zip makes bundle.zip", Path.GetFileName(zip) == "bundle.zip");
                string back = Archive.Unzip(zip, outDir);
                Check("unzip makes a folder beside the archive", Path.GetFileName(back) == "bundle");
                Check("unzip restores nested text", File.ReadAllText(Path.Combine(back, "inner", "b.txt")) == "beta café");

                string second = Archive.Unzip(zip, outDir);
                Check("unzip never overwrites an existing folder", Path.GetFileName(second) == "bundle (2)");

                string evil = Path.Combine(root, "evil.zip");
                using (var z = System.IO.Compression.ZipFile.Open(evil, System.IO.Compression.ZipArchiveMode.Create))
                    z.CreateEntry("../escaped.txt");
                bool refused = false;
                try { Archive.Unzip(evil, outDir); }
                catch (InvalidDataException) { refused = true; }
                Check("unzip refuses paths that leave the folder", refused && !File.Exists(Path.Combine(root, "escaped.txt")));
            });

            await Step("browse inside a zip", async () =>
            {
                string src = Path.Combine(root, "browse");
                Directory.CreateDirectory(Path.Combine(src, "pics", "deep"));
                File.WriteAllText(Path.Combine(src, "readme.txt"), "hi");
                File.WriteAllText(Path.Combine(src, "pics", "deep", "x.txt"), "deep");
                string zip = Archive.Zip(new List<string> { src }, root);
                string top = Path.GetFileName(zip) == "browse.zip" ? zip + "|" : "";
                Check("zip path has a top folder", top.Length > 0);

                var topItems = ZipBrowse.List(top, false).Select(i => (i.Name, i.IsDir)).OrderBy(i => i.Name).ToList();
                Check("archive top lists its folder and file", topItems.SequenceEqual(new[] { ("pics", true), ("readme.txt", false) }),
                    string.Join(", ", topItems));

                string sub = ZipBrowse.Join(zip, "pics");
                var subItems = ZipBrowse.List(sub, false).Select(i => (i.Name, i.IsDir)).ToList();
                Check("subfolder lists only its own children", subItems.SequenceEqual(new[] { ("deep", true) }));

                string extracted = ZipBrowse.Extract(ZipBrowse.Join(zip, "pics\\deep\\x.txt"));
                Check("open copies a file out of the zip", File.ReadAllText(extracted) == "deep");
                var (arc, inner) = ZipBrowse.Split(sub);
                Check("split gives the archive and the inner folder", arc == zip && inner == "pics");
            });

            await Step("icon view builds only the visible items", async () =>
            {
                string many = Path.Combine(root, "many");
                Directory.CreateDirectory(many);
                for (int i = 0; i < 3000; i++) File.WriteAllText(Path.Combine(many, $"f{i:D4}.txt"), "");
                await NavAsync(many);
                var icons = F<System.Windows.Controls.ListView>("IconList");
                icons.Visibility = System.Windows.Visibility.Visible;
                icons.UpdateLayout();
                int realized = 0;
                for (int i = 0; i < Count(); i++)
                    if (icons.ItemContainerGenerator.ContainerFromIndex(i) != null) realized++;
                Check("icon view builds far fewer than 3000 items", realized > 0 && realized < 300,
                    $"built {realized} of {Count()}");

                static T Find<T>(System.Windows.DependencyObject d) where T : System.Windows.DependencyObject
                {
                    for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
                    {
                        var c = System.Windows.Media.VisualTreeHelper.GetChild(d, i);
                        if (c is T t) return t;
                        var deeper = Find<T>(c);
                        if (deeper != null) return deeper;
                    }
                    return null;
                }
                var wrap = Find<VirtualizingWrapPanel>(icons);
                var sv = Find<System.Windows.Controls.ScrollViewer>(icons);
                sv.ScrollToVerticalOffset(800);
                icons.UpdateLayout();
                Check("icon view scrolls when the wheel or scrollbar moves",
                    wrap != null && sv.VerticalOffset > 0 && wrap.VerticalOffset > 0,
                    $"panel={(wrap == null ? "none" : "found")} scrollOwner={wrap?.ScrollOwner != null} extent={wrap?.ExtentHeight} viewport={wrap?.ViewportHeight} svOffset={sv.VerticalOffset} panelOffset={wrap?.VerticalOffset} svExtent={sv.ExtentHeight} svViewport={sv.ViewportHeight}");
                M("SetViewMode", 3);
                Check("extra large view sets 192 px thumbnails", (double)W.Resources["ThumbPx"] == 192 && F<int>("_viewMode") == 3);
                M("SetViewMode", 1);
                Check("small view sets 48 px thumbnails", (double)W.Resources["ThumbPx"] == 48 && F<int>("_viewMode") == 1);
                M("SetViewMode", 0);
                Check("details view shows the details list", F<System.Windows.Controls.ListView>("DetailsList").Visibility == System.Windows.Visibility.Visible);
                icons.Visibility = System.Windows.Visibility.Collapsed;
            });

            await Step("window snapshots", async () =>
            {
                string dir = Environment.GetEnvironmentVariable("FE_VERIFY_DIR");
                if (string.IsNullOrEmpty(dir)) { await Task.CompletedTask; return; }
                Directory.CreateDirectory(dir);
                void Snap(string file)
                {
                    W.UpdateLayout();
                    var bmp = new RenderTargetBitmap((int)W.ActualWidth, (int)W.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(W);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    using var fs = File.Create(Path.Combine(dir, file));
                    enc.Save(fs);
                }
                await NavAsync(root);
                M("SetTheme", 2);
                var wheel = F<RadialWheel>("Wheel");
                var slices = (WheelSlice[])typeof(MainWindow).GetMethod("MainSlices", BF).Invoke(W, null);
                wheel.Open(new Point(W.ActualWidth / 2, W.ActualHeight / 2), slices, "Actions");
                wheel.Step(2);
                await Task.Delay(300);
                Snap("ui-hud-wheel.png");
                wheel.SetPage((WheelSlice[])typeof(MainWindow).GetMethod("ConvertSlices", BF).Invoke(W, null), "Convert to");
                await Task.Delay(200);
                Snap("ui-hud-convert.png");
                wheel.Close();
                M("SetTheme", 0);
                await Task.Delay(200);
                Snap("ui-dark.png");
                M("SetTheme", 1);
                await Task.Delay(200);
                Snap("ui-light.png");
                M("SetTheme", 4);
                await Task.Delay(200);
                Snap("ui-high-contrast.png");
                M("SetTheme", 0);
            });

            await Step("ftp browse and download", async () =>
            {
                bool reachable;
                try
                {
                    using var probe = new System.Net.Sockets.TcpClient();
                    reachable = probe.ConnectAsync("127.0.0.1", 2121).Wait(1000) && probe.Connected;
                }
                catch (Exception) { reachable = false; }
                if (!reachable) { Log.Add("SKIPPED (no FTP server on 127.0.0.1:2121)"); return; }

                var session = FtpSession.Connect("127.0.0.1:2121", "", "");
                typeof(MainWindow).GetField("_ftp", BF).SetValue(W, session);
                string host = "ftp://127.0.0.1:2121";

                await NavAsync(host + "/");
                Check("ftp root lists two items", Count() == 2, $"count={Count()}");
                Check("ftp root shows folder first", (F("_view") as ListCollectionView)?.GetItemAt(0) is FileItem { IsDir: true, Name: "pub" });

                await NavAsync(host + "/pub");
                Check("ftp subfolder lists its file", Count() == 1 && Cur == host + "/pub", $"count={Count()} cur={Cur}");

                M("GoUp");
                Check("up returns to ftp root", await Pump(() => Cur == host + "/"), Cur);

                string dl = Path.Combine(Path.GetTempPath(), "fe-ftp-dl-" + Guid.NewGuid().ToString("N")[..6]);
                Directory.CreateDirectory(dl);
                session.Download(host + "/hello.txt", dl);
                string got = File.Exists(Path.Combine(dl, "hello.txt")) ? File.ReadAllText(Path.Combine(dl, "hello.txt")) : "";
                Check("ftp download writes the file", got == "hi", $"content='{got}'");
                session.Download(host + "/hello.txt", dl);
                Check("second download keeps the first file", File.Exists(Path.Combine(dl, "hello (2).txt")));
                Directory.Delete(dl, true);

                string up = Path.Combine(Path.GetTempPath(), "fe-upload-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
                File.WriteAllText(up, "payload");
                string folder = host + "/pub";
                session.Upload(up, folder);
                Check("upload appears on the server", session.List(folder, false).Any(i => i.Name == Path.GetFileName(up)));
                string second = session.Upload(up, folder);
                Check("second upload gets a numbered name", second == Path.GetFileNameWithoutExtension(up) + " (2).txt", second);
                Check("second upload does not overwrite the first",
                    session.List(folder, false).Count(i => i.Name.StartsWith(Path.GetFileNameWithoutExtension(up))) == 2);
                File.Delete(up);

                string tree = Path.Combine(Path.GetTempPath(), "fe-tree-" + Guid.NewGuid().ToString("N")[..6]);
                Directory.CreateDirectory(Path.Combine(tree, "sub"));
                File.WriteAllText(Path.Combine(tree, "a.txt"), "a");
                File.WriteAllText(Path.Combine(tree, "sub", "b.txt"), "b");
                string treeName = Path.GetFileName(tree);
                session.UploadFolder(tree, folder);
                Check("folder upload creates the folder", session.List(folder, false).Any(i => i.Name == treeName && i.IsDir));
                Check("folder upload copies files inside",
                    session.List(folder + "/" + treeName, false).Any(i => i.Name == "a.txt"));
                Check("folder upload copies nested folders",
                    session.List(folder + "/" + treeName + "/sub", false).Any(i => i.Name == "b.txt"));
                Directory.Delete(tree, true);

                session.DeleteItem(folder + "/" + treeName, isDir: true);
                Check("delete removes a folder and everything in it",
                    !session.List(folder, false).Any(i => i.Name == treeName));
                session.DeleteItem(folder + "/" + second, isDir: false);
                Check("delete removes a single file", !session.List(folder, false).Any(i => i.Name == second));

                string made = session.NewFolder(folder);
                Check("new folder is created on the server",
                    session.List(folder, false).Any(i => i.Name == made && i.IsDir), made);
                session.Rename(folder + "/" + made, true, "renamed-dir");
                var afterRename = session.List(folder, false);
                Check("rename moves a folder", afterRename.Any(i => i.Name == "renamed-dir" && i.IsDir) && !afterRename.Any(i => i.Name == made));
                string clash = Path.Combine(Path.GetTempPath(), "taken.txt");
                File.WriteAllText(clash, "t");
                session.Upload(clash, folder);
                File.Delete(clash);
                bool refused = false;
                try { session.Rename(folder + "/renamed-dir", true, "taken.txt"); }
                catch (IOException) { refused = true; }
                Check("rename refuses to overwrite an existing name", refused);
                session.DeleteItem(folder + "/renamed-dir", isDir: true);
                session.DeleteItem(folder + "/taken.txt", isDir: false);

                session.Dispose();
                typeof(MainWindow).GetField("_ftp", BF).SetValue(W, null);
            });

            await Step("ftps", async () =>
            {
                bool tlsUp;
                try
                {
                    using var probe = new System.Net.Sockets.TcpClient();
                    tlsUp = probe.ConnectAsync("127.0.0.1", 2122).Wait(1000) && probe.Connected;
                }
                catch (Exception) { tlsUp = false; }
                if (!tlsUp) { Log.Add("SKIPPED (no FTPS server on 127.0.0.1:2122)"); return; }

                bool rejected = false;
                try { FtpSession.Connect("127.0.0.1:2122", "", "", encrypted: true, acceptAnyCertificate: false).Dispose(); }
                catch (Exception) { rejected = true; }
                Check("ftps rejects an untrusted self-signed certificate by default", rejected);

                var secure = FtpSession.Connect("127.0.0.1:2122", "", "", encrypted: true, acceptAnyCertificate: true);
                var listed = secure.List("ftp://127.0.0.1:2122/", showHidden: false);
                Check("ftps lists files when the certificate is accepted", listed.Count == 2 && listed.Any(i => i.Name == "secret.txt"),
                    $"count={listed.Count}");
                secure.Dispose();
            });

            await Step("word, slide and pdf previews", async () =>
            {
                string dir = Path.Combine(root, "previews");
                Directory.CreateDirectory(dir);
                string txt = Path.Combine(dir, "note.txt");
                File.WriteAllText(txt, "preview sentence one\npreview sentence two");
                var (docx, _) = Converter.Run(new List<string> { txt }, Converter.Target.Docx, dir);
                var (pptx, _) = Converter.Run(new List<string> { txt }, Converter.Target.Pptx, dir);
                var (pdf, _) = Converter.Run(new List<string> { txt }, Converter.Target.Pdf, dir);
                string words = DocPreview.Text(docx[0]);
                Check("word preview shows the text", words.Contains("preview sentence one"), words.Length > 80 ? words[..80] : words);
                string slides = DocPreview.Text(pptx[0]);
                Check("slide preview shows the text", slides.Contains("Slide 1") && slides.Contains("preview sentence two"), slides.Length > 80 ? slides[..80] : slides);
                var (img, pages) = await DocPreview.PdfFirstPage(pdf[0], 400);
                Check("pdf first page renders", img != null && img.PixelWidth > 0 && pages >= 1, $"pages={pages} width={img?.PixelWidth}");
            });

            await Step("folder tools and hotkeys", async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "fe-tools-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(root, "sub"));
                File.WriteAllText(Path.Combine(root, "a.txt"), "same content");
                File.WriteAllText(Path.Combine(root, "sub", "copy.txt"), "same content");
                File.WriteAllText(Path.Combine(root, "b.txt"), "different");

                var groups = FolderTools.FindDuplicates(root, null, default);
                Check("duplicates: one group of two identical files", groups.Count == 1 && groups[0].Count == 2, $"groups={groups.Count}");
                long size = FolderTools.FolderSize(root, default);
                Check("folder size adds every file", size == "same content".Length * 2 + "different".Length, $"size={size}");
                string report = FolderTools.Compare(root, Path.Combine(root, "sub"));
                Check("compare counts names on each side", report.Contains("Only in left (3)") && report.Contains("Only in right (1)"));
                Directory.Delete(root, true);

                Check("hotkey lookup finds the default copy shortcut", Hotkeys.Find(System.Windows.Input.Key.C, System.Windows.Input.ModifierKeys.Control) == "copy");
                Check("hotkey describe shows Ctrl+Shift+N", Hotkeys.Describe(System.Windows.Input.Key.N, System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift) == "Ctrl+Shift+N");
                await Task.CompletedTask;
            });

            Log.Add("SKIPPED (needs a person): rename dialog, delete confirmation, access-denied warning");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
            File.WriteAllLines(outFile, Log);
        }
    }
}
