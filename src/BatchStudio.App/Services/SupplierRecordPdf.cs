using System.Runtime.InteropServices;

namespace BatchStudio.App.Services;

/// <summary>
/// 0.46.0: a supplier's saved record as a PDF ("&lt;supplier&gt; INFO.pdf" on the Desktop since 0.50.0), in the supplier form's order:
/// name, Chinese name, address, every banking paragraph (the active one marked), category, template, theme, activities.
/// Laid out on a new, blank Excel sheet (the user's workbook is not opened) and saved with Excel's own PDF export, so
/// Arabic and Chinese are shaped and the text can be copied. One row per line of text, so a long paragraph never hits
/// Excel's row height limit.
/// </summary>
public static class SupplierRecordPdf
{
    /// <summary>One block: its caption, its lines, a colour swatch (Excel colour number) for the theme.</summary>
    public sealed record Section(string Label, IReadOnlyList<string> Lines, int? Swatch = null, bool Highlight = false);

    public static string FileName(string supplier)
    {
        var name = supplier.Trim() + " INFO";                // 0.50.0: "<supplier> INFO.pdf"
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, ' ');
        return string.Join(" ", name.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + ".pdf";
    }

    /// <summary>Excel colour number (R + G·256 + B·65536) as "#RRGGBB".</summary>
    public static string Hex(int excel) => $"#{excel & 0xFF:X2}{(excel >> 8) & 0xFF:X2}{(excel >> 16) & 0xFF:X2}";

    private static bool IsArabicChar(char c) => c is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\uFB50' and <= '\uFEFF';
    /// <summary>0.47.0: right to left when the line's first letter is Arabic ("Medical Equipment | المعدات" stays left).</summary>
    private static bool IsArabic(string s) => s.FirstOrDefault(char.IsLetter) is var c && c != default && IsArabicChar(c);
    private static bool HasChinese(string s) => s.Any(c => c is >= '\u3400' and <= '\u9FFF');

