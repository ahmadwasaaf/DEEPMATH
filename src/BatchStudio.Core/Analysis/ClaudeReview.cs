using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BatchStudio.Core.Analysis;

/// <summary>One difference Claude found between the document and the engine's reading.</summary>
public sealed record ReviewFinding(string Field, string Engine, string Document, string Kind, string Confidence, string Note)
{
    /// <summary>A banking field (account, SWIFT, bank, address, intermediary ...): never taken over without the user.</summary>
    public bool IsBank => ClaudeReview.IsBankField(Field);
    /// <summary>"high" / "medium": worth holding the row; "low" is shown only.</summary>
    public bool IsSure => Confidence is "high" or "medium";
}

/// <summary>Claude's review of one document: "ok" (agrees), "issues" (findings), or an error (not reviewed).</summary>
public sealed class ReviewResult
{
    public string Verdict { get; init; } = "";
    public List<ReviewFinding> Findings { get; init; } = [];
    public string Summary { get; init; } = "";
    public string? Error { get; init; }
    public double Seconds { get; set; }
    public bool Ok => Error == null;
    /// <summary>A sure difference in the banking details: the row waits for the user.</summary>
    public bool HoldsBank => Ok && Findings.Any(f => f.IsBank && f.IsSure);
    /// <summary>0.39.0: what Claude found online for a new supplier (never banking data).</summary>
    public List<ResearchItem> Research { get; init; } = [];
}

/// <summary>
/// 0.39.0: a new supplier's detail found online: native_name | address | activities | contact. Source "online" (with its
/// page) or "suggested_translation" (no registered name found: Claude's closest translation).
/// </summary>
public sealed record ResearchItem(string Field, string Value, string Source, string Url)
{
    public bool IsSuggestion => Source == "suggested_translation";
}

