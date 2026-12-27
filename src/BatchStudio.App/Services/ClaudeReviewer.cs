using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BatchStudio.Core.Analysis;
using ClosedXML.Excel;

namespace BatchStudio.App.Services;

/// <summary>
/// 0.37.0 - runs Claude Code (claude.exe, signed in with the user's Claude subscription) on one document: a private temp
/// folder holds a copy of the document and the engine's reading, Claude may only read files there (--tools Read), and
/// answers with JSON. No window opens. Every disagreement is kept in "REVIEWS" in the engine folder.
/// </summary>
public static class ClaudeReviewer
{
    public const int TimeoutSeconds = 180;
    /// <summary>0.39.0: a new supplier's review with online research takes longer.</summary>
    public const int ResearchTimeoutSeconds = 360;

    /// <summary>claude.exe: the native install (%USERPROFILE%\.local\bin), else on the PATH; null when not installed.</summary>
    public static string? Find()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var native = Path.Combine(home, ".local", "bin", "claude.exe");
        if (File.Exists(native)) return native;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim().Trim('"'), "claude.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    public static async Task<ReviewResult> ReviewAsync(string claude, AnalysisResult r, string documentPath, CancellationToken ct, bool research = false,
        IReadOnlyList<string>? categories = null, string? savedLeads = null)
    {
        var sw = Stopwatch.StartNew();
        var dir = Path.Combine(Path.GetTempPath(), "DEEPMATH_review", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string? doc = PrepareDocument(documentPath, dir) ?? PrepareConverted(documentPath, dir, r);   // 0.61.0 (B16)
            if (doc == null) return new ReviewResult { Error = "file type" };
            await File.WriteAllTextAsync(Path.Combine(dir, "engine.json"), ClaudeReview.EngineJson(r), new UTF8Encoding(false), ct);

            var psi = new ProcessStartInfo(claude)
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // read only; a new supplier may also search the web (its details only - never banking data)
            var tools = research ? "Read,WebSearch,WebFetch" : "Read";
            foreach (var a in new[] { "-p", "--tools", tools, "--allowedTools", tools, "--output-format", "json" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Claude Code did not start.");
            await p.StandardInput.WriteAsync(research ? ClaudeReview.ResearchPrompt(doc, categories, savedLeads) : ClaudeReview.Prompt(doc));
            p.StandardInput.Close();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(research ? ResearchTimeoutSeconds : TimeoutSeconds));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return new ReviewResult { Error = "timeout", Seconds = sw.Elapsed.TotalSeconds };
            }
            var output = await outTask;
            var err = await errTask;
            var res = output.Trim().Length > 0 ? ClaudeReview.Parse(output)
                    : new ReviewResult { Error = err.Trim().Length > 0 ? err.Trim() : "no answer" };
            res.Seconds = sw.Elapsed.TotalSeconds;
            return res;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new ReviewResult { Error = ex.Message, Seconds = sw.Elapsed.TotalSeconds }; }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// 0.48.0: a saved supplier's profile brought up to date (the Suppliers page's ✳): no document - Claude searches the web
    /// from the saved record and answers with per-field proposals (never banking data).
    /// </summary>
    public static async Task<ReviewResult> ProfileAsync(string claude, string supplierName, string savedLeads, IReadOnlyList<string>? categories, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var dir = Path.Combine(Path.GetTempPath(), "DEEPMATH_review", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var psi = new ProcessStartInfo(claude)
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            const string tools = "WebSearch,WebFetch";
            foreach (var a in new[] { "-p", "--tools", tools, "--allowedTools", tools, "--output-format", "json" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Claude Code did not start.");
            await p.StandardInput.WriteAsync(ClaudeReview.ProfilePrompt(supplierName, savedLeads, categories));
            p.StandardInput.Close();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(ResearchTimeoutSeconds));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return new ReviewResult { Error = "timeout", Seconds = sw.Elapsed.TotalSeconds };
            }
            var output = await outTask;
            var err = await errTask;
            var res = output.Trim().Length > 0 ? ClaudeReview.Parse(output)
                    : new ReviewResult { Error = err.Trim().Length > 0 ? err.Trim() : "no answer" };
            res.Seconds = sw.Elapsed.TotalSeconds;
            return res;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new ReviewResult { Error = ex.Message, Seconds = sw.Elapsed.TotalSeconds }; }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>The document in the temp folder, as Claude can read it; null for a type it cannot.</summary>
    private static string? PrepareDocument(string path, string dir)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ClaudeReview.DirectTypes.Contains(ext))
        {
            var name = "document" + ext;
            File.Copy(path, Path.Combine(dir, name));
            return name;
        }
        string? text = ext switch
        {
            ".txt" => File.ReadAllText(path),
            ".docx" => DocxText(path),
            ".xlsx" or ".xlsm" => XlsxText(path),
            _ => null,
        };
        if (text == null || text.Trim().Length == 0) return null;
        File.WriteAllText(Path.Combine(dir, "document.txt"), text, new UTF8Encoding(false));
        return "document.txt";
    }

    /// <summary>0.61.0 (B16): an old Word / RTF / OpenDocument / old Excel file, as a PDF made by the installed Word or
    /// Excel; when that fails, the text the engine read from it. Null only when neither is there.</summary>
    private static string? PrepareConverted(string path, string dir, AnalysisResult r)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var pdf = Path.Combine(dir, "document.pdf");
        try
        {
            if (ext is ".doc" or ".rtf" or ".odt" or ".dot" or ".wps") WordToPdf(path, pdf);
            else if (ext is ".xls" or ".ods" or ".csv") ExcelToPdf(path, pdf);
            if (File.Exists(pdf) && new FileInfo(pdf).Length > 0) return "document.pdf";
        }
        catch { }
        try
        {
            using var j = System.Text.Json.JsonDocument.Parse(r.RawJson ?? "{}");
            if (j.RootElement.TryGetProperty("raw_text", out var t) && t.GetString() is { } raw && raw.Trim().Length > 20
                && !raw.Trim().StartsWith("(stage", StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(dir, "document.txt"), raw, new UTF8Encoding(false));
                return "document.txt";
            }
        }
        catch { }
        return null;
    }

    private static void WordToPdf(string path, string pdf)
    {
        var type = Type.GetTypeFromProgID("Word.Application") ?? throw new InvalidOperationException("Word missing");
        dynamic? app = null, doc = null;
        try
        {
            app = Activator.CreateInstance(type)!;
            app.Visible = false;
            app.DisplayAlerts = 0;                                   // wdAlertsNone
            try { app.AutomationSecurity = 3; } catch { }            // no macros run
            doc = app.Documents.Open(path, false, true, false);      // ConfirmConversions, ReadOnly, AddToRecentFiles
            doc.ExportAsFixedFormat(pdf, 17);                         // wdExportFormatPDF
        }
        finally
        {
            try { doc?.Close(false); } catch { }
            try { if (doc != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(doc); } catch { }
            try { app?.Quit(false); } catch { }
            try { if (app != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(app); } catch { }
        }
    }

    private static void ExcelToPdf(string path, string pdf)
    {
        var type = Type.GetTypeFromProgID("Excel.Application") ?? throw new InvalidOperationException("Excel missing");
        dynamic? app = null, wb = null;
        int? pid = null;
        try
        {
            app = Activator.CreateInstance(type)!;
            pid = ExcelProcess.Id(app);
            app.DisplayAlerts = false;
            app.Visible = false;
            try { app.AutomationSecurity = 3; } catch { }
            wb = app.Workbooks.Open(path, 0, true);
            wb.ExportAsFixedFormat(0, pdf);
        }
        finally
        {
            try { wb?.Close(false); } catch { }
            try { if (wb != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(wb); } catch { }
            ExcelProcess.Shutdown(app, pid);
        }
    }

    private static string DocxText(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml");
        if (entry == null) return "";
        using var s = entry.Open();
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var sb = new StringBuilder();
        foreach (var para in XDocument.Load(s).Descendants(w + "p"))
        {
            foreach (var n in para.Descendants())
            {
                if (n.Name == w + "t") sb.Append(n.Value);
                else if (n.Name == w + "tab") sb.Append('\t');
                else if (n.Name == w + "br") sb.Append('\n');
            }
            sb.Append('\n');
        }
        return Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n");
    }

    private static string XlsxText(string path)
    {
        using var wb = new XLWorkbook(path);
        var sb = new StringBuilder();
        foreach (var ws in wb.Worksheets)
            foreach (var row in ws.RowsUsed())
            {
                var cells = row.CellsUsed().Select(c => c.GetFormattedString().Trim()).Where(t => t.Length > 0).ToList();
                if (cells.Count > 0) sb.AppendLine(string.Join(" | ", cells));
            }
        return sb.ToString();
    }

    /// <summary>A disagreement kept for improving the engine: REVIEWS\yyyy-MM-dd\&lt;document&gt;.json in the engine folder.</summary>
    public static void Keep(string? engineFolder, AnalysisResult r, ReviewResult review)
    {
        if (string.IsNullOrWhiteSpace(engineFolder) || !review.Ok || review.Findings.Count + review.Research.Count == 0) return;
        try
        {
            var dir = Path.Combine(engineFolder, "REVIEWS", DateTime.Now.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(dir);
            var name = r.FileName.Length > 0 ? r.FileName : Path.GetFileName(r.File);
            var o = new System.Text.Json.Nodes.JsonObject
            {
                ["document"] = name,
                ["reviewed"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["engine"] = System.Text.Json.Nodes.JsonNode.Parse(ClaudeReview.EngineJson(r)),
                ["summary"] = review.Summary,
                ["findings"] = new System.Text.Json.Nodes.JsonArray([.. review.Findings.Select(f => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject
                {
                    ["field"] = f.Field, ["engine"] = f.Engine, ["document"] = f.Document,
                    ["kind"] = f.Kind, ["confidence"] = f.Confidence, ["note"] = f.Note,
                })]),
                ["seconds"] = Math.Round(review.Seconds, 1),
                ["research"] = new System.Text.Json.Nodes.JsonArray([.. review.Research.Select(x => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject
                {
                    ["field"] = x.Field, ["value"] = x.Value, ["source"] = x.Source, ["url"] = x.Url, ["note"] = x.Note,
                })]),
            };
            File.WriteAllText(Path.Combine(dir, name + ".json"),
                o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
                new UTF8Encoding(false));
        }
        catch { }
    }
}
