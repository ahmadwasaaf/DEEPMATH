using System.Text.RegularExpressions;

namespace BatchStudio.Core.Analysis;

/// <summary>
/// 0.49.0: the supplier's registration status - a list the user picks from, and what Claude's research is turned into
/// (开业 / 存续 / active → Active, 注销 → Deregistered, not found → Not found online ...).
/// </summary>
public static class RegistrationStatus
{
    public const string Header = "Registration Status";

    public static readonly IReadOnlyList<string> Values =
        ["Active", "Dormant", "Not found online", "Deregistered", "Revoked", "Dissolved", "Lapsed", "Struck off", "Unknown"];

    /// <summary>0.58.0 (R18b): the statuses written in red in the supplier's PDF.</summary>
    public static bool IsWarning(string? v) => (v ?? "").Trim() is "Dormant" or "Deregistered" or "Revoked" or "Dissolved" or "Lapsed" or "Struck off";

    /// <summary>One of <see cref="Values"/> for a status as a registry or Claude wrote it; null when it fits none.</summary>
    public static string? Normalize(string? raw)
    {
        var v = (raw ?? "").Trim();
        if (v.Length == 0) return null;
        if (Values.FirstOrDefault(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)) is { } same) return same;
        if (Regex.IsMatch(v, @"(?i)^\s*not\s*found") || Regex.IsMatch(v, @"不存在|查无")) return "Not found online";
        if (Regex.IsMatch(v, @"(?i)dormant|休眠")) return "Dormant";                    // 0.58.0 (R18b)
        if (Regex.IsMatch(v, @"(?i)struck\s*off|strike\s*off")) return "Struck off";
        if (Regex.IsMatch(v, @"(?i)revok|吊销|撤销")) return "Revoked";
        if (Regex.IsMatch(v, @"(?i)deregist|de-regist|cancel+ed|注销")) return "Deregistered";
        if (Regex.IsMatch(v, @"(?i)dissolv|liquidat|wound\s*up|解散|清算")) return "Dissolved";
        if (Regex.IsMatch(v, @"(?i)lapsed|expired|停业")) return "Lapsed";
        if (Regex.IsMatch(v, @"(?i)\binactive\b|closed")) return "Lapsed";
        if (Regex.IsMatch(v, @"(?i)\b(?:active|live|existing|in\s*business|registered)\b|开业|存续|在业|在营")) return "Active";
        if (Regex.IsMatch(v, @"(?i)unknown|unclear")) return "Unknown";
        return null;
    }
}
