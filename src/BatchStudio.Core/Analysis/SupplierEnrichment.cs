using System.Text;
using System.Text.RegularExpressions;

namespace BatchStudio.Core.Analysis;

/// <summary>A piece of text; <see cref="Marked"/> = new or changed (shown green until Save).</summary>
public sealed record TextSegment(string Text, bool Marked);

/// <summary>A labelled line of a bank paragraph ("SWIFT CODE: ABCDCNBJ").</summary>
public sealed record BankLine(string Raw, string Label, string Value, string Key);

/// <summary>A saved account against the document's reading of the same account.</summary>
public sealed class BankComparison
{
    /// <summary>Lines the document writes that the saved supplier does not have anywhere.</summary>
    public List<BankLine> Added { get; } = [];
    /// <summary>Same field, another value (an account one digit apart, another branch code, intermediary SWIFT ...).</summary>
    public List<(BankLine Saved, BankLine Document)> Changed { get; } = [];
    public bool HasAdded => Added.Count > 0;
    public bool HasChanged => Changed.Count > 0;
    public bool Any => HasAdded || HasChanged;
}

/// <summary>
/// 0.38.0 - saved suppliers are protected: what a document of a known supplier adds or changes is never written by itself.
/// New lines of a known account are shown green inside the saved paragraph; a changed value gives "Banking Details N
/// UPDATED" under the saved one (the changed characters green); the user keeps one (or both) and saves.
/// </summary>
public static class SupplierEnrichment
{
    private static readonly (string Key, Regex Rx)[] Keys =
    [
        ("intswift", new(@"(?i)^(?:intermediary|correspondent|receiving)\b.*\b(?:swift|bic)")),
        ("intbank", new(@"(?i)^(?:intermediary|correspondent|receiving)\b")),
        ("bankaddress", new(@"(?i)\bbank\b.*\baddress\b|^(?:branch\s+)?address\s+of\s+(?:the\s+)?bank")),
        ("swift", new(@"(?i)\b(?:swift|bic)\b")),
        ("iban", new(@"(?i)\biban\b")),
        ("account", new(@"(?i)\b(?:account|a/c|acct)\s*(?:number|no\.?|#)|^account$|^a/c$")),
        ("name", new(@"(?i)\b(?:beneficiary|account|holder)(?:'s)?\s+name\b|^beneficiary$|^company\s+name$")),
        ("bank", new(@"(?i)\b(?:beneficiary\s+)?bank(?:'s)?\s+name\b|^(?:beneficiary\s+)?bank$")),
        ("branchcode", new(@"(?i)\bbranch\s+(?:code|no\.?|number)\b")),
        ("bankcode", new(@"(?i)\bbank\s+(?:code|no\.?|number)\b|\bclearing\b")),
        ("routing", new(@"(?i)\b(?:routing|aba|sort\s*code|ifsc|cnaps|bsb)\b")),
        ("currency", new(@"(?i)^currency$|^account\s+currency$")),
        ("country", new(@"(?i)^(?:beneficiary\s+)?country(?:\s*/\s*region)?$")),   // 0.55.0 ("Bank Country" is the engine's own guess, not this)
    ];

    private static readonly Regex NoteLabel = new(@"(?i)\b(?:notes?|remarks?|instructions?)\s*\d*$");

