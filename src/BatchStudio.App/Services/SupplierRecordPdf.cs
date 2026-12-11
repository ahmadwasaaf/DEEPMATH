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

            foreach (var s in sections)
            {
                ws.Rows[row].RowHeight = 8;                     // space before the caption
                row++;
                Put(s.Label, s.Highlight ? 10 : 9, true, brand, false, 15);   // 0.50.0: every caption in the theme colour
                IReadOnlyList<string> lines = s.Lines.Count == 0 ? new[] { "-" } : s.Lines;
                foreach (var l in lines)
                {
                    var text = l.Length == 0 ? " " : l;
                    if (s.Swatch is int sw)
                    {
                        Put("■  " + text, 10.5, false, 0, false, 18);
                        try { ws.Cells[row - 1, 2].Characters(1, 1).Font.Color = sw; ws.Cells[row - 1, 2].Characters(1, 1).Font.Size = 16; } catch { }
                    }
                    else Put(text, 10.5, false, 0);
                }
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
                ws.ExportAsFixedFormat(0, pdfPath, 0, true, false);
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