    /// <summary>0.51.0: a paragraph cut at sentence ends into pieces of about <paramref name="max"/> characters.</summary>
    private static IEnumerable<string> Chunks(string text, int max)
    {
        if (text.Length <= max) { yield return text; yield break; }
        var parts = System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.。!?؟])\s+");
        var sb = new System.Text.StringBuilder();
        foreach (var p in parts)
        {
            if (sb.Length > 0 && sb.Length + p.Length + 1 > max) { yield return sb.ToString(); sb.Clear(); }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(p);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private const string SitePattern =
        @"(?<![@\w.-])(?:https?://)?(?:[A-Za-z0-9-]+\.)+(?:com\.cn|com\.hk|co\.in|net\.cn|org\.cn|com|cn|net|org|hk|in|co|io|biz|info|tw|sg|ae|uk|de|cc|me|top|xyz|shop|vip|ltd|tech|store|online|site|cloud|ru|tr|eg|sa)\b(?:/[^\s،,)\]]*)?";

    /// <summary>0.59.0 (P24): a line of the Activities that warns (dormant, struck off, strike-off notice, deregistered,
    /// overdue in the registry, or a "تنبيه:" / "Warning:").</summary>
    public static bool WarningLine(string text) => System.Text.RegularExpressions.Regex.IsMatch(text ?? "",
        @"(?i)^\s*(?:تنبيه|warning)\s*[:：]|dormant|خامل|غير مزاولة|شطب|مشطوب|ملغا|ملغي|مقفول|موقوف|منحلّ?ة|struck[\s-]*off|strike[\s-]*off|deregistered|revoked|dissolved|متأخر");

    /// <summary>0.62.0 (P32): each phone number of an Arabic line wrapped in left-to-right marks (U+202A ... U+202C), so
    /// its groups of digits are not reversed by the right-to-left line. The saved text is not changed.</summary>
    public static string PhonesLeftToRight(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text ?? "", @"(?<![\w+\u202A])\+?\d[\d \-()]{5,}\d(?![\w\u202C])",
            m => m.Value.Count(char.IsDigit) >= 7 ? "\u202A" + m.Value + "\u202C" : m.Value);

    /// <summary>0.61.0 (P31): a line saying its websites could not be opened / no longer work.</summary>
    public static bool DeadSiteLine(string text) => System.Text.RegularExpressions.Regex.IsMatch(text ?? "",
        @"(?i)تعذّ?ر\s+فتح|لا\s+يفتح|لا\s+تفتح|لا\s+يعمل|لم\s+يعد\s+يعمل|متوقف|(?:could|can)\s*not\s+(?:be\s+)?open|refused\s+the\s+connection|no\s+longer\s+(?:works|online)|\b404\b");

    /// <summary>0.57.0 (P22): "https://" in front of each website written without www. or a scheme.</summary>
    public static string WithScheme(string text)
    {
        var spans = WebsiteSpans(text);
        var sb = new System.Text.StringBuilder(text ?? "");
        foreach (var (start, _) in spans.OrderByDescending(x => x.Start))
        {
            var rest = sb.ToString(start, Math.Min(12, sb.Length - start));
            if (rest.StartsWith("http", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Insert(start, "https://");
        }
        return sb.ToString();
    }

    /// <summary>0.55.0 (P21): where each website sits in a text (start, length), to colour it as a link.</summary>
    public static IReadOnlyList<(int Start, int Length)> WebsiteSpans(string text)
    {
        var spans = new List<(int, int)>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text ?? "", SitePattern,
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var v = m.Value.TrimEnd('.', '/');
            if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+(\.\d+)+$")) continue;
            spans.Add((m.Index, v.Length));
        }
        return spans;
    }

    /// <summary>0.51.0: the websites written in a text (cn-advanced.cn, www.x.com, https://…), e-mail addresses left out.</summary>
    public static IReadOnlyList<string> Websites(string text)
    {
        var found = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text ?? "", SitePattern,
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var v = m.Value.TrimEnd('.', '/');
            if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+(\.\d+)+$")) continue;
            if (!found.Any(f => string.Equals(f.Replace("https://", "").Replace("http://", ""), v.Replace("https://", "").Replace("http://", ""), StringComparison.OrdinalIgnoreCase)))
                found.Add(v);
        }
        return found;
    }

    /// <summary>
    /// 0.52.0: a section (its caption and its text) is not split between two pages: when one of Excel's page breaks falls
    /// inside it, the whole section starts on the next page. A section longer than a page starts on a new page and goes on.
    /// </summary>
    private static void KeepSectionsTogether(dynamic ws, List<(int Caption, int Last)> ranges)
    {
        try
        {
            var moved = new HashSet<int>();
            for (int pass = 0; pass < 20; pass++)
            {
                int? caption = null;
                int count = ws.HPageBreaks.Count;
                for (int i = 1; i <= count && caption == null; i++)
                {
                    int first = ws.HPageBreaks[i].Location.Row;               // first row of the next page
                    foreach (var (cap, last) in ranges)
                        if (first > cap && first <= last && !moved.Contains(cap)) { caption = cap; break; }
                }
                if (caption is not int c) break;
                moved.Add(c);
                ws.HPageBreaks.Add(ws.Rows[c]);                              // the section starts the next page
            }
        }
        catch { }                                                              // no printer pagination: Excel's own breaks
    }

    public static void Export(string title, string subtitle, IReadOnlyList<Section> sections, int? themeRgb, string pdfPath)
    {
        var type = Type.GetTypeFromProgID("Excel.Application") ?? throw new InvalidOperationException(Loc.T("Excel.Missing"));
        dynamic app = Activator.CreateInstance(type)!;
        int? pid = ExcelProcess.Id(app);
        dynamic? wb = null;
        int brand = themeRgb ?? (0x2B + 0x57 * 256 + 0x9A * 65536);     // the supplier's theme, else a dark blue
        const int grey = 0x6E + 0x6E * 256 + 0x6E * 65536;
        try
        {
            app.Visible = false;
            app.DisplayAlerts = false;
            app.ScreenUpdating = false;
            app.EnableEvents = false;
            wb = app.Workbooks.Add();
            dynamic ws = wb.Worksheets[1];
            ws.Cells.Font.Name = "Segoe UI";
            ws.Cells.Font.Size = 10.5;
            ws.Cells.VerticalAlignment = -4160;           // top
            ws.Columns["A"].ColumnWidth = 1.5;
            ws.Columns["B"].ColumnWidth = 100;
            int row = 1;
            bool rtlBlock = false;                          // 0.62.0 (P33): the Activities written mostly in Arabic

            void Put(string text, double size, bool bold, int color, bool wrap = true, double? height = null)
            {
                dynamic c = ws.Cells[row, 2];
                ExcelInvoiceEngine.SetText(c, text);
                c.Font.Size = size;
                c.Font.Bold = bold;
                c.Font.Color = color;
                c.WrapText = wrap;
                if (IsArabic(text))
                {
                    c.ReadingOrder = -5004;                // right to left
                    c.HorizontalAlignment = -4152;         // right
                    // 0.61.0 (P30): a font that has the Arabic letters, so Excel measures the row with the font it prints
                    // (the default font has none: Excel guessed the height with another and left an empty line)
                    c.Font.Name = "Arial";
                }
                else if (rtlBlock)
                {
                    // 0.62.0 (P33): an English line of Arabic Activities is read left to right but stands on the right,
                    // in the same font as the Arabic lines
                    c.ReadingOrder = -5002;                // left to right
                    c.HorizontalAlignment = -4152;         // right
                    c.Font.Name = "Arial";
                }
                else
                {
                    c.HorizontalAlignment = -4131;         // left
                    if (HasChinese(text) && !text.Any(IsArabicChar)) c.Font.Name = "Microsoft YaHei";   // one font for the Chinese
                }
                if (height is double h) ws.Rows[row].RowHeight = h;
                else ws.Rows[row].AutoFit();
                row++;
            }

            Put(title, 18, true, brand, true);                // 0.50.0: the supplier's name in its theme colour, no "DEEPMATH"
            Put(subtitle, 9, false, grey, false, 16);
            dynamic line = ws.Cells[row - 1, 2].Borders[9];   // bottom edge under the header
            line.LineStyle = 1;
            line.Weight = -4138;                            // medium
            line.Color = brand;
            row++;

            var captions = new List<int>();
            var ranges = new List<(int Caption, int Last)>();
            foreach (var s in sections)
            {
                ws.Rows[row].RowHeight = 8;                     // space before the caption
                row++;
                rtlBlock = false;                               // a caption is never part of an Arabic block
                captions.Add(row);
                Put(s.Label, s.Highlight ? 10 : 9, true, brand, false, 15);   // 0.50.0: every caption in the theme colour
                IReadOnlyList<string> lines = s.Lines.Count == 0 ? new[] { "-" } : s.Lines;
                // 0.51.0: a long paragraph in rows of a sentence or two, so a page can break inside it
                if (s.Swatch == null) lines = lines.SelectMany(l => Chunks(l, 450)).ToList();   // 0.60.0 (P28): whole sentences, never cut at a comma
                bool inWarnings = false;                       // 0.59.0: inside the "■ تنبيهات" section
                rtlBlock = s.Swatch == null && s.Label.Contains("Activit", StringComparison.OrdinalIgnoreCase)
                           && lines.Count(IsArabic) * 2 > lines.Count(x => x.Any(char.IsLetter));
                bool firstHeading = true;
                foreach (var l in lines)
                {
                    var text = l.Length == 0 ? " " : l;
                    // 0.59.0 (P25): a "■" heading of the Activities in bold, in the theme colour, with a little space above
                    if (s.Swatch == null && text.TrimStart().StartsWith('■') && s.Label.Contains("Activit", StringComparison.OrdinalIgnoreCase))
                    {
                        inWarnings = BatchStudio.Core.Analysis.ActivitySections.IsWarnings(text);
                        // 0.60.0 (P27): a thin light line between the sections (not above the first)
                        if (!firstHeading)
                        {
                            ws.Rows[row].RowHeight = 10;                // 0.61.0 (P29): room above the line
                            dynamic sep = ws.Cells[row, 2].Borders[9];   // bottom edge of the spacer
                            sep.LineStyle = 1;
                            sep.Weight = 1;                             // hairline
                            sep.Color = 0xBFBFBF;                       // light grey
                            row++;
                        }
                        ws.Rows[row].RowHeight = firstHeading ? 5 : 8;     // 0.61.0 (P29): room under the line
                        firstHeading = false;
                        row++;
                        // 0.60.0 (P26): Arabic | English heading (an Arabic-only saved heading gets its English)
                        Put(BatchStudio.Core.Analysis.ActivitySections.Heading(text), 10.5, true, inWarnings ? 0x0000C0 : brand);
                        continue;
                    }
                    if (s.Swatch is int sw)
                    {
                        Put("■  " + text, 10.5, false, 0, false, 18);
                        try { ws.Cells[row - 1, 2].Characters(1, 1).Font.Color = sw; ws.Cells[row - 1, 2].Characters(1, 1).Font.Size = 16; } catch { }
                    }
                    else
                    {
                        bool acts = s.Label.Contains("Activit", StringComparison.OrdinalIgnoreCase);
                        // 0.57.0 (P22): a website written without www. / http gets "https://" in the PDF, so the viewer
                        // opens it as it opens www.fusa.cc (the saved Activities are not changed)
                        // 0.61.0 (P31): a site Claude says could not be opened stays plain text (not a link that fails)
                        bool deadSites = acts && DeadSiteLine(text);
                        if (acts && !deadSites) text = WithScheme(text);
                        // 0.62.0 (P32): a phone number in an Arabic line keeps its order (+86 20 81179795, not 81179795 20 86+)
                        if (acts && IsArabic(text)) text = PhonesLeftToRight(text);
                        // 0.58.0 (R18b): a dormant / closed registration status in red, bold - the supplier sees it
                        bool warn = s.Label.Contains("Registration Status", StringComparison.OrdinalIgnoreCase)
                                    && BatchStudio.Core.Analysis.RegistrationStatus.IsWarning(text);
                        // 0.59.0 (P24): a warning sentence of the Activities in red (dormant, strike-off, deregistered ...)
                        bool redLine = acts && (inWarnings || WarningLine(text));
                        Put(text, 10.5, warn, warn || redLine ? 0x0000C0 : 0);       // RGB(192, 0, 0), as Excel writes BGR
                        if (acts && !deadSites)
                            foreach (var (start, len) in WebsiteSpans(text))
                                try
                                {
                                    dynamic ch = ws.Cells[row - 1, 2].Characters(start + 1, len);
                                    ch.Font.Color = 0xC16305;                // link blue RGB(5, 99, 193), as Excel writes BGR; no underline
                                }
                                catch { }
                    }
                }
                ranges.Add((captions[^1], row - 1));
                ranges[^1] = (ranges[^1].Caption, row - 1);
            }

            dynamic ps = ws.PageSetup;
            ps.PrintArea = $"$B$1:$B${Math.Max(1, row - 1)}";      // ends at the last written row (no empty last page)
            try { ps.PaperSize = 9; } catch { }             // A4 (a printer without it keeps its own)
            ps.Orientation = 1;
            ps.Zoom = false;
            ps.FitToPagesWide = 1;
            ps.FitToPagesTall = false;
            ps.LeftMargin = 40;
            ps.RightMargin = 40;
            ps.TopMargin = 40;
            ps.BottomMargin = 40;
            ps.CenterFooter = "&8&P / &N";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pdfPath))!);
            using (PdfPrinter.Use((object)app))
            {
                KeepSectionsTogether(ws, ranges);
                ws.ExportAsFixedFormat(0, pdfPath, 0, true, false);
            }
            wb.Close(false);
            wb = null;
        }
        finally
        {
            try { wb?.Close(false); } catch { }
            try { if (wb != null) Marshal.FinalReleaseComObject(wb); } catch { }
            ExcelProcess.Shutdown(app, pid);
        }
    }
}