    /// <summary>The labelled lines of a paragraph (a line without "label:" is kept with an empty key).</summary>
    public static List<BankLine> Lines(string? text)
    {
        var list = new List<BankLine>();
        foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var m = Regex.Match(line, @"^([^:：\n]{2,60}?)\s*[:：]\s*(.*)$");
            if (!m.Success || Regex.IsMatch(m.Groups[1].Value, @"^\d+$|https?$", RegexOptions.IgnoreCase))
            {
                list.Add(new BankLine(line, "", line, ""));
                continue;
            }
            var label = m.Groups[1].Value.Trim();
            list.Add(new BankLine(line, label, m.Groups[2].Value.Trim(), KeyOf(label)));
        }
        return list;
    }

    public static string KeyOf(string label)
    {
        // 0.44.0: "Branch Code Note" / "Account Name Note" / "SWIFT Remark" are notes of their own, never the value they talk about
        if (NoteLabel.IsMatch(label.Trim())) return "l:" + Alnum(label);
        foreach (var (key, rx) in Keys) if (rx.IsMatch(label.Trim())) return key;
        return "l:" + Alnum(label);
    }

    private static string Alnum(string? s) => Regex.Replace((s ?? "").ToUpperInvariant(), @"[^\p{L}\p{N}]", "");

    /// <summary>Company names compared without LIMITED / LTD, CO. / COMPANY, &amp; / AND.</summary>
    private static string NameKey(string v)
    {
        var syn = new Dictionary<string, string> { ["LIMITED"] = "LTD", ["COMPANY"] = "CO", ["CORPORATION"] = "CORP", ["INTERNATIONAL"] = "INTL" };
        var words = Regex.Split(v.ToUpperInvariant().Replace("&", " AND "), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0);
        return string.Concat(words.Select(w => syn.TryGetValue(w, out var s) ? s : w));
    }

    /// <summary>The fields compared (routing data); notes, terms, currency, country ... are not.</summary>
    private static readonly HashSet<string> Compared = ["account", "iban", "swift", "intswift", "bank", "bankaddress", "intbank", "branchcode", "bankcode", "routing", "name"];

    private static readonly HashSet<string> AddOnly = ["country", "currency"];

    private static string Words(string s) => string.Join(" ", Regex.Split(s.ToUpperInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0));

    /// <summary>0.40.0: a line the money is sent with (account, SWIFT, bank, its address / codes, intermediary, beneficiary).</summary>
    public static bool IsRoutingLabel(string label) => Compared.Contains(KeyOf(label));

    private static readonly Regex Cjk = new(@"[\u3400-\u9fff]");

    private static HashSet<string> SwiftCodes(string v) =>
        Regex.Matches(v.ToUpperInvariant(), @"[A-Z]{6}[A-Z0-9]{2}(?:[A-Z0-9]{3})?").Select(m => m.Value[..8]).ToHashSet();

    /// <summary>
    /// Same value for this field: spacing / punctuation / case aside; a name, bank or address read with an OCR slip
    /// (N0.188, H.0.) or cut / completed is the same; a bank named in Chinese is not compared with its English name;
    /// "CHASHKHH or CHASHKHHXXX" holds CHASHKHHXXX. Numbers (account, codes) must be equal.
    /// </summary>
    private static bool Same(string key, string a, string b)
    {
        string x = Alnum(a), y = Alnum(b);
        if (x == y) return true;
        if (Cjk.IsMatch(a) != Cjk.IsMatch(b)) return true;
        if (key is "swift" or "intswift") return SwiftCodes(a).Overlaps(SwiftCodes(b));
        if (key is "name" or "bank" or "intbank" or "bankaddress")
        {
            if (key == "name" && NameKey(a) == NameKey(b)) return true;
            if (x.Length == 0 || y.Length == 0 || x.Contains(y) || y.Contains(x)) return true;
            double ratio = (double)Lcs(x, y) / Math.Max(x.Length, y.Length);
            return ratio >= (key == "bankaddress" ? 0.6 : 0.8);
        }
        return false;
    }

    /// <summary>
    /// The document's reading of a saved account: lines it adds (nowhere in the saved supplier) and values it changes.
    /// <paramref name="recordText"/> = every saved field of the supplier (a line already kept in Activities is not new).
    /// </summary>
    public static BankComparison Compare(string? saved, string? document, string? recordText = null)
    {
        var cmp = new BankComparison();
        var savedLines = Lines(saved);
        var everything = Alnum((saved ?? "") + "\n" + (recordText ?? ""));
        foreach (var d in Lines(document))
        {
            if (AddOnly.Contains(d.Key) && d.Value.Length > 0)
            {
                // 0.55.0 (C1): the document's country / currency is offered when the supplier keeps none (never "changed")
                if (!savedLines.Any(s => s.Key == d.Key && s.Value.Length > 0)
                    && !Regex.IsMatch(" " + Words((saved ?? "") + "\n" + (recordText ?? "")) + " ", " " + Regex.Escape(Words(d.Value)) + " "))
                    cmp.Added.Add(d);
                continue;
            }
            if (!Compared.Contains(d.Key) || d.Value.Length == 0) continue;
            var same = savedLines.Where(s => s.Key == d.Key && s.Value.Length > 0).ToList();
            if (same.Count == 0)
            {
                // already kept elsewhere in the supplier (a long enough value: "003" could be part of anything)
                var v = Alnum(d.Value);
                if (!(v.Length >= 6 && everything.Contains(v))) cmp.Added.Add(d);
                continue;
            }
            if (same.Any(s => Same(d.Key, s.Value, d.Value))) continue;
            cmp.Changed.Add((same[0], d));
        }
        return cmp;
    }

    /// <summary>The saved paragraph with the document's changed values put in and its new lines added at the end.</summary>
    public static string Merge(string? saved, BankComparison cmp)
    {
        var lines = (saved ?? "").Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        foreach (var (s, d) in cmp.Changed)
        {
            int i = lines.FindIndex(l => l.Trim() == s.Raw);
            if (i >= 0) lines[i] = lines[i][..(lines[i].Length - lines[i].TrimStart().Length)] + s.Label + ": " + d.Value;
            else lines.Add(d.Raw);
        }
        foreach (var a in cmp.Added) lines.Add(a.Raw);
        return string.Join("\n", lines);
    }

    /// <summary>
    /// <paramref name="after"/> as pieces, the parts that are not in <paramref name="before"/> marked: a new line whole, a
    /// changed line only in its changed characters.
    /// </summary>
    public static List<TextSegment> Mark(string? before, string? after)
    {
        var old = (before ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var oldByLabel = Lines(before).Where(l => l.Key.Length > 0).GroupBy(l => l.Key).ToDictionary(g => g.Key, g => g.First());
        var segs = new List<TextSegment>();
        var lines = (after ?? "").Replace("\r", "").Split('\n');
        for (int n = 0; n < lines.Length; n++)
        {
            var line = lines[n];
            var t = line.Trim();
            if (t.Length == 0 || old.Contains(t)) segs.Add(new TextSegment(line, false));
            else
            {
                var parsed = Lines(t).FirstOrDefault();
                if (parsed is { Key.Length: > 0 } && oldByLabel.TryGetValue(parsed.Key, out var was) && !old.Contains(t) && Similar(was.Value, parsed.Value))
                {
                    int at = line.IndexOf(parsed.Value, StringComparison.Ordinal);
                    if (at > 0) segs.Add(new TextSegment(line[..at], false));
                    segs.AddRange(Diff(was.Value, parsed.Value));
                    if (at >= 0 && at + parsed.Value.Length < line.Length) segs.Add(new TextSegment(line[(at + parsed.Value.Length)..], false));
                }
                else segs.Add(new TextSegment(line, true));
            }
            if (n < lines.Length - 1) segs.Add(new TextSegment("\n", false));
        }
        return Join(segs);
    }

    /// <summary>Close enough to show character by character (otherwise the whole value is new).</summary>
    private static bool Similar(string a, string b) => a.Length > 0 && b.Length > 0 && a.Length < 300 && b.Length < 300
                                                       && Lcs(a, b) * 2 >= Math.Max(a.Length, b.Length);

    private static int Lcs(string a, string b)
    {
        var dp = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
            for (int j = b.Length - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        return dp[0, 0];
    }

    /// <summary>The characters of <paramref name="b"/> that are not in the common part with <paramref name="a"/>, marked.</summary>
    private static List<TextSegment> Diff(string a, string b)
    {
        var dp = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
            for (int j = b.Length - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var segs = new List<TextSegment>();
        int x = 0, y = 0;
        while (y < b.Length)
        {
            if (x < a.Length && a[x] == b[y]) { segs.Add(new TextSegment(b[y].ToString(), false)); x++; y++; }
            else if (x < a.Length && dp[x + 1, y] >= dp[x, y + 1]) x++;
            else { segs.Add(new TextSegment(b[y].ToString(), true)); y++; }
        }
        return segs;
    }

    private static List<TextSegment> Join(List<TextSegment> segs)
    {
        var res = new List<TextSegment>();
        var sb = new StringBuilder();
        bool? mark = null;
        foreach (var s in segs)
        {
            if (mark != null && s.Marked != mark) { res.Add(new TextSegment(sb.ToString(), mark.Value)); sb.Clear(); }
            mark = s.Marked;
            sb.Append(s.Text);
        }
        if (mark != null && sb.Length > 0) res.Add(new TextSegment(sb.ToString(), mark.Value));
        return res;
    }

    /// <summary>
    /// 0.39.0: a value already saved with the supplier (a line of its saved account or record with that value; a long value
    /// anywhere in it) - what Claude finds missing in the engine's reading but the saved data already has.
    /// </summary>
    public static bool IsSaved(string? value, string? saved, string? record = null)
    {
        var v = Alnum(value);
        if (v.Length == 0) return false;
        var all = (saved ?? "") + "\n" + (record ?? "");
        if (Lines(all).Any(l => Alnum(l.Value) == v || Alnum(l.Raw) == v)) return true;
        // a SWIFT with / without its branch "XXX" (only when the value is one SWIFT code, against saved SWIFT lines)
        if (Regex.IsMatch(v, @"^[A-Z]{6}[A-Z0-9]{2}(?:[A-Z0-9]{3})?$")
            && Lines(all).Any(l => l.Key is "swift" or "intswift" && SwiftCodes(l.Value).Contains(v[..8]))) return true;
        return v.Length >= 6 && Alnum(all).Contains(v);
    }

    /// <summary>The intermediary SWIFT written in a paragraph (null when none).</summary>
    public static string? IntermediarySwift(string? text) =>
        Lines(text).FirstOrDefault(l => l.Key == "intswift" && l.Value.Length > 0) is { } l
            ? Regex.Match(l.Value.ToUpperInvariant(), @"[A-Z]{6}[A-Z0-9]{2}(?:[A-Z0-9]{3})?") is { Success: true } m ? m.Value : null
            : null;
}
