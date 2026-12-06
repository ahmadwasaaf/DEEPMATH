using System.Text;
using BatchStudio.Core.Data;

namespace BatchStudio.App.Services;

/// <summary>
/// 0.38.0: every change of a saved supplier (form Save, details added by Approve all) with its old text, one block per
/// field, in "supplier_changes.log" in the system folder of the database. Nothing is lost when a value is replaced.
/// </summary>
public static class SupplierChangeLog
{
    public static string PathFor(string root) => Path.Combine(DatabaseLayout.SystemDir(root), "supplier_changes.log");

    public static void Write(string root, string id, string name, string field, string? oldText, string? newText, string how)
    {
        try
        {
            Directory.CreateDirectory(DatabaseLayout.SystemDir(root));
            static string Indent(string? t) => string.Join("\n", (t ?? "").Replace("\r", "").Split('\n').Select(l => "    " + l));
            var sb = new StringBuilder()
                .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("  ").Append(id).Append("  ").Append(name)
                .Append("  [").Append(field).Append("]  (").Append(how).Append(")\n")
                .Append("  old:\n").Append(Indent(oldText)).Append('\n')
                .Append("  new:\n").Append(Indent(newText)).Append("\n\n");
            File.AppendAllText(PathFor(root), sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }
}
