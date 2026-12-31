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
    /// <summary>0.40.0: a line the money is sent with (account, SWIFT, bank, bank address / codes, intermediary, beneficiary
    /// name). Only these hold a row; notes, currencies, the provider are shown.</summary>
    public bool IsRouting => IsBank && SupplierEnrichment.IsRoutingLabel(ClaudeReview.FieldLabel(Field));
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
    public bool HoldsBank => Ok && Findings.Any(f => f.IsRouting && f.IsSure);
    /// <summary>0.45.0: the registry (or a directory) says the company is deregistered / revoked / lapsed / dissolved.</summary>
    /// <summary>0.46.0: the research found the company in no registry or directory at all.</summary>
    public bool NotFoundAnywhere => Research.Any(x => x.Field == "status" && Regex.IsMatch(x.Value, @"(?i)^\s*not\s*found\s*$"));
    public ResearchItem? ClosedStatus => Research.FirstOrDefault(x => x.Field == "status" && ClaudeReview.IsClosedStatus(x.Value));

    /// <summary>0.58.0 (R18): the registry files it as dormant, or it had a strike-off notice (even one discontinued).</summary>
    public ResearchItem? DormantOrStrikeOff => ClosedStatus != null ? null : Research.FirstOrDefault(x => x.Field == "status"
        && (Said(x.Value, @"dormant") || Said(x.Note ?? "", @"strike[\s-]*off\s+notice|gazette\s+notice|dormant")));

    /// <summary>0.61.0 (B14): the words are said, not denied ("No strike-off notice was found", "not dormant").</summary>
    private static bool Said(string text, string words)
    {
        foreach (Match m in Regex.Matches(text, "(?i)" + words))
        {
            var before = text[Math.Max(0, m.Index - 40)..m.Index];
            if (!Regex.IsMatch(before, @"(?i)\b(?:no|not|nor|never|without|neither|none)\b[^.;:]*$")) return true;
        }
        return false;
    }
    /// <summary>0.39.0: what Claude found online for a new supplier (never banking data).</summary>
    public List<ResearchItem> Research { get; init; } = [];
    /// <summary>0.44.0: English translations of the document's notes written in Chinese (label, translation).</summary>
    public List<(string Label, string Text)> Translations { get; init; } = [];
}

/// <summary>
/// 0.39.0: a new supplier's detail found online: native_name | address | activities | contact. Source "online" (with its
/// page) or "suggested_translation" (no registered name found: Claude's closest translation).
/// </summary>
public sealed record ResearchItem(string Field, string Value, string Source, string Url)
{
    public bool IsSuggestion => Source == "suggested_translation";
    /// <summary>0.41.0: found in an official company registry.</summary>
    public bool IsRegistry => Source == "registry";
    /// <summary>0.41.0: e.g. "another directory writes 辛亞茲貿易有限公司".</summary>
    public string Note { get; init; } = "";
    /// <summary>0.44.0: an official registry, or sources that agree with nothing against them. A single directory, a
    /// former name, disagreeing sources: not confirmed (shown "unconfirmed", the row is checked by the user).</summary>
    public bool Confirmed { get; init; }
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

    /// <summary>
    /// 0.39.0 / 0.41.0: a new supplier: the review plus online research for the details the document does not give, the
    /// registered name looked for in official registries first, and a category from the program's own list.
    /// </summary>
    public static string ResearchPrompt(string documentFile, IReadOnlyList<string>? categories = null, string? savedLeads = null) =>
        Prompt(documentFile).TrimEnd() + "\n\n" + ResearchPart(categories, savedLeads);

