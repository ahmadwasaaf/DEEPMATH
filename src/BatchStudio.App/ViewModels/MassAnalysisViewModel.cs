using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using BatchStudio.App.Services;
using BatchStudio.Core.Analysis;
using BatchStudio.Core.Invoices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BatchStudio.App.ViewModels;

/// <summary>One analysed document in the review: what was read, which supplier / account it goes to, its amount.</summary>
public sealed partial class AnalysisItemViewModel : ObservableObject
{
    private readonly MassInvoiceViewModel _owner;
    public AnalysisMatch Match { get; }
    public AnalysisResult Result => Match.Result;

    public AnalysisItemViewModel(MassInvoiceViewModel owner, AnalysisMatch match, int no)
    {
        _owner = owner;
        Match = match;
        No = no;
        // the amount is only ever the file name's: the document's total is never used, only shown as a hint
        _amountText = match.Result.Amount is > 0 ? NewInvoiceViewModel.FormatMoney(match.Result.Amount.Value) : "";
        _supplierName = match.Supplier?.Name ?? StripLabel(match.Result.CompanyName);
        _include = IsReady && !IsTestDocument && !SwiftNeedsCheck;
    }

    /// <summary>"Customer: NINGBO ..." → "NINGBO ...": a label read with the name is not part of it.</summary>
    private static string StripLabel(string name) =>
        Regex.Replace(name ?? "", @"^\s*(?:beneficiary\s+)?(?:customer|name|company|beneficiary|account\s*name|payee)\s*[:：]\s*", "", RegexOptions.IgnoreCase).Trim();

    public int No { get; }
    public string FileName => Result.FileName.Length > 0 ? Result.FileName : Path.GetFileName(Result.File);

    [ObservableProperty] private string _amountText;
    /// <summary>The supplier's name (editable for a new supplier: the name it is saved with).</summary>
    [ObservableProperty] private string _supplierName;
    [ObservableProperty] private bool _include;

    public bool IsNewSupplier => !HasConflict && Match.Status == AnalysisStatus.NewSupplier && Match.Owner == null;

    /// <summary>The document says it is a sample / training / synthetic one: shown, but not ticked by default.</summary>
    public bool IsTestDocument => Result.Notes.Contains("test_document");

    /// <summary>
    /// The SWIFT was corrected from what the document shows, or an image leaves O / 0 open in its location / branch part:
    /// financial data is never guessed - not ticked until a person checked it against the document.
    /// </summary>
    public bool SwiftNeedsCheck => HoldingNotes.Any();

    /// <summary>The engine's remarks that keep this row unticked (what is exempt for a known account with the same SWIFT left out).</summary>
    public IEnumerable<string> HoldingNotes => Result.Notes.Where(n => NeedsCheckNotes.Contains(n)
                                                     && !(ClaudeCleared && ClearedByClaude.Contains(n))   // 0.55.0 (N18)
                                                     && !(Match.SwiftConfirmed && n is "swift_check" or "swift_corrected" or "v16_filled")
                                                     && !(IntermediaryConfirmed && n == "intermediary_swift_known")   // 0.38.0: the saved intermediary SWIFT
                                                     && !(n == "ocr_cleaned" && OcrCleanSafe))
                                     .Concat(Result.Notes.Where(n => n == "bank_name_from_saved" && Match.Status != AnalysisStatus.Matched)) // 0.34.0: a new supplier / account whose bank name is not in the document
                                     .Concat(ReviewHolds ? new[] { "claude_review" } : Array.Empty<string>())
                                     .Concat(ClaudeFilled ? new[] { "claude_filled" } : Array.Empty<string>())
                                     .Concat(CompanyMayBeClosed ? new[] { "company_closed" } : Array.Empty<string>())   // 0.45.0
                                     .Concat(CompanyDormant ? new[] { "company_dormant" } : Array.Empty<string>())       // 0.58.0
                                     .Concat(BankCompare is { HasChanged: true } ? new[] { "bank_changed" }
                                           : BankCompare is { HasAdded: true } ? new[] { "bank_lines_new" } : Array.Empty<string>());   // 0.37.0: Claude read the banking details differently

    /// <summary>The reading doubts Claude's agreement settles (never a failed check, two accounts or another currency).</summary>
    private static readonly HashSet<string> ClearedByClaude =
        ["name_corrected", "v16_filled", "swift_check", "swift_corrected", "ocr_cleaned", "intermediary_swift_known"];

    /// <summary>
    /// 0.55.0 (N18): Claude read the document and found nothing the saved supplier lacks, the account is the saved one,
    /// every SWIFT read is in the saved account and the document adds or changes no bank line: the engine's reading
    /// doubts no longer hold the row (the remarks stay shown).
    /// </summary>
    public bool ClaudeCleared => Review is { Ok: true } r && r.Findings.All(IsCovered)
                                 && Match.Status == AnalysisStatus.Matched && Match.Supplier != null && !HasConflict
                                 && BankCompare is not { HasChanged: true } && BankCompare is not { HasAdded: true }
                                 && SavedBankText.Length > 0 && SwiftsInSaved;

    private bool SwiftsInSaved
    {
        get
        {
            var saved = System.Text.RegularExpressions.Regex.Replace(SavedBankText.ToUpperInvariant(), "[^A-Z0-9]", "");
            var ids = (Result.Ids.TryGetValue("swift", out var a) ? a : []).Concat(Result.Ids.TryGetValue("intermediary_swift", out var b) ? b : []).ToList();
            return ids.Count > 0 && ids.All(x => x.Length >= 8 && saved.Contains(x.ToUpperInvariant()[..8]));
        }
    }

    /// <summary>
    /// 0.33.0 smart protection: a photo cleaned only where the payment is not routed (branch / bank code, bank address,
    /// country) with no digit lost, for a known account whose saved SWIFT is the one read: ticked, the remark stays.
    /// </summary>
    public bool OcrCleanSafe => Result.Notes.Contains("ocr_clean_safe") && Match.SwiftConfirmed
                                && Match.Status == AnalysisStatus.Matched && !HasConflict;

    /// <summary>
    /// Remarks that keep a row unticked until a person compared it with the document: a SWIFT / IBAN / IFSC / CNAPS
    /// that fails its check, two readers reading two accounts, several accounts, and an invoice in another currency
    /// than the account's. (The amount is always the file name's: the document's total is never compared.)
    /// </summary>
    private static readonly HashSet<string> NeedsCheckNotes =
    [
        "swift_corrected", "swift_check", "multiple_accounts", "account_differs", "iban_check_failed", "ifsc_check_failed",
        "cnaps_check_failed", "swift_iban_country_differs", "currency_differs", "account_misread", "intermediary_swift_known", "amount_from_name_text", "account_other_bank",
        "v16_filled",   // a field the engine filled or corrected: unticked until checked (no longer via swift_check)
        "account_unusual", "ocr_cleaned",   // never ticked alone - ocr_cleaned only when OcrCleanSafe (0.33.0)
        "account_personal",                 // 0.33.0: a personal / individual account for a company's payment
        "name_corrected",                   // 0.44.0: the image's extra reads changed the name - the main read differs
        "account_near_saved",               // 0.35.0: one digit apart from a saved account - which one is right is the user's call
    ];

    /// <summary>More than one supplier fits: the user picks the right one in the review.</summary>
    public List<Party> Candidates => Match.Candidates;
    public bool HasCandidates => Match.Candidates.Count > 0;
    [ObservableProperty] private Party? _picked;