/// <summary>
/// 0.37.0 - the automatic reviewer: after the engine, Claude (Claude Code on this computer, the user's subscription) reads
/// the document and the engine's reading and reports what differs. Only the document is used; nothing is taken over by
/// itself - the differences are shown (green) for the user to decide, and the banking ones keep the row unticked.
/// </summary>
public static class ClaudeReview
{
    /// <summary>Files Claude reads as they are; Word / Excel / text documents go as plain text.</summary>
    public static readonly HashSet<string> DirectTypes = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".jpg", ".jpeg", ".png", ".gif", ".webp" };

    /// <summary>0.39.0: a new supplier: the review plus online research for the details the document does not give.</summary>
    public static string ResearchPrompt(string documentFile) => Prompt(documentFile).TrimEnd() + "\n\n" + """
        8. This supplier is NEW. After the review, research the company online (WebSearch / WebFetch) to complete
           the details the document does not give:
           - native_name : its registered name in its own language (Chinese, Hindi, Arabic ...). If it cannot be
                           found online, give your closest translation with source "suggested_translation".
           - address     : the company's address, ONLY when the document gives none.
           - activities  : a short summary of what the company does, with useful facts (products, founded, website).
           - contact     : phone numbers / e-mail / website found online.
           Never use online information for the banking details: they come from the document only.
           Make sure the company you found is the same one (name, city, products). If unsure, leave it out.
           Add to the same JSON object:
           "research":[{"field":"native_name|address|activities|contact","value":"...","source":"online|suggested_translation","url":"page used"}]
        """;

    public static string Prompt(string documentFile) => $$"""
        You are the reviewer for DEEPMATH, a program that extracts a supplier's company and banking details from a document.
        In the current folder there are two files:
          - {{documentFile}} : the supplier's document (read it with the Read tool)
          - engine.json : what the extraction engine read from that document
        Your job: check engine.json against the document, field by field.

        Rules:
        1. Use ONLY text that is visible in the document. No outside knowledge, no web search, no guessing, no translation.
        2. Check: company_name, company_name_local, company_address, contact, and every line inside bank_details
           (Beneficiary Name, Account Number, Beneficiary Bank, Bank Address, SWIFT/BIC, Bank Code, Branch Code,
           Intermediary bank and its SWIFT, currencies, country, notes, payment service provider).
        3. Report:
           - "wrong"   : the engine value differs from the document
           - "missing" : the document clearly writes a value the engine does not have
           - "junk"    : the engine has text that is not in the document or belongs to another party
                         (for example the payment provider's own address used as the bank address)
        4. For every finding copy the value exactly as written in the document.
        5. confidence: "high" only when the text is clearly legible; otherwise "medium" or "low".
        6. Do not report differences of letter case or spacing only.
        7. "field": the engine's field name, or for bank_details the line's label as "bank_details.<label>".

        Answer with ONLY one JSON object and nothing else:
        {"verdict":"ok" or "issues",
         "findings":[{"field":"...","engine":"...","document":"...","kind":"wrong|missing|junk","confidence":"high|medium|low","note":"short reason"}],
         "summary":"one or two short sentences"}
        """;

    /// <summary>What the engine read, as Claude gets it (engine.json).</summary>
    public static string EngineJson(AnalysisResult r)
    {
        var o = new JsonObject
        {
            ["company_name"] = r.CompanyName,
            ["company_name_local"] = r.LocalName,
            ["company_address"] = r.Address,
            ["contact"] = r.Contact,
            ["activity"] = r.Activity,
            ["business_category"] = r.BusinessCategory,
            ["bank_details"] = r.Bank,
            ["other_accounts"] = new JsonArray([.. r.AltBanks.Select(b => (JsonNode?)JsonValue.Create(b))]),
        };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Claude Code's output (--output-format json: {"result":"...","is_error":...}) or the bare answer.</summary>
    public static ReviewResult Parse(string output)
    {
        try
        {
            string answer = output.Trim().TrimStart('﻿');
            if (TryObject(answer) is JsonObject outer && outer["result"] is JsonNode res && outer["verdict"] == null)
            {
                if (outer["is_error"]?.GetValue<bool>() == true) return new ReviewResult { Error = res.ToString() };
                answer = res.GetValue<string>();
            }
            // the answer may be wrapped in ```json ... ``` or have a sentence around it: the outermost object
            int a = answer.IndexOf('{'), b = answer.LastIndexOf('}');
            if (a < 0 || b <= a) return new ReviewResult { Error = "no answer" };
            if (TryObject(answer[a..(b + 1)]) is not JsonObject o) return new ReviewResult { Error = "unreadable answer" };
            var findings = new List<ReviewFinding>();
            if (o["findings"] is JsonArray arr)
                foreach (var f in arr.OfType<JsonObject>())
                {
                    string S(string k) => f[k]?.ToString().Trim() ?? "";
                    var kind = S("kind").ToLowerInvariant();
                    var conf = S("confidence").ToLowerInvariant();
                    if (S("field").Length == 0 || (S("document").Length == 0 && kind != "junk")) continue;
                    findings.Add(new ReviewFinding(S("field"), S("engine"), S("document"),
                        kind is "wrong" or "missing" or "junk" ? kind : "wrong", conf is "high" or "medium" or "low" ? conf : "low", S("note")));
                }
            var research = new List<ResearchItem>();
            if (o["research"] is JsonArray ra)
                foreach (var f in ra.OfType<JsonObject>())
                {
                    string S(string k) => f[k]?.ToString().Trim() ?? "";
                    var field = S("field").ToLowerInvariant();
                    if (field is not ("native_name" or "address" or "activities" or "contact") || S("value").Length == 0) continue;
                    if (IsBankField(field)) continue;
                    research.Add(new ResearchItem(field, S("value"), S("source") == "suggested_translation" ? "suggested_translation" : "online", S("url")));
                }
            return new ReviewResult
            {
                Verdict = findings.Count == 0 ? "ok" : "issues",
                Findings = findings,
                Summary = o["summary"]?.ToString().Trim() ?? "",
                Research = research,
            };
        }
        catch (Exception ex) { return new ReviewResult { Error = ex.Message }; }
    }

    private static JsonObject? TryObject(string s)
    {
        try { return JsonNode.Parse(s) as JsonObject; } catch { return null; }
    }

    /// <summary>bank_details lines, other accounts, SWIFT / IBAN / account / intermediary ... are banking fields.</summary>
    public static bool IsBankField(string field) =>
        Regex.IsMatch(field ?? "", @"(?i)bank|account|swift|bic|iban|intermediar|correspondent|routing|sort\s*code|ifsc|cnaps|branch|beneficiary|currenc|clearing");

    /// <summary>The field as the user reads it: "bank_details.Branch Code" → "Branch Code".</summary>
    public static string FieldLabel(string field)
    {
        var f = Regex.Replace(field ?? "", @"(?i)^bank_details\.", "");
        return f switch
        {
            "company_name" => "Company name",
            "company_name_local" => "Company name (local)",
            "company_address" => "Company address",
            "contact" => "Contact",
            "activity" => "Activities",
            _ => f,
        };
    }
}