    /// <summary>
    /// 0.48.0: a saved supplier's profile brought up to date from the Suppliers page - no document, no review: the online
    /// research and the consolidation with its saved record only (its banking details are never touched).
    /// </summary>
    public static string ProfilePrompt(string supplierName, string savedLeads, IReadOnlyList<string>? categories = null) => $$"""
        You are the researcher for DEEPMATH, a program that keeps a record of each supplier.
        There is NO document this time and nothing to review: bring the saved record of the supplier
        "{{supplierName.Trim()}}" up to date from online sources, as steps 8a and 8 below say.
        Never propose anything about its banking details.

        Answer with ONLY one JSON object and nothing else:
        {"verdict":"ok","findings":[],"summary":"one or two short sentences on what you found","research":[...]}

        """ + ResearchPart(categories, savedLeads);

    private static string ResearchPart(IReadOnlyList<string>? categories, string? savedLeads) =>
        (string.IsNullOrWhiteSpace(savedLeads) ? "" : $$"""
        8a. This supplier is ALREADY SAVED (its record below). Work with two sources: the saved record and what you
            find online. Start from the saved leads (Chinese name, registration code, website) to find the company,
            VERIFY each saved fact against a source, and find its registration status.
            Then give, for each field, the value that SHOULD be in the record - and only where it should change:
            - a field whose saved value is already right (same meaning, other wording) is LEFT OUT;
            - a saved value that a source shows wrong or out of date: give the right one, and say the saved one and
              the source in "note" (the user decides with an Update button);
            - category: only when the saved one does not fit the real products, or a more specific category of the
              list fits better.
            - activities (when anything is new, when the saved text repeats itself, or when it breaks the activities
              rules below - e.g. the company's name written in Arabic letters, or not yet in the SECTIONS below -
              even with no new fact; then say in "note" what was rewritten): ONE consolidated text, in the SECTIONS
              of the activities rule below, that
              merges the saved Company's Activities and your findings WITHOUT LOSING ANY FACT (lossless, not a
              summary): every unique fact of both kept (founding date, capital, registration /
              social credit code, legal status, business, products, export records, tenders and government
              contracts, website, phone, e-mail); facts said twice written once; the same meaning in other words
              unified; facts that only look alike but differ kept apart; a CONFLICT between the two sources keeps
              both values, each with its source, marked "(يحتاج تحقق)"; every fact put in its section. Keep a
              "Bank info:" line of the saved text as its own last line, unchanged.
            Saved record:
            {{savedLeads.Trim()}}

        """) + """
        8. After the review, research the company online (WebSearch / WebFetch) to complete the details the document
           does not give. Search in this order:
             a) official company registries: Hong Kong Companies Registry (cr.gov.hk, ICRIS / e-Search lists of new
                companies - the weekly lists cr.gov.hk/docs/wrpt/RNC063_<dates>.pdf give the English AND Chinese
                name, the CR number and the date; search "<English name>" with "cr.gov.hk"; a company that CHANGED
                its name is in the lists of changed names (wk_new&changednamecoys_<date>.pdf, RNC063 "change of
                name"), not under its first name. Open the page of a large PDF itself (...pdf#page=N). When you
                cannot read a registry PDF, say so in "note" and in ■ تنبيهات - never "not found" because a file
                could not be read), China's National
                Enterprise Credit Information system, other countries' registries. A registered Chinese name is
                NEVER judged wrong because its words do not translate the English name - registries decide;
             b) company directories (Hong Kong company directories, Qichacha / Tianyancha, OpenCorporates ...);
             c) the company's own website (its Chinese / local-language page) and its Alibaba / Made-in-China store.
           A mainland Chinese name ends in 有限公司 or 有限责任公司: search both forms (and the city's name with it);
           eulerpool, Qichacha (qcc.com), Aiqicha and Tianyancha pages give the registration code and status.
           Fields:
           - native_name : ONLY a name written in another script (Chinese, Arabic, Cyrillic, Hindi ...): a company whose
                           registered name is in Latin letters (UK, Malaysia, India ...) has NO native_name - leave it out.
                           Its CURRENT REGISTERED name in its own language. Hong Kong companies use traditional Chinese
                           characters (貿易有限公司). Give the source: "registry" (an official registry), "online" (a
                           directory / its website). When sources disagree, give the registry's and name the other in
                           "note". A name that belongs to a FORMER name of the company is NOT its native_name: leave
                           native_name out and say the former names (English and Chinese) in the activities paragraph.
                           Say in "note" how the English name was linked to it: a source that gives both names, or
                           only the translation and the city (then "confirmed" is false).
                           Only when nothing is found, give your closest translation with source "suggested_translation".
                           A Chinese name the DOCUMENT writes is the document's (report it as company_name_local), never
                           a "suggested_translation". When native_name is a suggested_translation, end ■ تنبيهات with:
                           "الاسم الصيني ترجمة مقترحة وليس اسماً مسجلاً، يرجى مراجعة الاسم الرسمي مع المورد."
           - address     : the company's full address, ONLY when the document gives none. Its supplier pages on
                           Made-in-China / Alibaba / 1688 often give the factory's full address (street and number).
                           Write it in ENGLISH / Latin letters only (pinyin for Chinese place names: "No. 1318 Huanghe
                           North Road, Tianyuan District, Zhuzhou, Hunan, China"), never in Chinese characters; the
                           address in Chinese, when useful, goes inside the activities paragraph.
           - activities  : (any activities text) the company's name is written AS IT IS in ENGLISH ONLY: "شركة HABIBA
                           INTERNATIONAL TRADING LIMITED شركة خاصة ..." - no Chinese / local company name anywhere in it
                           (it has its own field; a different one goes to native_name), former names in English only,
                           never transliterated or translated into Arabic letters; the same for brand and product names.
           - activities  : IN ARABIC (Modern Standard Arabic), in SECTIONS - each a heading line starting with "■ "
                           and then its text; each heading EXACTLY as written below (Arabic | English, one line); a section with
                           nothing found is LEFT OUT; in this order:
                             ■ نبذة عامة | Overview   (who it is, in two or three sentences)
                             ■ البيانات القانونية | Legal Information   (registration no. / social credit code · incorporation date · type
                                                      · capital · legal representative / director · status)
                             ■ النشاط التجاري | Business Activities   (what it does; products on ONE line, comma-separated, in English)
                             ■ الشركات التابعة | Subsidiaries   (subsidiaries / affiliates, " · "-separated)
                             ■ المعايير والشهادات المعلنة | Standards & Certifications   (standards, certifications and inspection bodies, on one line)
                             ■ أسواق التصدير | Export Markets   (export markets and trade records)
                             ■ العناوين | Addresses   (registered and operating addresses, each with its kind)
                             ■ التواصل | Contact   (one line in ENGLISH: "Tel: … · Fax: … · E-mail: … · Website: …",
                                                      then any note on it in Arabic on its own line)
                             ■ تنبيهات | Warnings   (only warnings: dormant, strike-off notice, deregistered, overdue
                                                      filings, a document address that differs from the registry ...)
                           NOT warnings (never in ■ تنبيهات on their own): a company registered outside mainland China
                           with an account at a mainland bank (NRA / OSA / FTN accounts are made for that); a bank whose
                           head-office address or head-office SWIFT is given for a branch (Chinese banks do this).
                           Never write the document being reviewed (this invoice: its amount, date, route, goods) as a
                           fact about the company - not as a shipment, not as an export market: it is our own deal.
                           A date is written with what it is ("آخر إقرار سنوي مقدَّم في ..." / "الإقرار السنوي القادم
                           مستحق في ...") - never a date later than the update date of its own source as a past event.
                           Short lines, nothing lost, no sources section (sources go in "url" / "note"). Only facts you
                           found (a saved supplier: the consolidated text of 8a). When no activity is found, write the
                           registry facts and say its products are not known. Contact details and any other extra fact
                           go INSIDE these sections: there is no separate contact field.
           - status      : its registration status as the registry (or a directory) gives it: active, or the word it
                           uses when it is not (deregistered, revoked, cancelled, dissolved, lapsed, struck off), with
                           the source; when sources disagree, give the one that is not active and say the other in "note".
                           A directory that lists it as "Live" / 存续 / 在业 (and nothing says otherwise) gives "active" -
                           not "unknown".
                           A registry that files it as DORMANT (UK SIC 99999, "dormant company accounts") gives "dormant",
                           even while it is active. Any strike-off notice (even one discontinued later) goes in "note"
                           with its date, as "strike-off notice YYYY-MM-DD".
                           Every website or store page you write (its own site, an Alibaba / Made-in-China / 1688 store) you OPEN
                           yourself first (WebFetch): a page that opens is written as the site; a page that is gone (404,
                           "page unavailable", store closed) is NOT written as a site - write instead that it HAD that
                           store / site and that the page was unavailable on <today's date>. A search result listing a
                           page never shows that it is still live.
                           ALWAYS give a status: when the company is found (its own site, a directory, trade records)
                           but no source gives its registration status, give "unknown"; when NO registry or directory
                           record of this company is found at all, give "not found".
           - category    : from the products it really makes or sells (its store pages, trade records), not from
                           the words of its name: the MOST SPECIFIC category of the list below that fits, copied
                           exactly (salon / barber chairs: the salon equipment one, not furniture). When the products
                           are not known, keep the category its name gives ("... ELECTRONIC ..." -> the electronics one;
                           its registered Chinese name counts too: 電子貿易 = electronics); the general trading one only
                           when neither the products nor the name say what it sells. "source" of a category is "online"
                           (never "suggested_translation").
           Never use online information for the banking details: they come from the document only.
           Make sure the company you found is the same one (name, city, products). If unsure, leave it out.
           "confirmed": true only when an official registry gives it, or two independent sources agree and none
           contradicts it; false for a single directory, sources that disagree (two founding years ...), or a guess.
           Add to the same JSON object:
           "research":[{"field":"native_name|address|activities|category|status","value":"...","source":"registry|online|suggested_translation","confirmed":true|false,"url":"page used","note":"..."}]
        """ + (categories is { Count: > 0 } ? "\n           Categories:\n" + string.Join("\n", categories.Select(c => "             - " + c)) + "\n" : "");