    partial void OnPickedChanged(Party? value)
    {
        if (value == null) return;
        Match.Supplier = value;
        Match.Owner = null;
        Match.OtherAccount = false;
        Match.MatchedBy = "picked";
        // the document's account: one of the picked supplier's accounts, or a new one for it
        var hit = value.Banks.Where(b => b.Text.Trim().Length > 0).FirstOrDefault(b =>
            Result.AccountIds.Any(a => AnalysisMatcher.AccountIdsIn(b.Text).Any(k => AnalysisMatcher.SameAccount(a, k))));
        if (hit != null) { Match.Status = AnalysisStatus.Matched; Match.BankNumber = hit.Number; }
        else if (Result.AccountIds.Any() && Result.Bank.Length > 0 && AnalysisMatcher.NearSavedAccount(value, Result) is int near)
        { Match.Status = AnalysisStatus.Matched; Match.BankNumber = near; }
        else if (Result.AccountIds.Any() && Result.Bank.Length > 0) { Match.Status = AnalysisStatus.NewAccount; Match.BankNumber = null; }
        else { Match.Status = AnalysisStatus.Matched; Match.BankNumber = null; }
        Match.Note = Match.Status == AnalysisStatus.Matched && hit == null && Match.BankNumber != null ? "Analysis.NoteAccountMisread"
                   : Result.Amount is null or <= 0 ? "Analysis.NoteNoAmount" : "";
        if (Match.Note == "Analysis.NoteAccountMisread") { if (!Result.Notes.Contains("account_misread")) Result.Notes.Add("account_misread"); }
        else Result.Notes.Remove("account_misread");
        Result.Notes.Remove("account_near_saved");
        if (Match.Status == AnalysisStatus.NewAccount && AnalysisMatcher.NearDuplicateSaved(value, Result) is (int typo, _))
        {
            Match.BankNumber = typo;
            Match.Note = "Analysis.NoteSavedTypo";
            Result.Notes.Add("account_near_saved");
        }
        SupplierName = value.Name;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsNewSupplier));
        OnPropertyChanged(nameof(CanEditName));
        Changed();
    }
    public bool CanEditName => IsNewSupplier;

    /// <summary>
    /// The document's new account was checked in the Review form and saved with the supplier (or removed there): this
    /// invoice uses that saved account (null = the supplier's default account), nothing more is added by Approve all.
    /// </summary>
    /// <summary>0.41.0: blocked only because the account imitates a saved one (the known supplier's form can show both).</summary>
    public bool IsLookalikeOnly => Result.Conflicts.Count > 0 && Result.Conflicts.All(c => c.Code == "account_lookalike");

    /// <summary>0.41.0: the user confirmed the account with the supplier (kept it and saved).</summary>
    internal void ClearConflict(string code)
    {
        Result.Conflicts.RemoveAll(c => c.Code == code);
        Result.Notes.Remove(code);
        if (Match.Note == "Analysis.NoteOtherBank") Match.Note = "";
        Result.Notes.Remove("account_other_bank");
        OnPropertyChanged(nameof(HasConflict));
        OnPropertyChanged(nameof(ConflictDetails));
        OnPropertyChanged(nameof(IsReady));
    }

    internal void UseSavedAccount(Party supplier, int? bank)
    {
        Match.Supplier = supplier;
        Match.Status = AnalysisStatus.Matched;
        Match.BankNumber = bank;
        Match.MatchedBy = "review";
        if (Match.Note is "Analysis.NoteAccountMisread" or "Analysis.NoteSavedTypo") Match.Note = "";
        Result.Notes.Remove("account_misread");
        Result.Notes.Remove("account_near_saved");          // decided in the form (replaced, kept both, or removed)
        BankCompare = null;                                 // 0.38.0: the account's new / changed data decided in the form
        Match.SwiftConfirmed = true;
        SupplierName = supplier.Name;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Remarks));
        OnPropertyChanged(nameof(ShortRemarks));
        OnPropertyChanged(nameof(HasRemarks));
        OnPropertyChanged(nameof(ShowShortRemarks));
        OnPropertyChanged(nameof(SwiftNeedsCheck));
        Changed();
    }

    public decimal? Amount =>
        decimal.TryParse(AmountText.Replace(",", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var a) && a > 0 ? a : null;

    /// <summary>
    /// The document contradicts itself: the engine refuses to decide (no tick, cannot be approved here) and says why.
    /// </summary>
    public bool HasConflict => Result.HasConflict;

    /// <summary>Can be put on a row: a supplier (known or new) and an amount, and no contradiction in the document.</summary>
    public bool IsReady => !HasConflict && Match.Status != AnalysisStatus.Attention && Amount != null && SupplierName.Trim().Length > 0;

    /// <summary>ok (known supplier, known account) | acct (new account) | new (new supplier) | warn (attention).</summary>
    public string State => HasConflict ? "block" : IsTestDocument ? "test" : Match.Status switch
    {
        AnalysisStatus.Matched => "ok",
        AnalysisStatus.NewAccount => "acct",
        AnalysisStatus.NewSupplier => Match.OtherAccount ? "acct" : "new",
        _ => "warn",
    };

    public string StatusText => (IsTestDocument ? Loc.T("Analysis.StTestDocument") + " · " : "")
                                + (HasConflict ? Loc.T("Analysis.StBlocked") : BaseStatusText);

    private string BaseStatusText => Match.Status switch
    {
        AnalysisStatus.Matched => Match.BankNumber is int n && n > 1 ? Loc.F("Analysis.StMatchedN", n) : Loc.T("Analysis.StMatched"),
        AnalysisStatus.NewAccount => Loc.T("Analysis.StNewAccount"),
        AnalysisStatus.NewSupplier when Match.Owner != null => Loc.T(Match.OtherAccount ? "Analysis.StSameNewOther" : "Analysis.StSameNew"),
        AnalysisStatus.NewSupplier => Loc.T("Analysis.StNewSupplier"),
        _ => Loc.T("Analysis.StAttention"),
    };

    /// <summary>Account no. / IBAN and SWIFT read in the document.</summary>
    public string AccountText
    {
        get
        {
            // the account as the document writes it (TEST-ACCT-00481), the compact id only for matching
            // 0.61.0 (B17): the account as Claude corrected it from the document (OSA... kept), else the engine's
            var bankText = ClaudeFinal?.Bank is { Length: > 0 } cb ? cb : Result.Bank ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(bankText,
                @"(?im)^(?:Account Number|Account No\.?|IBAN)(?:\s*\([^)\n]{0,20}\))?:[ \t]*(\S.*?)\s*$");
            var acc = m.Success ? m.Groups[1].Value : Result.AccountIds.FirstOrDefault() ?? "";
            var swift = Result.Ids.TryGetValue("swift", out var s) ? s.FirstOrDefault() ?? "" : "";
            if (acc.Length == 0) return swift.Length > 0 ? "SWIFT: " + swift : "";   // no account: never shown as if it were one
            return swift.Length > 0 ? $"{acc} · {swift}" : acc;
        }
    }

    public bool HasAccountText => AccountText.Length > 0;

    /// <summary>Remarks shown under the status (why it needs a look, what the engine guessed).</summary>
    public string Remarks => string.Join(" · ", RemarkList());

    /// <summary>
    /// A blocked document: only why (the kind of conflict), on two lines at most - the conflicting values and what to do
    /// open with "View conflict details".
    /// </summary>
    public string ShortRemarks => HasConflict
        ? string.Join(" · ", Result.Conflicts.Select(c => Application.Current?.TryFindResource("Analysis.ConflictShort." + c.Code) as string ?? c.Code).Distinct())
        : Remarks;

    /// <summary>The conflicts in full: what contradicts what, and what to do.</summary>
    public string ConflictDetails => string.Join("\n", RemarkList().Select(r => "• " + r));

    public bool ShowShortRemarks => HasRemarks && !HasConflict;

    /// <summary>Where the document is now (Package moves it to the Desktop).</summary>
    [ObservableProperty] private string? _movedTo;
    public string FilePath => MovedTo ?? Result.File;
    public bool IsMoved => MovedTo != null;

    partial void OnMovedToChanged(string? value)
    {
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(IsMoved));
        OnPropertyChanged(nameof(Remarks));
        OnPropertyChanged(nameof(ShortRemarks));
        OnPropertyChanged(nameof(HasRemarks));
        OnPropertyChanged(nameof(ShowShortRemarks));
    }

    /// <summary>The supplier's name clicked: its details (known: the saved supplier; new or blocked: what the document says).</summary>
    [RelayCommand]
    private void OpenSupplier() => _owner.OpenSupplier(this);

    /// <summary>A new supplier checked in the Review form (written by Approve all); null = what the engine read.</summary>
    public ReviewDraft? Draft { get; set; }

    // ------------------------------------------------------------------ 0.38.0: the document against the saved supplier
    /// <summary>Known supplier and account: what the document adds to / changes in saved account <see cref="CompareBank"/>.</summary>
    public BankComparison? BankCompare { get; private set; }
    public int? CompareBank { get; private set; }
    public string SavedBankText { get; private set; } = "";
    /// <summary>The corrected intermediary SWIFT is the one saved with this account (as the beneficiary SWIFT is exempt).</summary>
    public bool IntermediaryConfirmed { get; private set; }
    /// <summary>Empty fields of the saved supplier the document fills (address, Chinese name, contact, activities): added by Approve all.</summary>
    public List<(string Header, string Value)> InfoToAdd { get; private set; } = [];

    /// <summary>The saved supplier's other fields (Activities, notes ...), for what is already saved.</summary>
    public string SavedRecordText { get; private set; } = "";

    internal void SetEnrichment(BankComparison? cmp, int? bank, string savedText, bool intermediaryOk, List<(string, string)> info, string record = "")
    {
        BankCompare = cmp is { Any: true } ? cmp : null;
        CompareBank = bank;
        SavedBankText = savedText;
        SavedRecordText = record;
        IntermediaryConfirmed = intermediaryOk;
        InfoToAdd = info;
        if (SwiftNeedsCheck && Include) SetInclude(false);
        OnPropertyChanged(nameof(SwiftNeedsCheck));
        Changed();
    }

    // ------------------------------------------------------------------ 0.37.0: Claude's review of the document
    /// <summary>Claude's review of the document (null: not reviewed).</summary>
    [ObservableProperty] private ReviewResult? _review;
    [ObservableProperty] private bool _reviewing;

    /// <summary>0.56.0 (N19): the estimated percentage while Claude reviews this row.</summary>
    public ClaudeProgress Progress { get; } = new();
    public void ClaudeStarted(bool research) => Progress.Start(research);
    public void ClaudeEnded(bool ok) => Progress.End(ok);

    /// <summary>Reviewed by Claude: a new supplier, a document with remarks, or a row that is not ticked.</summary>
    public bool NeedsClaude => IsNewSupplier || HasConflict || HasRemarks || !Include || Match.Status != AnalysisStatus.Matched;

    /// <summary>0.39.0: what Claude finds that the saved supplier (this account / its record) already has: shown, never holding.</summary>
    public bool IsCovered(ReviewFinding f) =>
        f.Kind != "junk" && (SavedBankText.Length > 0 && SupplierEnrichment.IsSaved(f.Document, SavedBankText, SavedRecordText)
                             // 0.40.0: a one-time instruction the engine kept for this payment only is not a missing detail
                             || Result.TransactionNotes.Any(t => SupplierEnrichment.IsSaved(f.Document, t))
                             || ContactSaved(f));

    /// <summary>
    /// 0.57.0 (B8): a contact finding is saved when every phone number, e-mail and Skype / contact name in it is somewhere
    /// in the saved record (as the Activities keep them, in another order and wording).
    /// </summary>
    private bool ContactSaved(ReviewFinding f)
    {
        if (!f.Field.Contains("contact", StringComparison.OrdinalIgnoreCase) || SavedRecordText.Length == 0) return false;
        var doc = f.Document ?? "";
        var saved = SavedRecordText + "\n" + SavedBankText;
        var pieces = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(doc, @"\+?\d[\d\- ()]{6,}\d"))
            pieces.Add("#" + System.Text.RegularExpressions.Regex.Replace(m.Value, @"\D", ""));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(doc, @"[\w.+-]+@[\w-]+(?:\.[\w-]+)+"))
            pieces.Add(m.Value);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(doc, @"(?i)(?:skype|contact(?:\s+person)?|wechat|whatsapp)\s*[:：]\s*([\w.\-]{3,})"))
            pieces.Add(m.Groups[1].Value);
        if (pieces.Count == 0) return false;
        var flat = System.Text.RegularExpressions.Regex.Replace(saved, @"\D", "");
        return pieces.All(p => p.StartsWith('#')
            ? flat.Contains(p[1..])
            : saved.Contains(p, StringComparison.OrdinalIgnoreCase));
    }
    private int OpenFindings => Review is { Ok: true } r ? r.Findings.Count(f => !IsCovered(f)) : 0;
    private int CoveredFindings => Review is { Ok: true } r ? r.Findings.Count(IsCovered) : 0;

    /// <summary>A sure banking difference that the saved data does not already have: the row waits for the user.</summary>
    /// <summary>0.45.0: Claude's research found the company deregistered / revoked / lapsed: checked before paying.</summary>
    public bool CompanyMayBeClosed => !_claudeDecided && Review is { Ok: true, ClosedStatus: not null };

    /// <summary>0.58.0 (R18): dormant in its registry, or a strike-off notice - held for the user, like a closed one.</summary>
    public bool CompanyDormant => !_claudeDecided && Review is { Ok: true, DormantOrStrikeOff: not null };

    public bool ReviewHolds => !_claudeDecided && Review is { Ok: true } r && r.Findings.Any(f => f.IsRouting && f.IsSure && !IsCovered(f));

    // ------------------------------------------------------------------ 0.40.0: a new supplier as Claude approves it
    private bool _claudeDecided;
    /// <summary>The engine's reading with Claude's corrections (document) and online details; null: nothing to add.</summary>
    public ClaudeFinal? ClaudeFinal { get; private set; }
    /// <summary>A new supplier Claude filled in: the form is opened, checked and saved before it is approved.</summary>
    public bool ClaudeFilled => !_claudeDecided && Draft == null && IsNewSupplier && ClaudeFinal is { Applied.Count: > 0 };

    /// <summary>The supplier's form was saved: the user decided on what Claude found.</summary>
    internal void ClaudeDecided()
    {
        if (_claudeDecided) return;
        _claudeDecided = true;
        OnPropertyChanged(nameof(SwiftNeedsCheck));
        OnPropertyChanged(nameof(UntickReason));
        Changed();
    }

    public string ReviewText
    {
        get
        {
            if (Reviewing) return Loc.T("Claude.RowReviewing");
            if (Review == null) return "";
            if (!Review.Ok) return Loc.T("Claude.RowNotReviewed");
            var t = OpenFindings == 0 ? Loc.T("Claude.RowAgrees") : Loc.F("Claude.RowFindings", OpenFindings);
            if (CoveredFindings > 0) t += "  ·  " + Loc.F("Claude.RowCovered", CoveredFindings);
            if (Review.Research.Count > 0) t += "  ·  " + Loc.F("Claude.RowResearch", Review.Research.Count);
            return t + "  ·  " + Loc.F("Claude.RowSeconds", Math.Round(Review.Seconds));
        }
    }
    public bool HasReviewText => ReviewText.Length > 0;
    public bool ReviewHasFindings => OpenFindings > 0 || Review is { Ok: true, Research.Count: > 0 };

    partial void OnReviewingChanged(bool value) { OnPropertyChanged(nameof(ReviewText)); OnPropertyChanged(nameof(HasReviewText)); }

    partial void OnReviewChanged(ReviewResult? value)
    {
        ClaudeFinal = value is { Ok: true } && (value.Findings.Count > 0 || value.Research.Count > 0)
            ? BatchStudio.Core.Analysis.ClaudeFinal.From(Result, value, IsCovered) : null;
        OnPropertyChanged(nameof(AccountText));                      // 0.61.0 (B17)
        OnPropertyChanged(nameof(HasAccountText));
        // 0.44.0: a new supplier's name as Claude read it in the document (the user's own edit is kept)
        if (IsNewSupplier && Draft == null && ClaudeFinal is { } fin && fin.Name.Trim().Length > 2
            && fin.Name != Result.CompanyName && SupplierName == StripLabel(Result.CompanyName))
            SupplierName = StripLabel(fin.Name);
        OnPropertyChanged(nameof(ReviewText));
        OnPropertyChanged(nameof(HasReviewText));
        OnPropertyChanged(nameof(ReviewHasFindings));
        OnPropertyChanged(nameof(HasClaudeExport));
        OnPropertyChanged(nameof(SwiftNeedsCheck));
        OnPropertyChanged(nameof(Remarks));
        OnPropertyChanged(nameof(ShortRemarks));
        OnPropertyChanged(nameof(HasRemarks));
        OnPropertyChanged(nameof(ShowShortRemarks));
        // banking details Claude reads differently: never ticked by itself (the user compares and ticks)
        if ((ReviewHolds || ClaudeFilled || CompanyMayBeClosed || CompanyDormant) && Include) SetInclude(false);
        OnPropertyChanged(nameof(UntickReason));
        Changed();
    }

    private List<string> RemarkList()
    {
        var list = new List<string>();
        if (ClaudeCleared && Result.Notes.Any(ClearedByClaude.Contains)) list.Add(Loc.T("Claude.Cleared"));   // 0.55.0 (N18)
        // the contradictions first: what they are and between what
        foreach (var c in Result.Conflicts)
            if (Application.Current?.TryFindResource("Analysis.Conflict." + c.Code) is string ct)
                list.Add(c.Detail.Length > 0 ? ct + " (" + c.Detail + ")" : ct);
        if (HasConflict)
        {
            // blocked: what else the engine noticed (no SWIFT, new supplier without bank ...) adds nothing to it
            list.Add(Loc.T("Analysis.ConflictManual"));
            if (Result.AltBanks.Count > 0) list.Add(Loc.F("Analysis.AltAccounts", Result.AltBanks.Count));
            return list.Distinct().ToList();
        }
        if (Review is { Ok: true, NotFoundAnywhere: true }) list.Add(Loc.T("Claude.NotFoundAnywhere"));
        if (Review is { Ok: true, ClosedStatus: { } cs })
            list.Add(Loc.F("Claude.CompanyClosed", cs.Value) + (cs.Url.Length > 0 ? " (" + cs.Url + ")" : ""));
        if (Review is { Ok: true, DormantOrStrikeOff: { } ds })   // 0.58.0 (R18)
        {
            var notice = System.Text.RegularExpressions.Regex.Match(ds.Note ?? "", @"(?i)strike[\s-]*off\s+notice[^.;]*");
            list.Add(Loc.F("Claude.CompanyDormant", (System.Text.RegularExpressions.Regex.IsMatch(ds.Value + " " + ds.Note, "(?i)dormant") ? "dormant" : ds.Value)
                           + (notice.Success ? " · " + notice.Value.Trim() : "")) + (ds.Url.Length > 0 ? " (" + ds.Url + ")" : ""));
        }
        if (Match.Note.Length > 0 && !(Match.Note == "Analysis.NoteNoAmount" && Amount != null)) list.Add(Loc.T(Match.Note));
        // 0.38.0: the document against the saved supplier
        if (BankCompare is { HasChanged: true } bc) list.Add(Loc.F("Enrich.RowChanged", CompareBank ?? 1, string.Join(", ", bc.Changed.Select(c => c.Document.Label))));
        else if (BankCompare is { HasAdded: true } ba) list.Add(Loc.F("Enrich.RowAdded", CompareBank ?? 1, string.Join(", ", ba.Added.Select(a => a.Label))));
        if (InfoToAdd.Count > 0) list.Add(Loc.F("Enrich.RowInfo", string.Join(", ", InfoToAdd.Select(x => x.Header))));
        if (IntermediaryConfirmed && Result.Notes.Contains("intermediary_swift_known")) list.Add(Loc.T("Enrich.IntermediarySaved"));
        if (Match.SwiftConfirmed && Result.Notes.Any(n => n is "swift_check" or "swift_corrected")) list.Add(Loc.T("Analysis.SwiftConfirmed"));
        if (OcrCleanSafe && Result.Notes.Contains("ocr_cleaned")) list.Add(Loc.T("Analysis.OcrSafeTicked"));
        // a blocked document: what it names, not verified (copied by the user once confirmed with the supplier)
        foreach (var c in Result.Candidates) list.Add(Loc.F("Analysis.Candidate", c.ToString()));
        // this payment only (a reference to quote ...): never saved with the supplier
        foreach (var t in Result.TransactionNotes) list.Add(Loc.F("Analysis.TxNote", t));
        // the file name is not an amount: what the document's total says, as a hint (the amount is typed by the user)
        if (((Result.Amount is not > 0 && Amount == null) || Result.Notes.Contains("amount_from_name_text")) && Result.DocumentAmount is decimal da && da > 0)
            list.Add(Loc.F("Analysis.DocumentTotalHint", (Result.DocumentCurrency.Length > 0 ? Result.DocumentCurrency + " " : "") + NewInvoiceViewModel.FormatMoney(da)));
        if (Match.MatchedBy == "similar" && Match.Supplier != null) list.Add(Loc.F("Analysis.NoteSimilar", Result.CompanyName));
        if (Match.Candidates.Count > 0 && Picked == null) list.Add(Loc.T("Analysis.PickSupplier"));
        // nothing read: the engine's own remarks (no account, no SWIFT ...) add nothing
        if (Match.Note != "Analysis.NoteNothingRead")
            foreach (var n in Result.Notes)
            {
                if (n == "currency_differs" && Result.DocumentCurrency.Length > 0)
                    list.Add(Loc.F("Analysis.Engine.currency_differs_values", Result.DocumentCurrency, AccountCurrency()));
                else if (Application.Current?.TryFindResource("Analysis.Engine." + n) is string text) list.Add(text);
            }
        if (Match.Note != "Analysis.NoteNothingRead" && Result.AltBanks.Count > 0)
            list.Add(Loc.F("Analysis.AltAccounts", Result.AltBanks.Count));
        return list.Distinct().ToList();
    }

    public bool HasRemarks => Remarks.Length > 0;


    /// <summary>The "Currency:" line of the banking details.</summary>
    private string AccountCurrency() =>
        Regex.Match(Result.Bank, @"(?im)^Currency:\s*([A-Z]{3})") is { Success: true } m ? m.Groups[1].Value : "-";

    /// <summary>The row as the Review shows it (stage 5 of the report): status, supplier, account, the saved data, remarks.</summary>
    public List<string> ReviewLines()
    {
        var l = new List<string>
        {
            "Status: " + StatusText,
            "Supplier: " + SupplierName + (Match.Supplier is { Id.Length: > 0 } s ? $" ({s.Id})" : Draft != null ? " (new - checked in the form)" : ""),
            "Account: " + (AccountText.Length > 0 ? AccountText : "-"),
            "Amount: " + (AmountText.Length > 0 ? AmountText : "-"),
            "Ticked: " + (Include ? "yes" : "no - " + UntickReason),
        };
        // 0.42.0: the document against the saved account
        if (SavedBankText.Length > 0)
        {
            l.Add($"Saved account compared: Banking Details {CompareBank ?? 1}");
            if (BankCompare is { HasChanged: true } bc)
                l.AddRange(bc.Changed.Select(c => $"• changed - {c.Document.Label}: saved \"{c.Saved.Value}\" - document \"{c.Document.Value}\""));
            if (BankCompare is { HasAdded: true } ba)
                l.AddRange(ba.Added.Select(x => $"• new line - {x.Raw}"));
            if (BankCompare == null) l.Add("• the document's bank lines are all in the saved account");
            if (IntermediaryConfirmed) l.Add("• intermediary SWIFT = the saved one");
        }
        if (InfoToAdd.Count > 0) l.Add("Empty saved fields filled on Approve all: " + string.Join(", ", InfoToAdd.Select(x => x.Header)));
        var remarks = RemarkList();
        if (remarks.Count > 0)
        {
            l.Add(HasConflict ? "Conflict (as in the red box):" : "Remarks:");
            l.AddRange(remarks.Select(r => "• " + r));
        }
        return l;
    }

    /// <summary>0.42.0: Claude's review (stage 4 of the report).</summary>
    public List<string> ClaudeLines()
    {
        var l = new List<string>();
        if (Review is { Ok: true } rv)
        {
            l.Add("Claude review: " + (OpenFindings == 0 ? "agrees" : OpenFindings + " difference(s)")
                  + (CoveredFindings > 0 ? $", {CoveredFindings} already saved" : "") + $" ({rv.Seconds:0.0} s)");
            if (rv.Summary.Length > 0) l.Add(rv.Summary);
            l.AddRange(rv.Findings.Select(f => $"• {ClaudeReview.FieldLabel(f.Field)} ({f.Kind}, {f.Confidence}{(IsCovered(f) ? ", already saved" : "")}): document \"{f.Document}\" - engine \"{f.Engine}\""
                                                 + (f.Note.Length > 0 ? " - " + f.Note : "")));
            if (rv.Research.Count > 0)
            {
                l.Add("Claude online research (new supplier):");
                l.AddRange(rv.Research.Select(x => $"• {x.Field} ({x.Source.Replace('_', ' ')}): {x.Value}" + (x.Url.Length > 0 ? " - " + x.Url : "")
                                                   + (x.Note.Length > 0 ? " - " + x.Note : "")));
            }
        }
        else if (Review is { Ok: false } bad) l.Add("Claude review: not reviewed (" + bad.Error + ")");
        return l;
    }

    /// <summary>0.42.0: the data the form shows for this document (stage 6 of the report).</summary>
    public List<string> FinalLines()
    {
        var l = new List<string>();
        string bank;
        if (Draft != null)
        {
            l.Add("New supplier as saved in the form:");
            l.AddRange(Draft.Values.Where(kv => kv.Value.Trim().Length > 0).Select(kv => $"{kv.Key}: {kv.Value}"));
            return l;
        }
        if (IsNewSupplier && ClaudeFinal is { } fin)
        {
            l.Add("Supplier name: " + (SupplierName.Length > 0 ? SupplierName : Result.CompanyName));
            l.Add("Chinese / local name: " + (fin.LocalName.Length > 0 ? fin.LocalName : "-") + (fin.NativeSource.Length > 0
                  ? $"  [{fin.NativeSource.Replace('_', ' ')}{(fin.Unconfirmed.Contains("native_name") && fin.NativeSource == "online" ? ", unconfirmed" : "")}]" : ""));
            l.Add("Company address: " + (fin.Address.Length > 0 ? fin.Address : "-"));
            if (fin.Category.Length > 0) l.Add("Category: " + fin.Category);
            l.Add("Company's Activities:");
            l.Add(fin.Activity.Length > 0 ? fin.Activity : "-");
            bank = fin.Bank;
        }
        else if (SavedBankText.Length > 0)
        {
            l.Add($"Saved supplier {Match.Supplier?.Id} - Banking Details {CompareBank ?? 1}"
                  + (BankCompare != null ? " (with the document's new / changed lines, green in the form until Save)" : ""));
            bank = BankCompare != null ? SupplierEnrichment.Merge(SavedBankText, BankCompare) : SavedBankText;
        }
        else
        {
            l.Add("Supplier name: " + (SupplierName.Length > 0 ? SupplierName : Result.CompanyName));
            bank = Result.Bank;
        }
        l.Add("");
        l.Add("--- Banking details ---");
        l.Add(bank.Trim().Length > 0 ? bank : "(none)");
        return l;
    }

    /// <summary>Everything read, for the tooltip of the supplier.</summary>
    public string Details
    {
        get
        {
            var parts = new List<string> { Result.CompanyName };
            if (Result.LocalName.Length > 0) parts.Add(Result.LocalName);
            if (Result.Address.Length > 0) parts.Add(Result.Address);
            if (Result.Bank.Length > 0) parts.Add("\n" + Result.Bank);
            return string.Join("\n", parts.Where(p => p.Length > 0));
        }
    }

    partial void OnAmountTextChanged(string value) => Changed();
    partial void OnSupplierNameChanged(string value) => Changed();
    partial void OnIncludeChanged(bool value)
    {
        if (!_autoSet) _byHand = true;
        OnPropertyChanged(nameof(UntickReason));
        OnPropertyChanged(nameof(HasUntickReason));
        _owner.RecountReview();
    }

    private bool _autoSet, _byHand;

    /// <summary>Include set by the program (not by a click): the untick reason stays the program's own.</summary>
    internal void SetInclude(bool value)
    {
        _autoSet = true;
        try { Include = value; } finally { _autoSet = false; }
    }

    public bool HasUntickReason => !Include;

    /// <summary>Why this row is not ticked (the export and the box's tooltip): the program's reason, or a click.</summary>
    public string UntickReason
    {
        get
        {
            if (Include) return "";
            if (HasConflict) return Loc.T("Analysis.WhyConflict");
            if (IsTestDocument) return Loc.T("Analysis.WhyTest");
            if (Match.Status == AnalysisStatus.Attention) return Loc.T("Analysis.WhyAttention");
            if (Amount == null) return Loc.T("Analysis.WhyNoAmount");
            if (SupplierName.Trim().Length == 0) return Loc.T("Analysis.WhyNoName");
            var hold = HoldingNotes.ToList();
            if (hold.Contains("company_closed")) return Loc.T("Claude.WhyClosed");
            if (hold.Contains("company_dormant")) return Loc.T("Claude.WhyDormant");
            if (hold.Count == 1 && hold[0] == "claude_review") return Loc.T("Claude.WhyHeld");
            if (hold.Count == 1 && hold[0] == "claude_filled") return Loc.T("Claude.WhyFilled");
            if (hold.Count == 2 && hold.Contains("claude_review") && hold.Contains("claude_filled")) return Loc.T("Claude.WhyFilled");
            if (hold.Count == 1 && hold[0] == "bank_changed") return Loc.T("Enrich.WhyChanged");
            if (hold.Count == 1 && hold[0] == "bank_lines_new") return Loc.T("Enrich.WhyAdded");
            if (hold.Count > 0) return Loc.F("Analysis.WhyNotes", string.Join(", ", hold));
            return _byHand ? Loc.T("Analysis.WhyByHand") : Loc.T("Analysis.WhyUnknown");
        }
    }

    private void Changed()
    {
        if (IsReady && !Include && !IsTestDocument && !SwiftNeedsCheck && !_byHand) SetInclude(true);
        if (!IsReady && Include) SetInclude(false);
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(Remarks));
        OnPropertyChanged(nameof(ShortRemarks));
        OnPropertyChanged(nameof(HasRemarks));
        OnPropertyChanged(nameof(ShowShortRemarks));
        _owner.RecountReview();
    }

    public void FormatAmount()
    {
        if (Amount is decimal a) AmountText = NewInvoiceViewModel.FormatMoney(a);
    }

    /// <summary>The small up arrow beside the file name: what the analysis read, as "&lt;name&gt;.txt" on the Desktop.</summary>
    [RelayCommand]
    private async Task ExportText() => await _owner.ExportTextAsync([this]);

    /// <summary>0.43.0: "Claude &lt;file&gt;.txt" from the row (next to the engine's arrow).</summary>
    [RelayCommand]
    private void ExportClaude() => _owner.ExportClaudeFrom(this);

    /// <summary>0.46.0: the row's supplier is saved: its record can go out as "&lt;supplier&gt; INFO.pdf".</summary>
    public bool HasSavedRecord => Match.Supplier != null && !HasConflict;

    [RelayCommand]
    private Task ExportRecord() => _owner.ExportSupplierRecordAsync(this);
    public bool HasClaudeExport => Review is { Ok: true };

    [RelayCommand]
    private void OpenFile()
    {
        try
        {
            if (File.Exists(FilePath)) Process.Start(new ProcessStartInfo(FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }
}

/// <summary>Mass Invoice › Analysis: a folder of supplier documents read by the engine, reviewed, then put on the rows.</summary>
public sealed partial class MassInvoiceViewModel
{
    public ObservableCollection<AnalysisItemViewModel> ReviewItems { get; } = [];
    [ObservableProperty] private bool _isAnalysing;
    [NotifyPropertyChangedFor(nameof(IsReviewShown), nameof(IsReviewMinimized))]
    [ObservableProperty] private bool _isReviewing;
    /// <summary>Minimized: the review keeps its documents while the user works on the rows, and comes back with one click.</summary>
    [NotifyPropertyChangedFor(nameof(IsReviewShown), nameof(IsReviewMinimized))]
    [ObservableProperty] private bool _reviewHidden;
    public bool IsReviewShown => IsReviewing && !ReviewHidden;
    public bool IsReviewMinimized => IsReviewing && ReviewHidden;
    public string RestoreText => Loc.F("Analysis.Restore", ReviewItems.Count);
    /// <summary>The supplier form of a review row (its name clicked): known supplier, new supplier or blocked document.</summary>
    [ObservableProperty] private bool _isReviewFormOpen;
    private PartyFormViewModel? _reviewForm;
    private AnalysisItemViewModel? _reviewFormItem;
    /// <summary>The account number the document's new account got in the Review form of a known supplier (null = none).</summary>
    private int? _reviewAccount;

    public PartyFormViewModel ReviewForm
    {
        get
        {
            if (_reviewForm != null) return _reviewForm;
            _reviewForm = new PartyFormViewModel(main);
            _reviewForm.Closed += OnReviewFormClosed;
            return _reviewForm;
        }
    }

    [RelayCommand]
    private void MinimizeReview() => ReviewHidden = true;

    [RelayCommand]
    private void RestoreReview() => ReviewHidden = false;

    /// <summary>
    /// A review row's supplier name clicked. Known supplier: its saved details (Save writes them at once). New supplier or
    /// blocked document: the supplier form filled with what the engine read, with the export arrow and Package; Save keeps
    /// the checked values for Approve all (a blocked document is matched again with the bank details entered).
    /// </summary>
    internal void OpenSupplier(AnalysisItemViewModel item)
    {
        if (IsBusy) return;
        Refresh();
        var form = ReviewForm;
        // a further document of a new supplier: that supplier's first document holds its details
        var target = !item.HasConflict && item.Match.Status == AnalysisStatus.NewSupplier && item.Match.Owner is { } owner
            ? ReviewItems.FirstOrDefault(x => x.Match == owner) ?? item : item;
        void Open() { if (File.Exists(item.FilePath)) item.OpenFileCommand.Execute(null); }
        bool known = !item.HasConflict && item.Match.Supplier is { Id.Length: > 0 }
                     && item.Match.Status is AnalysisStatus.Matched or AnalysisStatus.NewAccount;
        if (item.IsLookalikeOnly && item.Match.Supplier is { Id.Length: > 0 } suspectOf)
        {
            // 0.41.0: an account made to look like a saved one: the known supplier with the document's account as the next
            // "Banking Details N" in light red - both can be exported (PDF) and sent to the supplier to confirm.
            // Cancel adds nothing; Save with it kept = confirmed by the supplier; removed + Save = stays blocked.
            if (!form.OpenExisting(false, suspectOf.Id)) return;
            _reviewAccount = form.AddSuspectAccount(item.Result.Bank);
            form.SetReviewHeader(item.FileName, item.StatusText, item.ConflictDetails, async () => await ExportTextAsync([item]) ?? "",
                () => Loc.F("Analysis.Packaged", PackageFile(item)), Open, item.MovedTo != null);
            form.Info = _reviewAccount is int sn ? Loc.F("Analysis.LookalikeInForm", sn) : Loc.T("Enrich.NoFreeAccount");
        }
        else if (known)
        {
            if (!form.OpenExisting(false, item.Match.Supplier!.Id)) return;
            _reviewAccount = null;
            if (item.Match.Status == AnalysisStatus.Matched && item.BankCompare is { } cmp && item.CompareBank is int nb)
            {
                // 0.38.0: the saved account with the document's new lines in green, or "N UPDATED" under it when a value changed
                var merged = SupplierEnrichment.Merge(item.SavedBankText, cmp);
                var marks = SupplierEnrichment.Mark(item.SavedBankText, merged);
                form.SetReviewHeader(item.FileName, "", "", async () => await ExportTextAsync([item]) ?? "",
                    () => Loc.F("Analysis.Packaged", PackageFile(item)), Open, item.MovedTo != null);
                if (cmp.HasChanged)
                {
                    _reviewAccount = form.AddUpdatedAccount(nb, merged, marks);
                    form.Info = _reviewAccount != null ? Loc.F("Enrich.FormChanged", nb) : Loc.T("Enrich.NoFreeAccount");
                }
                else if (form.MarkAccount(nb, merged, marks))
                {
                    _reviewAccount = nb;
                    form.Info = Loc.F("Enrich.FormAdded", nb);
                }
            }
            else if (item.Match.Status == AnalysisStatus.NewAccount && item.Result.Bank.Trim().Length > 0)
            {
                // the document's new account: shown as the next "Banking Details N", selected, to check before Save
                _reviewAccount = form.AddReviewAccount(item.Result.Bank);
                form.SetReviewHeader(item.FileName, "", "", async () => await ExportTextAsync([item]) ?? "",
                    () => Loc.F("Analysis.Packaged", PackageFile(item)), Open, item.MovedTo != null);
                if (_reviewAccount != null) form.Info = Loc.F("Analysis.NewAccountInForm", _reviewAccount.Value);
                if (_reviewAccount != null && item.Match.Note == "Analysis.NoteSavedTypo" && item.Match.BankNumber is int typo)
                    form.Info = Loc.F("Analysis.SavedTypoInForm", item.Result.AccountIds.FirstOrDefault() ?? "", typo, _reviewAccount.Value);
            }
            else if (item.Match.Note == "Analysis.NoteAccountMisread" && item.Match.BankNumber is int near)
            {
                form.SetReviewHeader(item.FileName, "", "", async () => await ExportTextAsync([item]) ?? "",
                    () => Loc.F("Analysis.Packaged", PackageFile(item)), Open, item.MovedTo != null);
                form.Info = Loc.F("Analysis.MisreadInForm", item.Result.AccountIds.FirstOrDefault() ?? "", near);
            }
            // 0.43.0: the engine's export arrow on every review form (next to Claude's icon)
            else form.SetReviewHeader(item.FileName, "", "", async () => await ExportTextAsync([item]) ?? "", null, Open, false);
        }
        else
        {
            var values = new Dictionary<string, string>(target.Draft?.Values ?? DocumentValues(target), StringComparer.OrdinalIgnoreCase);
            // 0.40.0: a new supplier opens as Claude approves it (document corrections, details found online), changes green
            List<string> claudeHeaders = [];
            IReadOnlyList<TextSegment>? bankMarks = null;
            Dictionary<string, (string, bool)>? badges = null;
            if (target.Draft == null && !item.HasConflict && item.ClaudeFinal is { Applied.Count: > 0 } fin)
                (claudeHeaders, bankMarks, badges) = ApplyClaude(values, item.Result, fin);
            if (!form.OpenDraft(values, target.Draft?.Theme?.Hex, d => SaveDraft(target, d))) return;
            if (claudeHeaders.Count > 0 || bankMarks != null || badges != null) form.MarkClaude(claudeHeaders, bankMarks, badges);
            form.SetReviewHeader(item.FileName, item.HasConflict ? item.StatusText : "", item.HasConflict ? item.ConflictDetails : "",
                async () => await ExportTextAsync([item]) ?? "", () => Loc.F("Analysis.Packaged", PackageFile(item)), Open, item.MovedTo != null);
            if (target.Draft == null && CategoryIsDefault(target.Result)) form.Info = Loc.T("Analysis.CategoryDefault");
            else if (target.Draft == null && target.Result.Notes.Contains("category_from_name"))
                form.Info = Loc.F("Analysis.CategoryFromName", target.Result.BusinessCategory);
        }
        form.SetClaudeReview(item.Review, item.IsCovered);
        form.SetClaudeExport(item.Review is { Ok: true } ? () => ExportClaude(item) : null);
        if (item.ClaudeFilled && form.Info.Length == 0) form.Info = Loc.T("Claude.FormFilled");
        _reviewFormItem = item;
        IsReviewFormOpen = true;
    }

    /// <summary>
    /// 0.40.0: Claude's final reading put into a new supplier's form values (native name, address + contact, activities,
    /// the first account). Returns the headers it changed and the account's marks (what differs from the engine, green).
    /// </summary>
    private (List<string> Headers, IReadOnlyList<TextSegment>? BankMarks, Dictionary<string, (string, bool)>? Badges) ApplyClaude(
        Dictionary<string, string> values, AnalysisResult r, ClaudeFinal fin)
    {
        var changed = new List<string>();
        var badges = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        var page = Main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == "suppliers");
        if (page == null) return (changed, null, null);
        var headers = page.Headers;
        void Put(int col, string value)
        {
            if (col <= 0 || col >= headers.Count) return;
            var h = headers[col];
            var now = values.TryGetValue(h, out var v) ? v : "";
            if (string.Equals((now ?? "").Trim(), value.Trim(), StringComparison.Ordinal)) return;
            values[h] = value.Trim();
            changed.Add(h);
        }
        // 0.44.0: the name Claude corrected from the document (green; the row list already shows it)
        int nameCol = AnalysisRecords.Find(headers, "Supplier Name (English)", "Supplier Name");
        if (nameCol > 0 && nameCol < headers.Count && fin.Name != r.CompanyName && values.TryGetValue(headers[nameCol], out var nm)
            && string.Equals(nm.Trim(), StripName(fin.Name), StringComparison.Ordinal))
            changed.Add(headers[nameCol]);
        (string, bool) Unconfirmed() => (Loc.T("Claude.Unconfirmed"), true);
        int nativeCol = AnalysisRecords.Find(headers, "Chinese Name", "Native Name");
        Put(nativeCol, fin.LocalName);
        // 0.41.0: where the native name comes from - a suggested translation is never shown as the registered name
        if (nativeCol > 0 && nativeCol < headers.Count && fin.NativeSource.Length > 0)
            badges[headers[nativeCol]] = fin.NativeSource switch
            {
                "registry" => (Loc.T("Claude.NativeRegistry"), false),
                "online" when fin.Unconfirmed.Contains("native_name") => (Loc.T("Claude.NativeOnlineUnconfirmed"), true),
                "online" => (Loc.T("Claude.NativeOnline"), false),
                "suggested_translation" => (Loc.T("Claude.NativeSuggested"), true),
                "not_found" => (Loc.T("Claude.NativeNotFound"), true),
                _ => (Loc.T("Claude.NativeDocument"), false),
            };
        // 0.41.0: Claude's category from the list, when the document did not say what the supplier does
        int catCol = AnalysisRecords.Find(headers, "Category (English | Arabic)", "Category");
        // 0.61.0 (R22): "general trading" never replaces the specific category the name gave (ELECTRONIC -> Electronics)
        bool generalOverName = r.Notes.Contains("category_from_name") && r.BusinessCategory.Length > 0
                               && !System.Text.RegularExpressions.Regex.IsMatch(r.BusinessCategory, "(?i)trad")
                               && System.Text.RegularExpressions.Regex.IsMatch(fin.Category, "(?i)general\\s+trading");
        if (catCol > 0 && fin.Category.Length > 0 && !generalOverName && (CategoryIsDefault(r) || r.Notes.Contains("category_from_name"))
            && _categories.FirstOrDefault(c => string.Equals(c.Text.Trim(), fin.Category, StringComparison.OrdinalIgnoreCase)
                                              || c.Text.StartsWith(fin.Category.Split('|')[0].Trim() + " ", StringComparison.OrdinalIgnoreCase)) is { } cat)
        {
            Put(catCol, cat.Text);
            badges[headers[catCol]] = fin.Unconfirmed.Contains("category") ? Unconfirmed() : (Loc.T("Claude.CategoryChosen"), false);
        }
        var address = fin.Address.Trim().Length == 0 || fin.Address.TrimStart().StartsWith("Company Address", StringComparison.OrdinalIgnoreCase)
            ? fin.Address : "Company Address: " + fin.Address.Trim();
        Put(AnalysisRecords.Find(headers, "Company Address", "Address"),
            fin.Contact.Length > 0 ? (address + "\n" + fin.Contact.Replace(" · ", "\n")).Trim() : address);
        int addrCol = AnalysisRecords.Find(headers, "Company Address", "Address");
        if (addrCol > 0 && addrCol < headers.Count && fin.Address != r.Address && (fin.Unconfirmed.Contains("address") || fin.Unconfirmed.Contains("contact")))
            badges[headers[addrCol]] = Unconfirmed();
        int actCol = AnalysisRecords.Find(headers, "Company’s Activities", "Company's Activities", "Activities");
        Put(actCol, fin.Activity);
        if (actCol > 0 && actCol < headers.Count && fin.Unconfirmed.Contains("activities")) badges[headers[actCol]] = Unconfirmed();
        IReadOnlyList<TextSegment>? marks = null;
        int bankCol = SupplierBanks.BaseColumn(headers);
        if (bankCol > 0 && bankCol < headers.Count && fin.Bank.Trim() != r.Bank.Trim())
        {
            values[headers[bankCol]] = fin.Bank;
            marks = SupplierEnrichment.Mark(r.Bank, fin.Bank);
        }
        return (changed, marks, badges.Count > 0 ? badges : null);
    }

    private static string StripName(string name) =>
        Regex.Replace(name ?? "", @"^\s*(?:beneficiary\s+)?(?:customer|name|company|beneficiary|account\s*name|payee)\s*[:：]\s*", "", RegexOptions.IgnoreCase).Trim();

    /// <summary>0.40.0: "Claude &lt;file&gt;.txt" on the Desktop: what Claude finally approved, next to the engine's export.</summary>
    /// <summary>
    /// 0.46.0: a saved supplier's own record (Chinese name, address, category, activities) as leads for Claude's research:
    /// it verifies them and finds the registration status from them, instead of searching from nothing.
    /// </summary>
    private string? SavedLeads(AnalysisItemViewModel item)
    {
        if (item.Match.Supplier is not { } sup) return null;
        return Main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == "suppliers")?.SavedLeadsFor(sup.Id);
    }

    internal async Task ExportSupplierRecordAsync(AnalysisItemViewModel item)
    {
        if (item.Match.Supplier is not { } sup) return;
        var page = Main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == "suppliers");
        if (page == null) return;
        ReviewNote = Loc.T("SupplierPdf.Exporting");
        ReviewNote = await page.ExportSupplierPdfAsync(sup.Id) ?? "";
    }

    internal void ExportClaudeFrom(AnalysisItemViewModel item)
    {
        try { ExportClaude(item); }
        catch (Exception ex) { ReviewNote = ex.Message; }
    }

    private string ExportClaude(AnalysisItemViewModel item)
    {
        if (item.Review is not { Ok: true } rv) return "";
        var fin = item.ClaudeFinal ?? ClaudeFinal.From(item.Result, rv, item.IsCovered);
        var r = item.Result;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("DEEPMATH - Claude's final reading - " + item.FileName);
        sb.AppendLine("Reviewed: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + $"  ({rv.Seconds:0.0} s)");
        sb.AppendLine("Source file: " + item.FilePath);
        sb.AppendLine();
        sb.AppendLine("Amount (from file name): " + item.AmountText);
        sb.AppendLine("Supplier name: " + (item.SupplierName.Length > 0 ? item.SupplierName : r.CompanyName));
        sb.AppendLine("Chinese / local name: " + Dash(fin.LocalName) + (fin.NativeSource.Length > 0 ? "  [" + fin.NativeSource.Replace('_', ' ')
                      + (fin.Unconfirmed.Contains("native_name") && fin.NativeSource == "online" ? ", unconfirmed" : "") + "]" : ""));
        if (fin.Category.Length > 0) sb.AppendLine("Category (Claude): " + fin.Category);
        sb.AppendLine("Company address: " + Dash(fin.Address));
        sb.AppendLine("Contact: " + Dash(fin.Contact));
        sb.AppendLine("Activity:");
        sb.AppendLine(Dash(fin.Activity));
        sb.AppendLine();
        sb.AppendLine("--- Banking details (document only) ---");
        sb.AppendLine(fin.Bank);
        sb.AppendLine();
        sb.AppendLine("--- Claude's summary ---");
        sb.AppendLine(Dash(rv.Summary));
        sb.AppendLine();
        sb.AppendLine("--- Differences from the engine ---");
        if (rv.Findings.Count == 0) sb.AppendLine("none - Claude agrees with the engine");
        foreach (var f in rv.Findings)
            sb.AppendLine($"• {ClaudeReview.FieldLabel(f.Field)} ({f.Kind}, {f.Confidence}{(item.IsCovered(f) ? ", already saved" : "")}): "
                          + $"document \"{f.Document}\" - engine \"{f.Engine}\"" + (f.Note.Length > 0 ? " - " + f.Note : ""));
        if (rv.Research.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("--- Found online (never banking data) ---");
            foreach (var x in rv.Research)
                sb.AppendLine($"• {x.Field} ({x.Source.Replace('_', ' ')}): {x.Value}" + (x.Url.Length > 0 ? " - " + x.Url : "") + (x.Note.Length > 0 ? " - " + x.Note : ""));
        }
        if (fin.Applied.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("--- What Claude put in the form ---");
            foreach (var a in fin.Applied) sb.AppendLine("• " + a);
        }
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var stem = "Claude " + Path.GetFileNameWithoutExtension(item.FileName);
        foreach (var c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
        var path = Path.Combine(desktop, stem + ".txt");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(desktop, $"{stem} ({n}).txt");   // 0.45.0: never over another one
        File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(false));
        ReviewNote = Loc.F("Claude.ExportSaved", Path.GetFileName(path));
        return ReviewNote;
        static string Dash(string v) => string.IsNullOrWhiteSpace(v) ? "-" : v.Trim();
    }

    /// <summary>What a new supplier's form starts with: the engine's reading in the sheet's columns (header → value).</summary>
    private Dictionary<string, string> DocumentValues(AnalysisItemViewModel item)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var page = Main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == "suppliers");
        if (page == null) return values;
        var headers = page.Headers;
        var template = TemplateNames.FirstOrDefault(t => string.Equals(t, "INVOICE", StringComparison.OrdinalIgnoreCase)) ?? TemplateNames.FirstOrDefault();
        var row = AnalysisRecords.NewSupplier(headers, "", item.Result, item.SupplierName, CategoryOf(item.Result), template);
        for (int i = 1; i < headers.Count; i++) values[headers[i]] = row[i];
        // the supplier's other documents in this review fill what this one leaves empty (Chinese name, address ...)
        foreach (var other in ReviewItems.Where(x => x != item && x.Match.Owner == item.Match))
        {
            var more = AnalysisRecords.NewSupplier(headers, "", other.Result, item.SupplierName, CategoryOf(other.Result), template);
            for (int i = 1; i < headers.Count; i++)
                if (values[headers[i]].Length == 0 && more[i].Length > 0 && !SupplierBanks.IsBankHeader(headers, i)) values[headers[i]] = more[i];
        }
        // the document's other accounts (USD + EUR ...) as accounts 2, 3 ...
        int n = 2;
        foreach (var alt in item.Result.AltBanks) values[SupplierBanks.HeaderFor(n++)] = alt;
        return values;
    }

    /// <summary>The category for a new supplier: the one the document states, else the closest to its activity, else the default.</summary>
    private string? CategoryOf(AnalysisResult r) =>
        AnalysisRecords.CategoryFor(r.BusinessCategory.Length > 0 ? r.BusinessCategory : FirstSentence(r.Activity), _categories);

    /// <summary>The activity's first sentence (later ones may say what the supplier does NOT do).</summary>
    private static string FirstSentence(string t) => Regex.Split(t ?? "", @"(?<=[.;])\s+")[0];

    /// <summary>Nothing in the document says what the supplier does: the category is the default one (said in the form).</summary>
    private static bool CategoryIsDefault(AnalysisResult r) => r.BusinessCategory.Length == 0 && r.Activity.Length == 0;

    /// <summary>The bank paragraphs of a form's values: account 1 first, then 2, 3 ... (empty ones left out).</summary>
    private static List<string> DraftBanks(ReviewDraft d) =>
        d.Values.Where(kv => kv.Key.StartsWith(SupplierBanks.BaseHeader, StringComparison.OrdinalIgnoreCase) && kv.Value.Trim().Length > 0)
            .OrderBy(kv => SupplierBanks.ExtraNumber(kv.Key)).Select(kv => kv.Value.Trim()).ToList();

    /// <summary>Save in the form of a new supplier / blocked document; an error text keeps the form open.</summary>
    private string? SaveDraft(AnalysisItemViewModel item, ReviewDraft d)
    {
        var banks = DraftBanks(d);
        if (item.HasConflict)
        {
            if (banks.Count == 0) return Loc.T("Analysis.ConflictNoBank");
            static string Norm(string t) => string.Join("\n", (t ?? "").Replace("\r", "").Split('\n')
                .Select(l => string.Join(" ", l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).Where(l => l.Length > 0));
            var read = new[] { item.Result.Bank }.Concat(item.Result.AltBanks).Select(Norm).Where(t => t.Length > 0).ToList();
            if (banks.Select(Norm).SequenceEqual(read)) return Loc.T("Analysis.ConflictUnchanged");
            if (!Dialogs.Confirm(Loc.T("Analysis.ConflictConfirm"))) return "";
            var fresh = ResolveConflict(item, d.Name, banks);
            if (fresh != null && fresh.Match.Status == AnalysisStatus.NewSupplier && fresh.Match.Owner == null) fresh.Draft = d;
            return null;
        }
        if (FindParty(d.Name) is { } known) return Loc.F("Analysis.DraftNameTaken", d.Name, known.Id);
        item.Draft = d;
        item.SupplierName = d.Name;
        foreach (var other in ReviewItems.Where(x => x.Match.Owner == item.Match)) other.SupplierName = d.Name;
        ReviewNote = Loc.F("Analysis.DraftSaved", d.Name);
        return null;
    }

    private void OnReviewFormClosed(string? name)
    {
        IsReviewFormOpen = false;
        var item = _reviewFormItem;
        _reviewFormItem = null;
        var added = _reviewAccount;
        _reviewAccount = null;
        if (name == null || item == null) return;
        item.ClaudeDecided();                                // 0.40.0: saved = the user's decision on Claude's findings
        // 0.41.0: the look-alike account kept and saved = confirmed with the supplier; removed = stays blocked
        if (item.IsLookalikeOnly && added is int la && item.Match.Supplier is { } ls)
        {
            Refresh();
            if (_parties.FirstOrDefault(p => string.Equals(p.Id, ls.Id, StringComparison.OrdinalIgnoreCase)) is { } sp
                && sp.Banks.Any(b => b.Number == la && b.Text.Trim().Length > 0))
            {
                item.ClearConflict("account_lookalike");
                item.UseSavedAccount(sp, la);
            }
            RecountReview();
            return;
        }
        // a known supplier edited: its new name on the rows of the review
        if (item.Draft == null && !item.HasConflict && item.Match.Supplier is { } sup && ReviewItems.Contains(item))
        {
            Refresh();
            foreach (var x in ReviewItems.Where(x => x.Match.Supplier?.Id == sup.Id)) x.SupplierName = name;
            if (ReviewForm.LastStatus.Length > 0) ReviewNote = ReviewForm.LastStatus;
            // its new account was checked and saved there: this invoice uses that account (kept empty / removed: the default)
            if (added is int n && item.Match.Status == AnalysisStatus.NewAccount
                && _parties.FirstOrDefault(p => string.Equals(p.Id, sup.Id, StringComparison.OrdinalIgnoreCase)) is { } saved)
                item.UseSavedAccount(saved, saved.Banks.Any(b => b.Number == n && b.Text.Trim().Length > 0) ? n : null);
            // 0.38.0: the saved account's new / changed data decided (kept, replaced, or both): the invoice uses the kept account
            else if (added != null && item.BankCompare != null
                && _parties.FirstOrDefault(p => string.Equals(p.Id, sup.Id, StringComparison.OrdinalIgnoreCase)) is { } saved2)
            {
                int? keep = ReviewForm.ResolvedAccount;
                item.UseSavedAccount(saved2, keep is int k && saved2.Banks.Any(b => b.Number == k && b.Text.Trim().Length > 0) ? k : item.CompareBank);
            }
        }
    }

    /// <summary>
    /// The conflict window's Save (on the user's responsibility, after checking with the supplier): the document is matched
    /// again with the name and bank accounts entered, and leaves the blocked state.
    /// </summary>
    internal AnalysisItemViewModel? ResolveConflict(AnalysisItemViewModel item, string name, IReadOnlyList<string> banks)
    {
        int index = ReviewItems.IndexOf(item);
        if (index < 0) return null;
        Refresh();
        var result = item.Result.Verified(item.FilePath, name, banks);
        var match = AnalysisMatcher.Match([result], _parties)[0];
        var fresh = new AnalysisItemViewModel(this, match, item.No) { MovedTo = item.MovedTo };
        fresh.SetInclude(fresh.IsReady);
        ReviewItems[index] = fresh;
        RecountReview();
        return fresh;
    }

    /// <summary>
    /// Package: the document is moved (not copied) to the Desktop folder "Rejected files", keeping its name
    /// ("5000.pdf"; "5000 (2).pdf" when that name is taken there). Returns where it went.
    /// </summary>
    internal string PackageFile(AnalysisItemViewModel item)
    {
        var source = item.FilePath;
        if (!File.Exists(source)) throw new FileNotFoundException(Loc.F("Analysis.PackageMissing", Path.GetFileName(source)));
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), RejectedFolder);
        Directory.CreateDirectory(folder);
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
            return source;   // already there
        var dest = BankAccountPdf.FreePath(folder, Path.GetFileName(source));
        File.Move(source, dest);
        item.MovedTo = dest;
        return dest;
    }

    [ObservableProperty] private string _reviewNote = "";

    /// <summary>
    /// Right-click › Package All: every selected document (blocked, "needs a look" or normal) moved to "Rejected files"
    /// in one go; documents already moved are skipped. The rows stay in the review.
    /// </summary>
    public void PackageMany(IReadOnlyList<AnalysisItemViewModel> items)
    {
        int moved = 0;
        var failed = new List<string>();
        foreach (var i in items.Where(i => !i.IsMoved).Distinct())
        {
            try { PackageFile(i); moved++; }
            catch (Exception ex) { failed.Add(i.FileName + " — " + ex.Message); }
        }
        ReviewNote = moved > 0 ? Loc.F("Analysis.PackagedMany", moved, RejectedFolder) : "";
        ReviewError = failed.Count > 0 ? Loc.F("Analysis.PackageFailed", string.Join("; ", failed)) : "";
    }

    private string? _engineVersion;

    /// <summary>
    /// Arrow / right-click › Export as text: what the analysis read from each document, one "&lt;name&gt;.txt" per
    /// document on the Desktop (an existing file is never replaced: " (2)").
    /// </summary>
    public async Task<string?> ExportTextAsync(IReadOnlyList<AnalysisItemViewModel> items)
    {
        if (items.Count == 0) return null;
        if (_engineVersion == null)
        {
            try { _engineVersion = await AnalysisRunner.TestAsync(Main.Settings.AnalysisEngineFolder); }
            catch { _engineVersion = "SMART_EXTRACT"; }
        }
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var written = new List<string>();
        var failed = new List<string>();
        foreach (var i in items.Distinct())
        {
            try { written.Add(Path.GetFileName(BatchStudio.Core.Analysis.AnalysisText.Export(i.Result, _engineVersion, desktop, i.ReviewLines(), i.ClaudeLines(), i.FinalLines()))); }
            catch (Exception ex) { failed.Add(i.FileName + " — " + ex.Message); }
        }
        ReviewNote = written.Count == 1 ? Loc.F("Analysis.TextSaved", written[0]) : written.Count > 1 ? Loc.F("Analysis.TextsSaved", written.Count) : "";
        ReviewError = failed.Count > 0 ? Loc.F("Analysis.TextFailed", string.Join("; ", failed)) : "";
        return ReviewError.Length > 0 ? ReviewError : ReviewNote;
    }

    /// <summary>The Desktop folder Package moves blocked documents to (one folder for every kind of conflict).</summary>
    public const string RejectedFolder = "Rejected files";
    [ObservableProperty] private string _analysisText = "";
    [ObservableProperty] private double _analysisProgress;
    [ObservableProperty] private string _reviewSummary = "";
    [ObservableProperty] private string _reviewError = "";
    private CancellationTokenSource? _analysisCts;
    private string? _lastDocumentsFolder;

    /// <summary>Header button: pick the folder of documents, run the engine, then show the review.</summary>
    [RelayCommand]
    private async Task AnalyseAsync()
    {
        if (IsBusy || IsAnalysing || !IsSuppliers) return;
        Status = Summary = "";
        _engineVersion = null;                       // the engine may have been updated / renamed: read its version again
        var engine = Main.Settings.AnalysisEngineFolder;
        if (string.IsNullOrWhiteSpace(engine) || !AnalysisRunner.HasScript(engine))
        {
            // first use: look for the engine near the database before sending the user to Settings
            if (AnalysisRunner.Detect(Main.Root) is { } found)
            {
                Main.Settings.AnalysisEngineFolder = engine = found;
                Main.SaveSettings();
            }
            else { Dialogs.Error(Loc.T("Analysis.NoEngine")); return; }
        }
        if (AnalysisRunner.PythonFor(engine) == null) { Dialogs.Error(Loc.T("Analysis.ErrPython")); return; }

        // the folder picker opens on the Desktop (where the documents are usually saved)
        var documents = Dialogs.PickFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        if (documents == null) return;
        _lastDocumentsFolder = documents;
        int free = Rows.Count(r => r.IsEmpty && !r.IsArchived);
        if (free == 0) { Status = Loc.T("Analysis.NoFreeRows"); return; }

        IsAnalysing = true;
        AnalysisProgress = 0;
        AnalysisText = Loc.F("Analysis.Reading", Path.GetFileName(documents));
        _analysisCts = new CancellationTokenSource();
        var ui = Application.Current?.Dispatcher;
        try
        {
            var results = await Task.Run(() => AnalysisRunner.RunAsync(engine!, documents, null,
                (done, total, name) => ui?.Invoke(() =>
                {
                    AnalysisProgress = 100.0 * done / Math.Max(1, total);
                    AnalysisText = Loc.F("Analysis.Progress", done, total, name);
                }), _analysisCts.Token));
            if (results.Count == 0) { Status = Loc.T("Analysis.NoDocuments"); return; }
            ShowReview(results);
            _ = ReviewWithClaudeAsync();
        }
        catch (OperationCanceledException) { Status = Loc.T("Analysis.Cancelled"); }
        catch (Exception ex) { Dialogs.Error(Loc.F("Analysis.Failed", ex.Message)); }
        finally
        {
            IsAnalysing = false;
            _analysisCts?.Dispose();
            _analysisCts = null;
        }
    }

    [RelayCommand]
    private void CancelAnalysis() => _analysisCts?.Cancel();

    // ------------------------------------------------------------------ 0.38.0: a document of a known supplier against its saved data
    /// <summary>Headers of the plain details a document may add to a known supplier, only where the saved field is empty.</summary>
    private static readonly Regex InfoHeader = new(@"(?i)address|chinese|native|local\s*name|contact|phone|\btel\b|e-?mail|activit");

    /// <summary>
    /// Known supplier and account: the document's bank lines against the saved account (new lines / changed values hold
    /// the row for the form), the intermediary SWIFT against the saved one, and the empty plain fields it can fill.
    /// </summary>
    private void PrepareEnrichment(AnalysisItemViewModel it, AnalysisResult? read = null)
    {
        var doc = read ?? it.Result;   // 0.56.0 (B7): after Claude's review, what Claude read in the document
        try
        {
            if (it.HasConflict || it.Match.Status != AnalysisStatus.Matched || it.Match.Supplier is not { Id.Length: > 0 } sup) return;
            var page = Main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == "suppliers");
            if (page?.RecordValues(sup.Id) is not { } values) return;
            var headers = page.Headers;
            var accounts = SupplierBanks.Accounts(headers, values).Where(b => b.Text.Trim().Length > 0).ToList();
            var acc = it.Match.BankNumber is int bn ? accounts.FirstOrDefault(a => a.Number == bn)
                : accounts.FirstOrDefault(a => it.Result.AccountIds.Any(x => AnalysisMatcher.AccountIdsIn(a.Text).Any(k => AnalysisMatcher.SameAccount(x, k))))
                  ?? accounts.FirstOrDefault();
            var record = string.Join("\n", values.Where((v, i) => i < headers.Count && !SupplierBanks.IsBankHeader(headers, i)));
            BankComparison? cmp = null;
            bool interOk = false;
            if (acc != null && doc.Bank.Trim().Length > 0)
            {
                cmp = SupplierEnrichment.Compare(acc.Text, doc.Bank, record);
                var savedInter = SupplierEnrichment.IntermediarySwift(acc.Text);
                var docInter = SupplierEnrichment.IntermediarySwift(doc.Bank);
                interOk = savedInter != null && docInter != null && savedInter[..8] == docInter[..8];
            }
            // plain details for the empty fields
            var info = new List<(string, string)>();
            var fresh = AnalysisRecords.NewSupplier(headers, "", doc, sup.Name, null, null);
            for (int c = 1; c < headers.Count && c < values.Length && c < fresh.Length; c++)
                if (!SupplierBanks.IsBankHeader(headers, c) && InfoHeader.IsMatch(headers[c]) && values[c].Trim().Length == 0 && fresh[c].Trim().Length > 0)
                    info.Add((headers[c], fresh[c].Trim()));
            it.SetEnrichment(cmp, acc?.Number, acc?.Text ?? "", interOk, info, record);
        }
        catch { }
    }

    // ------------------------------------------------------------------ 0.37.0: Claude's review after the engine
    private CancellationTokenSource? _claudeCts;
    /// <summary>"Claude is reviewing 2 / 5 ..." under the review summary.</summary>
    [ObservableProperty] private string _claudeStatus = "";

    /// <summary>
    /// Claude reads the documents that need a look (new suppliers, remarks, unticked) one after the other, in the background:
    /// the review can be used meanwhile. Differences are shown on the row and in the supplier's form; banking ones keep the
    /// row unticked; each disagreement is kept in the engine folder's REVIEWS. Claude never changes a value by itself.
    /// </summary>
    /// <summary>0.45.0: right-click › Review with Claude: the chosen rows only, reviewed and researched online even when
    /// the supplier is known and all its bank lines are saved (the speed rule skips those).</summary>
    public async Task ReviewSelectedWithClaudeAsync(IReadOnlyList<AnalysisItemViewModel> items)
    {
        var list = items.Distinct().Where(i => ReviewItems.Contains(i) && !i.Reviewing).ToList();
        if (list.Count == 0) return;
        if (_claudeCts != null) { ClaudeStatus = Loc.T("Claude.Busy"); return; }
        await ReviewWithClaudeAsync(list);
    }

    private async Task ReviewWithClaudeAsync(IReadOnlyList<AnalysisItemViewModel>? only = null)
    {
        if (!Main.Settings.ClaudeReview && only == null) return;
        var todo = only?.ToList() ?? ReviewItems.Where(i => i.NeedsClaude).ToList();
        if (todo.Count == 0) return;
        var claude = ClaudeReviewer.Find();
        if (claude == null) { ClaudeStatus = Loc.T("Claude.NotInstalled"); return; }
        _claudeCts?.Cancel();
        var cts = _claudeCts = new CancellationTokenSource();
        var engineFolder = Main.Settings.AnalysisEngineFolder;
        int started = 0, done = 0, diffs = 0, failed = 0, ok = 0;
        string? stop = null;
        foreach (var i in todo) i.Reviewing = true;
        try
        {
            // 0.56.0 (N20): up to 3 documents at once (the same use of the account, in less time)
            using var gate = new SemaphoreSlim(3);
            async Task One(AnalysisItemViewModel i)
            {
                await gate.WaitAsync(cts.Token);
                try
                {
                    if (cts.IsCancellationRequested || stop != null || !ReviewItems.Contains(i)) { i.Reviewing = false; return; }
                    started++;
                    bool research = Main.Settings.ClaudeResearch && (i.IsNewSupplier || only != null) && !i.IsTestDocument;
                    ClaudeStatus = Loc.F(research ? "Claude.ProgressResearch" : "Claude.Progress", Math.Min(started, todo.Count), todo.Count);
                    i.ClaudeStarted(research);
                    var res = await ClaudeReviewer.ReviewAsync(claude, i.Result, i.FilePath, cts.Token, research,
                        research ? _categories.Select(c => c.Text).ToList() : null, research ? SavedLeads(i) : null);
                    done++;
                    i.Reviewing = false;
                    i.ClaudeEnded(res.Ok);
                    i.Review = res;
                    if (res.Ok) ok++;
                    if (res.Ok && res.Findings.Count > 0) diffs++;
                    if (!res.Ok) failed++;
                    // 0.56.0 (B7): a known account is checked again with what Claude read in the document
                    if (res.Ok && i.Match.Status == AnalysisStatus.Matched && !i.HasConflict)
                    {
                        var f = ClaudeFinal.From(i.Result, res);
                        bool Junk(string field) => res.Findings.Any(x => x.Kind == "junk" && x.Document.Trim().Length == 0
                                                                         && string.Equals(x.Field, field, StringComparison.OrdinalIgnoreCase));
                        // 0.59.0 (B12): what Claude found ONLINE reaches a known supplier only by its Update button,
                        // never by Approve all - the empty fields are filled from the document alone
                        string Online(string field) => res.Research.FirstOrDefault(r => r.Field == field)?.Value ?? "";
                        string addr = Junk("company_address") ? "" : f.Address;
                        if (Online("address").Length > 0 && addr.Contains(Online("address"), StringComparison.OrdinalIgnoreCase)) addr = i.Result.Address;
                        string contact = Junk("contact") ? "" : f.Contact;
                        if (Online("contact").Length > 0 && contact.Contains(Online("contact"), StringComparison.OrdinalIgnoreCase)) contact = i.Result.Contact;
                        PrepareEnrichment(i, i.Result.WithClaude(f.Bank, addr, contact));   // 0.56.0 (B6): never fills with junk
                    }
                    if (IsReviewFormOpen && _reviewFormItem == i) ReviewForm.SetClaudeReview(res, i.IsCovered);
                    await Task.Run(() => ClaudeReviewer.Keep(engineFolder, i.Result, res));
                    // signed out / usage limit / no internet: the next documents would fail the same way
                    if (!res.Ok && res.Error is not ("file type" or "timeout" or "no answer" or "unreadable answer") && ok == 0)
                    {
                        stop = res.Error ?? "";
                        cts.Cancel();
                    }
                }
                finally { gate.Release(); }
            }
            try { await Task.WhenAll(todo.Select(One)); }
            catch (OperationCanceledException) when (stop != null) { }
            if (stop != null)
            {
                ClaudeStatus = Loc.F("Claude.Unavailable", ShortError(stop));
                return;
            }
            // 0.57.0 (B9): every row Claude has reviewed, not only this batch
            var reviewed = ReviewItems.Where(x => x.Review is { Ok: true }).ToList();
            ClaudeStatus = Loc.F("Claude.Done", reviewed.Count, reviewed.Count(x => x.Review!.Findings.Count > 0))
                           + (failed > 0 ? "  ·  " + Loc.F("Claude.DoneFailed", failed) : "");
        }
        catch (OperationCanceledException) { ClaudeStatus = ""; }
        finally
        {
            foreach (var i in todo) i.Reviewing = false;
            if (_claudeCts == cts) _claudeCts = null;
            cts.Dispose();
            RecountReview();
        }
    }

    private static string ShortError(string? e)
    {
        var line = (e ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    /// <summary>"TEST 2" before "TEST 10": file names in natural order.</summary>
    private static string SortKey(AnalysisResult r) =>
        Regex.Replace(r.FileName.Length > 0 ? r.FileName : Path.GetFileName(r.File), @"\d+", m => m.Value.PadLeft(12, '0')).ToUpperInvariant();

    private void ShowReview(List<AnalysisResult> results)
    {
        Refresh();
        var ordered = results.OrderBy(SortKey, StringComparer.Ordinal).ToList();
        var matches = AnalysisMatcher.Match(ordered, _parties);
        ReviewItems.Clear();
        int no = 1;
        foreach (var m in matches) ReviewItems.Add(new AnalysisItemViewModel(this, m, no++));
        foreach (var it in ReviewItems) PrepareEnrichment(it);
        ReviewError = "";
        RecountReview();
        ReviewHidden = false;
        IsReviewing = true;
    }

    /// <summary>Header tick: all ready documents chosen (true), none (false), some (null).</summary>
    public bool? AllChosen
    {
        get
        {
            var ready = ReviewItems.Where(i => i.IsReady).ToList();
            if (ready.Count == 0 || ready.All(i => !i.Include)) return false;
            return ready.All(i => i.Include) ? true : null;
        }
        set
        {
            bool on = value == true;
            _bulk = true;
            foreach (var i in ReviewItems.Where(i => i.IsReady)) i.Include = on;
            _bulk = false;
            RecountReview();
        }
    }

    private bool _bulk;

    public void RecountReview()
    {
        if (_bulk) return;
        OnPropertyChanged(nameof(AllChosen));
        int matched = ReviewItems.Count(i => !i.HasConflict && i.Match.Status == AnalysisStatus.Matched);
        int acct = ReviewItems.Count(i => !i.HasConflict && (i.Match.Status == AnalysisStatus.NewAccount || i.Match.OtherAccount));
        int fresh = ReviewItems.Count(i => i.IsNewSupplier);
        OnPropertyChanged(nameof(RestoreText));
        int blocked = ReviewItems.Count(i => i.HasConflict);
        int attention = ReviewItems.Count(i => !i.IsReady && !i.HasConflict);
        int chosen = ReviewItems.Count(i => i.Include && i.IsReady);
        decimal total = ReviewItems.Where(i => i.Include && i.IsReady).Sum(i => i.Amount ?? 0);
        ReviewSummary = Loc.F("Analysis.Summary", ReviewItems.Count, matched, acct, fresh, attention, chosen,
            total.ToString("N2", CultureInfo.InvariantCulture))
            + (blocked > 0 ? "  ·  " + Loc.F("Analysis.SummaryBlocked", blocked) : "");
    }

    /// <summary>Screenshot smoke test: the review with one document of each kind.</summary>
    /// <summary>Screenshots: the conflict window of the sample's blocked document.</summary>
    public void OpenSampleConflict()
    {
        if (ReviewItems.FirstOrDefault(i => i.HasConflict) is { } blocked) OpenSupplier(blocked);
    }

    /// <summary>Screenshots: the supplier form of the sample's first new supplier (filled from its document).</summary>
    public void OpenSampleNewSupplier()
    {
        if (ReviewItems.FirstOrDefault(i => i.IsNewSupplier) is { } fresh) OpenSupplier(fresh);
    }

    public void ShowSampleReview()
    {
        Refresh();
        AnalysisResult Doc(string file, string name, string acc, string swift, decimal? amount, params string[] notes) => new()
        {
            File = @"C:\Docs\" + file, FileName = file, Amount = amount, Ok = name.Length > 0, CompanyName = name,
            Bank = name.Length == 0 ? "" : $"Beneficiary Name: {name}\nAccount Number: {acc}\nSWIFT CODE: {swift}",
            Ids = new(StringComparer.OrdinalIgnoreCase) { ["account"] = [acc], ["swift"] = [swift] }, Notes = [.. notes],
        };
        var known = _parties.FirstOrDefault();
        var knownAcc = known?.Banks.SelectMany(b => AnalysisMatcher.AccountIdsIn(b.Text)).FirstOrDefault() ?? "1234567890";
        ShowReview(
        [
            Doc("30,000.pdf", known?.Name ?? "DEMO SUPPLIER", knownAcc, "DEMOCNSH", 30000m),
            Doc("12,500.jpeg", known?.Name ?? "DEMO SUPPLIER", "62220000999911", "DEMOCNSH", 12500m),
            new AnalysisResult
            {
                File = @"C:\Docs\48,000.png", FileName = "48,000.png", Amount = 48000m, Ok = true,
                CompanyName = "YI WU SHI FENG IMPORT AND EXPORT CO., LIMITED", LocalName = "义乌市宏进出口有限公司",
                Address = "Room 1206, Block B, 66 Chouzhou North Road, Yiwu, Zhejiang, China", Contact = "Tel: 0086-579-00000000 · Email: sales@yiwufeng.com",
                Activity = "Industrial fasteners and maintenance components",
                Bank = "Beneficiary Name: YI WU SHI FENG IMPORT AND EXPORT CO., LIMITED\nBeneficiary Bank: ZHEJIANG TAILONG COMMERCIAL BANK\nAccount Number: NRA99505535358555891509\nSWIFT CODE: ZJTLCNBHXXX\nCurrency: USD",
                Ids = new(StringComparer.OrdinalIgnoreCase) { ["account"] = ["NRA99505535358555891509"], ["swift"] = ["ZJTLCNBHXXX"] },
            },
            Doc("7,250.docx", "YI WU SHI FENG IMPORT AND EXPORT CO., LIMITED", "NRA99505535358555891509", "ZJTLCNBHXXX", 7250m),
            Doc("TEST 36.jpeg", "ORION STAR EXPORTS LLP", "3383757556", "KKBKINBBXXX", null, "name_from_signature"),
            Doc("scan.pdf", "", "", "", 9000m),
            Doc("90,000.pdf", "ORBITAL MACHINE PARTS TRADING LIMITED", "55563751544820", "EHCBHKH0XXX", 90000m, "test_document"),
            new AnalysisResult
            {
                File = @"C:\Docs\18,750.pdf", FileName = "18,750.pdf", Amount = 18750m, Ok = true, CompanyName = "VANTAGE PRECISION INDUSTRIES LIMITED",
                Notes = ["conflicting_instructions"], Conflicts = [new("conflicting_instructions", "HKEUR50187742 / HKUSD50187743")],
            },
        ]);
    }

    [RelayCommand]
    private void CloseReview()
    {
        _claudeCts?.Cancel();
        ClaudeStatus = "";
        ReviewNote = "";
        IsReviewing = false;
        ReviewHidden = false;
        if (IsReviewFormOpen) ReviewForm.CancelCommand.Execute(null);
        ReviewItems.Clear();
        OnPropertyChanged(nameof(RestoreText));
    }

    /// <summary>
    /// "Approve all": new suppliers and new accounts are saved to the Suppliers sheet (one save), then every chosen
    /// document goes on a free row with its supplier, amount and account. Generate does the rest.
    /// </summary>
    [RelayCommand]
    private async Task ApproveAllAsync()
    {
        if (IsBusy) return;
        ReviewError = "";
        var chosen = ReviewItems.Where(i => i.Include && i.IsReady).ToList();
        if (chosen.Count == 0) { ReviewError = Loc.T("Analysis.NothingChosen"); return; }
        var freeRows = Rows.Where(r => r.IsEmpty && !r.IsArchived).ToList();
        if (freeRows.Count == 0) { ReviewError = Loc.T("Analysis.NoFreeRows"); return; }
        // more documents than free rows: the first ones (review order) go on the rows, the rest is listed afterwards
        var leftOut = chosen.Skip(freeRows.Count).ToList();
        if (leftOut.Count > 0) chosen = chosen.Take(freeRows.Count).ToList();
        var page = Main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == "suppliers");
        if (page == null) { ReviewError = "Suppliers sheet not found."; return; }

        IsBusy = true;
        try
        {
            var category = AnalysisRecords.CategoryText(_categories);
            var template = TemplateNames.FirstOrDefault(t => string.Equals(t, "INVOICE", StringComparison.OrdinalIgnoreCase)) ?? TemplateNames.FirstOrDefault();
            // the record each document goes to (supplier ID) and its account number
            var target = new Dictionary<AnalysisItemViewModel, (string Name, string? Id, int? Bank)>();
            var created = new Dictionary<AnalysisMatch, (string Id, string Name)>();      // owner match → new record
            var addedAccounts = new Dictionary<(string Id, string Account), int>();         // account written in this approval
            int newSuppliers = 0, newAccounts = 0;
            var themes = new List<(ReviewDraft Draft, string Name)>();       // themes picked in the forms, written once saved

            string? AccountKey(AnalysisItemViewModel i) => i.Result.AccountIds.FirstOrDefault();

            // a banking paragraph as the next free "Banking Details N" of a record (once per account)
            // 0.61.0 (B17): the paragraph and account Claude corrected from the document, when there is one
            int? AddAccount(string id, AnalysisItemViewModel i)
            {
                var bank = i.ClaudeFinal?.Bank is { Length: > 0 } cb ? cb : i.Result.Bank;
                var ids = AnalysisMatcher.AccountIdsIn(bank).ToList();
                return AddBank(id, bank, ids.Count > 0 ? ids : i.Result.AccountIds.ToList());
            }

            // a banking paragraph as the next free "Banking Details N" of a record (once per account)
            int? AddBank(string id, string bankText, List<string> accountIds)
            {
                var key = accountIds.FirstOrDefault() ?? bankText;
                if (addedAccounts.TryGetValue((id, key), out var existing)) return existing;
                var values = page.RecordValues(id);
                if (values == null) return null;
                // already one of its accounts (written earlier in this approval or before)
                foreach (var b in SupplierBanks.Accounts(page.Headers, values).Where(b => b.Text.Trim().Length > 0))
                    if (accountIds.Any(a => AnalysisMatcher.AccountIdsIn(b.Text).Any(k => AnalysisMatcher.SameAccount(a, k))))
                        return addedAccounts[(id, key)] = b.Number;
                int n = AnalysisRecords.FreeBankNumber(page.Headers, values);
                if (n < 1) return null;
                page.EnsureColumn(SupplierBanks.HeaderFor(n));
                values = page.RecordValues(id)!;
                int col = page.Headers.FindIndex(h => string.Equals(h, SupplierBanks.HeaderFor(n), StringComparison.OrdinalIgnoreCase));
                if (col < 0) col = SupplierBanks.BaseColumn(page.Headers);
                values[col] = bankText;
                page.UpdateRecord(id, values);
                newAccounts++;
                return addedAccounts[(id, key)] = n;
            }

            // 0.38.0: a known supplier's empty plain fields (address, Chinese name, contact, activities) from its document;
            // a saved value is never replaced, and every addition is logged
            void FillEmpty(string id, string name, AnalysisItemViewModel i)
            {
                if (i.InfoToAdd.Count == 0 || page.RecordValues(id) is not { } values) return;
                bool changed = false;
                foreach (var (h, v) in i.InfoToAdd)
                {
                    int col = page.Headers.FindIndex(x => string.Equals(x, h, StringComparison.OrdinalIgnoreCase));
                    if (col < 0 || col >= values.Length || values[col].Trim().Length > 0) continue;
                    values[col] = v;
                    changed = true;
                    if (Main.Root is { } root) SupplierChangeLog.Write(root, id, name, h, "", v, "Approve all - " + i.FileName);
                }
                if (changed) page.UpdateRecord(id, values);
            }

            (string Id, string Name)? Create(AnalysisItemViewModel i)
            {
                var name = i.SupplierName.Trim();
                // a supplier of that name already exists (name edited in the review): it is used instead
                if (FindParty(name) is { } known) return (known.Id, known.Name);
                // already added by an earlier Approve whose save had not finished (no second copy)
                if (page.SameNameId(name) is { Length: > 0 } pendingId)
                    return (pendingId, page.RecordValues(pendingId) is { } rv && rv.Length > 1 ? rv[1] : name);
                var id = page.NextId();
                if (i.Draft is { } d)
                {
                    // checked in the form: its values as they are (bank accounts 2, 3 ... get their columns)
                    foreach (var (h, v) in d.Values)
                        if (v.Trim().Length > 0 && (SupplierBanks.ExtraNumber(h) > 0 || PartyFormViewModel.IsStatusHeader(h))) page.EnsureColumn(h);
                    var headers = page.Headers;
                    var values = new string[headers.Count];
                    for (int c = 0; c < values.Length; c++) values[c] = d.Values.TryGetValue(headers[c], out var v) ? v : "";
                    values[0] = id;
                    values[PartyFormViewModel.NameColumn(headers)] = name;
                    page.AddRecord(values);
                    if (d.Theme != null) themes.Add((d, name));
                }
                else
                    page.AddRecord(AnalysisRecords.NewSupplier(page.Headers, id, i.Result, name,
                        CategoryOf(i.Result) ?? category, template));
                newSuppliers++;
                return (id, name);
            }

            foreach (var i in chosen)
            {
                var m = i.Match;
                switch (m.Status)
                {
                    case AnalysisStatus.Matched:
                        target[i] = (m.Supplier!.Name, m.Supplier.Id, m.BankNumber);
                        FillEmpty(m.Supplier.Id, m.Supplier.Name, i);
                        break;
                    case AnalysisStatus.NewAccount:
                        target[i] = (m.Supplier!.Name, m.Supplier.Id, AddAccount(m.Supplier.Id, i));
                        break;
                    case AnalysisStatus.NewSupplier:
                    {
                        // the group of documents of one new supplier: the first approved one adds it
                        var owner = m.Owner ?? m;
                        if (!created.TryGetValue(owner, out var rec))
                        {
                            var ownerItem = ReviewItems.FirstOrDefault(x => x.Match == owner && x.Include && x.IsReady) ?? i;
                            if (Create(ownerItem) is not { } made) continue;
                            rec = created[owner] = made;
                            // the creating document's account is account 1
                            addedAccounts[(rec.Id, AccountKey(ownerItem) ?? ownerItem.Result.Bank)] = 1;
                        }
                        int? bank = m.Owner != null && m.OtherAccount ? AddAccount(rec.Id, i) : null;
                        target[i] = (rec.Name, rec.Id, bank);
                        break;
                    }
                }
            }

            // the document's other active accounts (USD + EUR ...): saved as further accounts of the supplier, never instead of it
            foreach (var (i, t) in target)
                if (t.Id is { } sid)
                    foreach (var alt in i.Result.AltBanks)
                        AddBank(sid, alt, AnalysisMatcher.AccountIdsIn(alt).ToList());

            // the theme colours picked in the forms go into the same workbook save as the suppliers (one Excel round)
            var timing = System.Diagnostics.Stopwatch.StartNew();
            var steps = new List<string>();
            var inSave = new List<(ReviewDraft Draft, string Name)>();
            foreach (var (d, n) in themes)
                if (d.Theme?.PickedColor() is int rgb && BatchStudio.Core.Workbook.ThemeMemory.Supports(d.Template))
                {
                    var (sup, tpl, col) = (n, d.Template, rgb);
                    page.Session.PendingEdits.Add(ed => BatchStudio.Core.Workbook.ThemeMemory.Assign(ed, sup, tpl, col));
                    inSave.Add((d, n));
                }
            var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            clock.Tick += (_, _) =>
            {
                if (!IsBusy) { clock.Stop(); return; }     // ended (also by an error): never writes over its message
                ReviewError = Loc.F("Analysis.SavingSeconds", (int)timing.Elapsed.TotalSeconds);
            };
            if (newSuppliers > 0 || newAccounts > 0 || page.IsDirty || inSave.Count > 0)
            {
                if (inSave.Count > 0 && !page.IsDirty) page.ForceSave();
                // the Suppliers sheet must be saved before the rows use the new suppliers / accounts.
                // A save already running (auto-save) or Excel busy: wait for it, then save again (up to ~90 s).
                ReviewError = Loc.F("Analysis.SavingSeconds", 0);
                clock.Start();
                var until = DateTime.Now.AddSeconds(90);
                while (true)
                {
                    if (!page.IsSaving) await page.SaveAsync();
                    if (!page.IsDirty) break;
                    if (page.Status.StartsWith(Loc.T("Status.Error"), StringComparison.Ordinal) || page.Status == Loc.T("Validate.MissingId"))
                    {
                        clock.Stop();
                        page.Session.PendingEdits.Clear();
                        ReviewError = page.Status;
                        return;
                    }
                    if (DateTime.Now > until)
                    {
                        clock.Stop();
                        page.Session.PendingEdits.Clear();
                        ReviewError = Loc.F("Analysis.NotSaved", page.Status);
                        return;
                    }
                    await Task.Delay(700);
                }
                clock.Stop();
                ReviewError = "";
                steps.Add($"save suppliers{(inSave.Count > 0 ? " + " + inSave.Count + " theme(s)" : "")}: {timing.Elapsed.TotalSeconds:0.0}s");
            }
            foreach (var (d, n) in inSave) d.Theme!.MarkSaved(n, d.Template);
            foreach (var (d, n) in themes.Where(t => !inSave.Contains(t)))
                try { await d.Theme!.FlushAsync(n, d.Template); } catch { }
            var t0 = timing.Elapsed;
            Refresh();
            steps.Add($"refresh: {(timing.Elapsed - t0).TotalSeconds:0.0}s");
            ApproveTiming.Write(chosen.Count, newSuppliers, newAccounts, steps, timing.Elapsed);

            int k = 0;
            foreach (var i in chosen)
            {
                if (!target.TryGetValue(i, out var t)) continue;
                var row = freeRows[k++];
                row.PartyName = t.Name;
                row.BankNumber = t.Bank;
                row.SourceFile = i.FilePath;
                row.AmountText = NewInvoiceViewModel.FormatMoney(i.Amount!.Value);
                row.Status = i.FileName;
                row.State = "";
            }
            Recount();
            // only the documents put on rows leave the review; the rest (blocked, not ticked, no free row) stay in it
            foreach (var i in chosen.Where(target.ContainsKey).Take(k).ToList()) ReviewItems.Remove(i);
            if (ReviewItems.Count == 0) CloseReview();
            else RecountReview();
            Status = Loc.F("Analysis.Applied", k, newSuppliers, newAccounts);
            if (leftOut.Count > 0)
                Dialogs.Info(Loc.F("Analysis.LeftOut", leftOut.Count, k) + "\n\n" + string.Join("\n", leftOut.Select(i => "•  " + i.FileName)));
        }
        catch (Exception ex) { ReviewError = $"{Loc.T("Status.Error")}: {ex.Message}"; }
        finally { IsBusy = false; }
    }
}
