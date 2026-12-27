using System.Text.RegularExpressions;

namespace BatchStudio.Core.Analysis;

/// <summary>0.60.0 (P26): the "■" section headings of Company's Activities, in Arabic | English.</summary>
public static class ActivitySections
{
    private static readonly (string Arabic, string English)[] Known =
    [
        ("نبذة عامة", "Overview"),
        ("البيانات القانونية", "Legal Information"),
        ("النشاط التجاري", "Business Activities"),
        ("النشاط والمنتجات", "Business Activities"),
        ("الشركات التابعة", "Subsidiaries"),
        ("المعايير والشهادات", "Standards & Certifications"),
        ("أسواق التصدير", "Export Markets"),
        ("العناوين", "Addresses"),
        ("التواصل", "Contact"),
        ("تنبيهات", "Warnings"),
    ];

    public static bool IsHeading(string line) => (line ?? "").TrimStart().StartsWith('■');

    public static bool IsWarnings(string line) => Regex.IsMatch(line ?? "", "(?i)تنبيه|warning");

    /// <summary>0.61.0 (R21): a warning line in the "■ تنبيهات | Warnings" section (made, last, when there is none).</summary>
    public static string AddWarning(string activity, string line)
    {
        var lines = (activity ?? "").Replace("\r", "").Split('\n').ToList();
        int h = lines.FindIndex(l => IsHeading(l) && IsWarnings(l));
        if (h < 0)
        {
            int bankInfo = lines.FindIndex(l => l.TrimStart().StartsWith("Bank info:", StringComparison.OrdinalIgnoreCase));
            int at = bankInfo >= 0 ? bankInfo : lines.Count;
            while (at > 0 && lines[at - 1].Trim().Length == 0) at--;
            lines.Insert(at, "■ تنبيهات | Warnings");
            lines.Insert(at + 1, line);
        }
        else
        {
            int end = h + 1;
            while (end < lines.Count && !IsHeading(lines[end]) && !lines[end].TrimStart().StartsWith("Bank info:", StringComparison.OrdinalIgnoreCase)) end++;
            while (end > h + 1 && lines[end - 1].Trim().Length == 0) end--;
            lines.Insert(end, line);
        }
        return string.Join("\n", lines).Trim();
    }

    /// <summary>A heading saved in Arabic alone gets its English after " | " (one written with "|" stays as it is).</summary>
    public static string Heading(string line)
    {
        var t = (line ?? "").Trim();
        if (!IsHeading(t) || t.Contains('|')) return t;
        var name = t.TrimStart('■').Trim();
        foreach (var (ar, en) in Known)
            if (name.StartsWith(ar, StringComparison.Ordinal))
            {
                var arabic = ar == "النشاط والمنتجات" ? "النشاط التجاري"
                           : ar == "المعايير والشهادات" ? "المعايير والشهادات المعلنة" : name;
                return $"■ {arabic} | {en}";
            }
        return t;
    }
}