    public static string Prompt(string documentFile) => $$"""
        You are the reviewer for DEEPMATH, a program that extracts a supplier's company and banking details from a document.
        In the current folder there are two files:
          - {{documentFile}} : the supplier's document (read it with the Read tool)
          - engine.json : what the extraction engine read from that document
        Your job: check engine.json against the document, field by field.

        Rules:
        1. Use ONLY text that is visible in the document. No outside knowledge, no web search, no guessing (translations
           only as rule 7b says).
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
        6b. Do not check business_category or activity (they are inferred on purpose).
        6d. Copy a value without the field's description around it (e.g. a trailing "...支行地址" = "address of the
            branch", "(美元)" after USD): the currency as its code (USD).
        6f. The engine keeps the account type (Business Account ...) and the payment methods accepted (SWIFT, CHATS,
            FPS ...) in "bank_info", not in bank_details: report them only when BOTH bank_info and bank_details miss
            or misread them. An account type written in either one is present, never "missing".
        6e. A SWIFT/BIC is 8 or 11 characters. If the document itself writes an invalid one (10 characters ...), report
            it with kind "wrong", the document's text, and note "invalid in the document" - do not ask the engine to
            copy it.
        6c. A one-time payment instruction (an invoice / contract / order number to quote, "payment for ...") is not a
            standing detail of the supplier: do not report it as missing.
        6g. When engine.json has no company_name but the document writes the beneficiary / account name, report BOTH
            "company_name" and "bank_details.Beneficiary Name" as "missing", with that name.
        7. "field": the engine's field name, or for bank_details the line's label as "bank_details.<label>".
        7b. A note / instruction line of bank_details (or one you report as missing) written in Chinese or another
            language than English: give its English translation in "translations" (the label and the translation).
            Findings themselves always copy the document's text, never a translation.

        Answer with ONLY one JSON object and nothing else:
        {"verdict":"ok" or "issues",
         "findings":[{"field":"...","engine":"...","document":"...","kind":"wrong|missing|junk","confidence":"high|medium|low","note":"short reason"}],
         "translations":[{"label":"Notes","text":"English translation"}],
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
            ["bank_details"] = r.Bank,
            // 0.46.0: the account type and the payment methods accepted are kept here, not in bank_details
            ["bank_info"] = string.Join("\n", (r.Activity ?? "").Replace("\r", "").Split('\n').Where(l => l.TrimStart().StartsWith("Bank info:", StringComparison.OrdinalIgnoreCase))),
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
                    if (field is not ("native_name" or "address" or "activities" or "contact" or "category" or "status") || S("value").Length == 0) continue;
                    // 0.58.0 (R17): a "native name" in Latin letters is the English name again - never a Chinese Name
                    if (field == "native_name" && !Regex.IsMatch(S("value"), @"[^\u0000-\u024F\s\p{P}\p{N}]")) continue;
                    if (IsBankField(field)) continue;
                    var src = S("source").ToLowerInvariant() switch { "suggested_translation" => "suggested_translation", "registry" => "registry", _ => "online" };
                    var conf = f["confirmed"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) ? cb : src == "registry";
                    var value = S("value");
                    if (field == "address" && Regex.IsMatch(value, @"[\u3400-\u9fff]"))      // 0.48.0: the address in English only
                    {
                        var latin = Regex.Match(value, @"\(([^()]*[A-Za-z][^()]*)\)");
                        if (!latin.Success) continue;
                        value = latin.Groups[1].Value.Trim();
                    }
                    research.Add(new ResearchItem(field, value, src, S("url")) { Note = S("note"), Confirmed = conf && src != "suggested_translation" });
                }
            // 0.54.0: research always ends with a status ("unknown" when the company was found but no source gave one)
            if (research.Count > 0 && !research.Any(r => r.Field == "status"))
                research.Add(new ResearchItem("status", "unknown", "online", "") { Note = "No source gave a registration status." });
            var translations = new List<(string Label, string Text)>();
            if (o["translations"] is JsonArray ta)
                foreach (var f in ta.OfType<JsonObject>())
                {
                    var label = f["label"]?.ToString().Trim() ?? "";
                    var text = f["text"]?.ToString().Trim() ?? "";
                    label = Regex.Replace(label, @"(?i)^bank_details\.", "");
                    if (label.Length > 0 && text.Length > 0 && !Regex.IsMatch(text, @"[\u3400-\u9fff]")) translations.Add((label, text));
                }
            return new ReviewResult
            {
                Verdict = findings.Count == 0 ? "ok" : "issues",
                Findings = findings,
                Summary = o["summary"]?.ToString().Trim() ?? "",
                Research = research,
                Translations = translations,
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
    /// <summary>0.45.0: a registration status that says the company may be closed.</summary>
    public static bool IsClosedStatus(string v) =>
        Regex.IsMatch(v ?? "", @"(?i)deregist|de-regist|revoked|cancel+ed|dissolv|lapsed|struck\s*off|strike\s*off|closed|liquidat|wound\s*up|inactive|注销|吊销|撤销|解散|清算|不存在|停业")
        && !Regex.IsMatch(v ?? "", @"(?i)^\s*(?:active|live|存续|在业|开业)\s*$");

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

/// <summary>
/// 0.40.0 - a new supplier as Claude approves it: the engine's reading with Claude's corrections from the DOCUMENT (bank
/// lines added / corrected / removed, the company's address, native name, contact) and, for the details the document does
/// not give, what Claude found online (native name, address, activities and contact into Activities). Never banking data
/// from online. The form starts with it (changes green); Save is the user's approval.
/// </summary>
public sealed class ClaudeFinal
{
    /// <summary>0.46.0: Chinese is most of the text (twice the characters outweigh the Latin letters) ("Mainland China (中国大陆)" already has its English).</summary>
    public static bool MostlyChinese(string v) =>
        2 * Regex.Matches(v ?? "", @"[\u3400-\u9fff]").Count > Regex.Matches(v ?? "", @"[A-Za-z]").Count;   // a character says about a word

    /// <summary>0.44.0: the supplier's name, corrected by Claude from the document (WOCW → WDCW).</summary>
    public string Name { get; set; } = "";
    /// <summary>0.44.0: details found online that are not confirmed (native_name, address, activities, contact, category).</summary>
    public HashSet<string> Unconfirmed { get; } = [];
    public string LocalName { get; set; } = "";
    public string Address { get; set; } = "";
    public string Contact { get; set; } = "";
    public string Activity { get; set; } = "";
    public string Bank { get; set; } = "";
    /// <summary>0.41.0: the category Claude chose from the program's list ("" = none).</summary>
    public string Category { get; set; } = "";
    /// <summary>0.41.0: where the native name comes from: document / registry / online / suggested_translation / not_found.</summary>
    public string NativeSource { get; set; } = "";
    /// <summary>What was changed, for the export ("Bank: Branch Code added (document)").</summary>
    public List<string> Applied { get; } = [];

    public static ClaudeFinal From(AnalysisResult r, ReviewResult rv, Func<ReviewFinding, bool>? skip = null)
    {
        var f = new ClaudeFinal { Name = r.CompanyName, LocalName = r.LocalName, Address = r.Address, Contact = r.Contact, Activity = r.Activity, Bank = r.Bank,
                                  NativeSource = r.LocalName.Trim().Length > 0 ? "document" : "" };
        if (!rv.Ok) return f;
        foreach (var x in rv.Findings)
        {
            if (skip?.Invoke(x) == true) continue;
            var field = Regex.Replace(x.Field, @"(?i)^bank_details\.", "");
            bool isBankLine = x.Field.StartsWith("bank_details", StringComparison.OrdinalIgnoreCase) || ClaudeReview.IsBankField(x.Field);
            if (isBankLine)
            {
                var label = ClaudeReview.FieldLabel(x.Field);
                var before = f.Bank;
                f.Bank = BankLine(f.Bank, label, x);
                if (f.Bank != before)                             // 0.42.0: only what was really put in the form
                    f.Applied.Add($"Bank - {label}: {x.Kind} ({(x.Kind == "junk" && x.Document.Length == 0 ? "removed" : x.Document)})");
                continue;
            }
            if (x.Kind == "junk") continue;                       // a company detail is never removed by itself
            switch (field.ToLowerInvariant())
            {
                case "company_name" when x.Document.Trim().Length > 2: f.Name = x.Document.Trim(); break;
                case "company_address": f.Address = x.Document; break;
                case "company_name_local": f.LocalName = x.Document; f.NativeSource = "document"; break;
                case "contact": f.Contact = x.Document; break;
                default: continue;                                // the category / activities stay the engine's
            }
            f.Applied.Add($"{ClaudeReview.FieldLabel(x.Field)}: {x.Kind} (document)");
        }
        // 0.44.0: the supplier's name and the beneficiary are one name: corrected in one, corrected in both
        static string K(string v) => Regex.Replace(v.ToUpperInvariant(), @"[^\p{L}\p{N}]", "");
        var ben = rv.Findings.FirstOrDefault(x => x.Kind == "wrong" && Regex.IsMatch(ClaudeReview.FieldLabel(x.Field), @"(?i)^beneficiary(?:'s)?\s*name$|^account\s*name$")
                                                  && skip?.Invoke(x) != true);
        if (K(f.Name) == K(r.CompanyName) && ben != null && K(ben.Engine) == K(r.CompanyName) && ben.Document.Trim().Length > 2)
        {
            f.Name = ben.Document.Trim();
            f.Applied.Add("Company name: wrong (document, as the beneficiary)");
        }
        // 0.60.0 (B13): the engine found no name and Claude reads the beneficiary in the document -> the supplier's name too
        var benMissing = rv.Findings.FirstOrDefault(x => x.Kind == "missing" && Regex.IsMatch(ClaudeReview.FieldLabel(x.Field), @"(?i)^beneficiary(?:'s)?\s*name$|^account\s*name$")
                                                         && skip?.Invoke(x) != true);
        if (f.Name.Trim().Length == 0 && benMissing != null && benMissing.Document.Trim().Length > 2)
        {
            f.Name = benMissing.Document.Trim();
            f.Applied.Add("Company name: missing (document, as the beneficiary)");
        }
        if (K(f.Name) != K(r.CompanyName))
        {
            var lines = f.Bank.Replace("\r", "").Split('\n').ToList();
            int at = lines.FindIndex(l => Regex.IsMatch(l, @"(?i)^\s*(?:beneficiary(?:'s)?\s*name|account\s*name)\s*:")
                                          && K(l[(l.IndexOf(':') + 1)..]) == K(r.CompanyName));
            if (at >= 0)
            {
                lines[at] = lines[at][..(lines[at].IndexOf(':') + 1)] + " " + f.Name;
                f.Bank = string.Join("\n", lines);
                f.Applied.Add($"Bank - Beneficiary Name: wrong ({f.Name}, as the company name)");
            }
        }
        // 0.44.0: the English translation of a note written in Chinese, under it (the document's own text, translated)
        foreach (var (label, text) in rv.Translations)
        {
            var lines = f.Bank.Replace("\r", "").Split('\n').ToList();
            int at = lines.FindIndex(l => SupplierEnrichment.Lines(l).FirstOrDefault() is { } b && string.Equals(b.Label, label, StringComparison.OrdinalIgnoreCase)
                                          && MostlyChinese(b.Value));
            if (at < 0) continue;
            var tl = label + " (translation)";
            if (lines.Any(l => l.TrimStart().StartsWith(tl + ":", StringComparison.OrdinalIgnoreCase))) continue;
            lines.Insert(at + 1, tl + ": " + text);
            f.Bank = string.Join("\n", lines);
            f.Applied.Add($"Bank - {tl}: added (translation of the document)");
        }
        // online, only into what is still empty; Activities: the (Arabic) summary first, the document's activity, then contact
        var summary = new List<string>();
        var contact = new List<string>();
        foreach (var x in rv.Research)
        {
            switch (x.Field)
            {
                case "native_name" when f.LocalName.Trim().Length == 0:
                    f.LocalName = x.Value;
                    f.NativeSource = x.Source;
                    break;
                case "address" when f.Address.Trim().Length == 0: f.Address = x.Value; break;
                case "address": continue;                                 // the document's address is kept
                case "activities" when !f.Activity.Contains(x.Value, StringComparison.OrdinalIgnoreCase): summary.Add(x.Value.Trim()); break;
                case "contact" when !f.Activity.Contains(x.Value, StringComparison.OrdinalIgnoreCase): contact.Add(x.Value.Trim()); break;
                case "category": f.Category = x.Value.Trim(); break;
                default: continue;
            }
            if (!x.Confirmed) f.Unconfirmed.Add(x.Field);
            f.Applied.Add($"{x.Field}: {x.Source}" + (x.Confirmed ? "" : ", unconfirmed"));
        }
        if (summary.Count + contact.Count > 0)
            f.Activity = string.Join("\n", summary.Concat(f.Activity.Trim().Length > 0 ? new[] { f.Activity.Trim() } : Array.Empty<string>()).Concat(contact));
        if (f.LocalName.Trim().Length == 0) f.NativeSource = "not_found";
        // 0.61.0 (R21): a Chinese name that is only Claude's translation stays in its field, and the supplier is asked for the real one
        if (f.NativeSource == "suggested_translation" && !f.Activity.Contains("ترجمة مقترحة"))
        {
            f.Activity = ActivitySections.AddWarning(f.Activity, SuggestedNameWarning);
            f.Applied.Add("activities: suggested-name warning added");
        }
        return f;
    }

    public const string SuggestedNameWarning = "الاسم الصيني ترجمة مقترحة وليس اسماً مسجلاً، يرجى مراجعة الاسم الرسمي مع المورد.";

    /// <summary>0.41.0: an account number without spaces (all its letters and digits kept).</summary>
    private static string Value(string key, string v) =>
        key is "account" or "iban" ? Regex.Replace(v.Trim(), @"^([A-Za-z0-9]+(?:\s+(?=[A-Za-z]*\d)[A-Za-z0-9]+)+)", m => Regex.Replace(m.Value, @"\s+", "")) : v.Trim();

    /// <summary>0.61.0 (B15): the usual order of a bank paragraph, so a line Claude adds goes in its place, not at the end.</summary>
    private static readonly string[] LineOrder = ["name", "account", "iban", "bank", "bankaddress", "swift", "branchcode", "bankcode", "routing", "intbank", "intswift"];

    private static int InsertAt(List<string> lines, string key)
    {
        int rank = Array.IndexOf(LineOrder, key);
        if (rank < 0) return lines.Count;                       // currency, notes ... : after the routing lines, as before
        for (int i = 0; i < lines.Count; i++)
        {
            var k = SupplierEnrichment.Lines(lines[i]).FirstOrDefault()?.Key ?? "";
            int r = Array.IndexOf(LineOrder, k);
            if (r > rank || (r < 0 && k.Length > 0 && !k.StartsWith("l:"))) return i;
            if (r < 0 && k.StartsWith("l:") && i > 0) return i;   // a note line: routing lines go before it
        }
        return lines.Count;
    }

    /// <summary>A bank line of the paragraph: added (missing), its value replaced (wrong) or removed (junk).</summary>
    private static string BankLine(string bank, string label, ReviewFinding x)
    {
        var lines = bank.Replace("\r", "").Split('\n').ToList();
        string key = SupplierEnrichment.KeyOf(label);
        int at = lines.FindIndex(l => SupplierEnrichment.Lines(l).FirstOrDefault() is { Key.Length: > 0 } b
                                      && (string.Equals(b.Label, label, StringComparison.OrdinalIgnoreCase) || (!key.StartsWith("l:") && b.Key == key)));
        if (at < 0 && x.Engine.Length > 3) at = lines.FindIndex(l => l.Contains(x.Engine, StringComparison.OrdinalIgnoreCase));
        switch (x.Kind)
        {
            case "junk" when at >= 0 && x.Document.Length > 0:    // 0.55.0: junk in a line the document has -> the document's value
                var jl = SupplierEnrichment.Lines(lines[at]).First().Label;
                lines[at] = (jl.Length > 0 ? jl : label) + ": " + Value(key, x.Document);
                break;
            case "junk":
                if (at >= 0) lines.RemoveAt(at);
                break;
            case "wrong" when at >= 0 && x.Note.Contains("invalid in the document", StringComparison.OrdinalIgnoreCase):
                break;                                            // the document's own error: shown, never copied
            case "wrong" when at >= 0:
                var lab = SupplierEnrichment.Lines(lines[at]).First().Label;
                lines[at] = (lab.Length > 0 ? lab : label) + ": " + Value(key, x.Document);
                break;
            default:                                              // missing (or a wrong value whose line is not there)
                if (x.Document.Length > 0) lines.Insert(InsertAt(lines, key), label + ": " + Value(key, x.Document));
                break;
        }
        return string.Join("\n", lines.Where((l, i) => l.Trim().Length > 0 || i < lines.Count - 1)).Trim('\n');
    }
}
