using System.Runtime.InteropServices;

namespace BatchStudio.App.Services;

/// <summary>Exports an invoice workbook to PDF through the installed Microsoft Excel (same output as Excel's own PDF export).</summary>
public static class ExcelPdf
{
    /// <param name="invoiceSheets">For an invoice file: only the invoice sheet is exported (a file holding more sheets
    /// exports the sheet named like a template, otherwise the active sheet).</param>
    /// <param name="prepare">0.54.0: run on the sheet before the export (e.g. fit rows to their text).</param>
    public static string Export(string xlsxPath, string? pdfPath = null, IReadOnlyCollection<string>? invoiceSheets = null, Action<dynamic>? prepare = null)
    {
        var type = Type.GetTypeFromProgID("Excel.Application")
                   ?? throw new InvalidOperationException("Microsoft Excel is needed to export PDF. Open the invoice and use File > Export instead.");
        var pdf = pdfPath ?? Path.ChangeExtension(xlsxPath, ".pdf");
        dynamic? app = null;
        dynamic? wb = null;
        int? pid = null;
        try
        {
            app = Activator.CreateInstance(type)!;
            pid = ExcelProcess.Id(app);
            app.DisplayAlerts = false;
            app.Visible = false;
            try { app.AutomationSecurity = 3; } catch { }   // no macros / controls run
            try { wb = app.Workbooks.Open(xlsxPath, 0, true); }
            catch (COMException)
            {
                // a copy Excel finds odd (e.g. leftover control parts): let Excel repair it in memory (CorruptLoad = xlRepairFile)
                var m = Type.Missing;
                wb = app.Workbooks.Open(xlsxPath, 0, true, m, m, m, m, m, m, m, m, m, m, m, 1);
            }
            try { app.CalculateFull(); } catch { }   // SUBTOTAL / totals reflect hidden rows
            dynamic? target = null;
            if (invoiceSheets != null && (int)wb.Sheets.Count > 1)
            {
                foreach (dynamic sh in wb.Worksheets)
                {
                    if ((int)sh.Visible != -1) continue;
                    if (invoiceSheets.Any(n => string.Equals(n?.Trim(), ((string)sh.Name).Trim(), StringComparison.OrdinalIgnoreCase))) { target = sh; break; }
                }
                target ??= wb.ActiveSheet;
            }
            string sheetName = "";
            try { sheetName = (string)(target ?? wb.ActiveSheet).Name; } catch { }
            using var printer = PdfPrinter.Use((object)app, sheetName);   // Arabic text keeps its colour in the PDF
            if (prepare != null) { try { prepare(target ?? wb.ActiveSheet); } catch { } }
            if (target != null) target.ExportAsFixedFormat(0, pdf);
            else wb.ExportAsFixedFormat(0, pdf); // 0 = xlTypePDF
            wb.Close(false);
            return pdf;
        }
        finally
        {
            try { wb?.Close(false); } catch { }
            try { if (wb != null) Marshal.FinalReleaseComObject(wb); } catch { }
            ExcelProcess.Shutdown(app, pid);
        }
    }

    /// <summary>
    /// 0.54.0: rows whose text sits in merged cells (Excel does not fit those): each row gets the height its text needs,
    /// measured by Excel itself in a spare cell as wide as the merged range, with the same font and direction.
    /// </summary>
    public static void FitMergedRows(dynamic ws, int firstRow, int lastRow, int column = 2)
    {
        const int spare = 60;                                            // far outside the print area
        const int measure = 1000;                                        // an empty row far below the report
        dynamic help = ws.Cells[measure, spare];
        double oldWidth = ws.Columns[spare].ColumnWidth;
        try
        {
            for (int r = firstRow; r <= lastRow; r++)
            {
                dynamic cell = ws.Cells[r, column];
                string text = Convert.ToString(cell.Value) ?? "";
                if (text.Trim().Length == 0 || (bool)ws.Rows[r].Hidden) continue;
                dynamic area = cell.MergeArea;
                double width = 0;
                int cols = area.Columns.Count;
                for (int c = 0; c < cols; c++) width += (double)ws.Columns[(int)area.Column + c].ColumnWidth;
                ws.Columns[spare].ColumnWidth = Math.Min(255, Math.Max(1, width * 0.98));
                help.Font.Name = cell.Font.Name;
                help.Font.Size = cell.Font.Size;
                help.Font.Bold = cell.Font.Bold;
                help.WrapText = true;
                try { help.ReadingOrder = cell.ReadingOrder; } catch { }
                help.Value = text;
                double before = ws.Rows[measure].RowHeight;
                ws.Rows[measure].AutoFit();
                double need = ws.Rows[measure].RowHeight;
                help.Value = "";
                ws.Rows[measure].RowHeight = before;
                ws.Rows[r].RowHeight = Math.Min(409, need + 4);
            }
        }
        finally
        {
            try { help.Value = ""; ws.Columns[spare].ColumnWidth = oldWidth; } catch { }
        }
    }
}
