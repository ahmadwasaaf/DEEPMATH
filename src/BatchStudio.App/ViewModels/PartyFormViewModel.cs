using System.Collections.ObjectModel;
using BatchStudio.App.Services;
using BatchStudio.Core.Invoices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BatchStudio.App.ViewModels;

/// <summary>
/// The "new supplier / client" form (New Invoice "+", Mass Invoice "+"): the sheet's columns, the supplier's bank accounts
/// and theme. Saving adds the record to the Suppliers / Clients sheet (and the theme to CLIENT THEME MEMORY).
/// </summary>
public sealed partial class PartyFormViewModel(MainViewModel main) : ObservableObject
{
    public ObservableCollection<object> Fields { get; } = [];
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isOpen;
    public bool IsClients { get; private set; }

    /// <summary>The name typed is already saved (this record's ID): Save offers to update that record instead.</summary>
    [ObservableProperty] private string _existingId = "";
    public bool HasExisting => ExistingId.Length > 0;
    public string UpdateExistingText => Loc.F("Party.UpdateExisting", ExistingId);
    partial void OnExistingIdChanged(string value) { OnPropertyChanged(nameof(HasExisting)); OnPropertyChanged(nameof(UpdateExistingText)); }

    /// <summary>Error for a name already saved: the message and the "Update SUP-004 with these details" button.</summary>
    private void NameTaken(DataSetViewModel page, string name, string? exceptId)
    {
        var id = page.SameNameId(name, exceptId)
                 ?? (IsClients ? InvoiceService.Clients(page.Session.Current) : InvoiceService.Suppliers(page.Session.Current))
                    .Where(p => !string.Equals(p.Id, exceptId, StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault(p => string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))?.Id ?? "";
        ExistingId = id == "?" ? "" : id;
        Error = ExistingId.Length > 0 ? Loc.F("Party.ExistsUpdate", name, ExistingId) : Loc.F("Inv.PartyExists", name);
    }

    /// <summary>The form's values in the sheet's column order (new bank columns added when needed).</summary>
    private string[] FormValues(DataSetViewModel page)
    {
        foreach (var (header, value) in _bankValues)
            if (value.Trim().Length > 0 || SupplierBanks.IsDefaultHeader(header)) page.EnsureColumn(header);
        var headers = page.Headers;
        var values = new string[headers.Count];
        for (int i = 0; i < values.Length; i++) values[i] = i < _original.Length ? _original[i] ?? "" : "";
        foreach (var f in Fields.OfType<NewFieldViewModel>()) if (f.Index >= 0 && f.Index < values.Length) values[f.Index] = Clean(f.Value);
        for (int i = 0; i < values.Length; i++)
            if (_bankValues.TryGetValue(headers[i], out var bank)) values[i] = Clean(bank);
        return values;
    }

    /// <summary>
    /// "Update SUP-004 with these details": a side-by-side review of what differs (the saved values chosen by default);
    /// only what the user picks changes, a new bank paragraph is added as another account. Theme, ID and name never change.
    /// Editing a second copy: the two become one (the lower ID stays).
    /// </summary>
    [RelayCommand]
    private async Task UpdateExistingAsync()
    {
        var page = Page;
        if (page == null || IsBusy || ExistingId.Length == 0) return;
        var other = ExistingId;
        string keepId = other, dropId = "";
        if (_editId != null && !string.Equals(_editId, other, StringComparison.OrdinalIgnoreCase))
        {
            static int Num(string id) => int.TryParse(new string(id.Where(char.IsDigit).ToArray()), out var n) ? n : int.MaxValue;
            (keepId, dropId) = Num(_editId) < Num(other) ? (_editId, other) : (other, _editId);
        }
        MaterializeStatus(page);
        var newer = FormValues(page);
        var keep = page.RecordValues(keepId);
        var existingName = page.RecordValues(other) is { } ov && ov.Length > 1 ? ov[1] : "";
        if (keep == null) { Error = Loc.F("Inv.PartyExists", existingName); return; }
        // the differences only, side by side; the saved values stay unless the user picks the form's
        var rows = page.MergeRows(keep, newer);
        int nameCol = NameColumn(page.Headers);
        if (rows.Count == 0 && dropId.Length == 0)
        {
            _status = Loc.F("Party.NoChanges", keepId);
            Reset();
            Closed?.Invoke(existingName);                     // nothing to change: just use the saved record
            return;
        }
        if (rows.Count == 0 && !Dialogs.Confirm(Loc.F("Merge.NoDiff", dropId, keepId))) return;
        if (rows.Count > 0 && !Views.MergeReviewDialog.Review(Loc.F("Party.ReviewTitle", keepId, existingName), Loc.F("Party.ReviewText", keepId),
                                                             Loc.F("Party.UpdateExisting", keepId), rows))
            return;
        var merged = page.ApplyMerge(keep, rows);
        if (existingName.Length > 0 && nameCol < merged.Length) merged[nameCol] = existingName;   // the name already used by invoices
        var name = nameCol < merged.Length ? merged[nameCol] : existingName;
        IsBusy = true;
        try
        {
            page.UpdateRecord(keepId, merged);
            if (dropId.Length > 0) page.DeleteRecord(dropId);
            await page.SaveAsync();
            _status = page.IsDirty ? page.Status : Loc.F("Party.Updated", keepId, name);
        }
        catch (Exception ex) { _status = $"{Loc.T("Status.Error")}: {ex.Message}"; }
        finally { IsBusy = false; }
        Reset();
        Closed?.Invoke(name);
    }

    // ------------------------------------------------------------------ Mass Invoice › Review: a document's supplier
    /// <summary>
    /// A new supplier read from a document (Review): the form is filled with what the engine read and Save only keeps the
    /// values (<see cref="ReviewDraft"/>); the supplier is written to the sheet by Approve all.
    /// </summary>
    private Func<ReviewDraft, string?>? _draftSave;
    public bool IsDraft => _draftSave != null;
    /// <summary>Red line under the title (a blocked document: "Test document · Cannot decide safely ...").</summary>
    [ObservableProperty] private string _subtitle = "";
    /// <summary>The conflict in full (red box above the fields).</summary>
    [ObservableProperty] private string _banner = "";
    /// <summary>The document's file name (click: opens it); "" outside the review.</summary>
    [ObservableProperty] private string _fileName = "";
    /// <summary>Export / Package (new suppliers of the review only).</summary>
    [ObservableProperty] private bool _showReviewTools;
    [ObservableProperty] private bool _isPackaged;
    [ObservableProperty] private string _info = "";
    public bool HasSubtitle => Subtitle.Length > 0;
    public bool HasBanner => Banner.Length > 0;
    public bool HasFileName => FileName.Length > 0;
    public bool HasInfo => Info.Length > 0;
    partial void OnInfoChanged(string value) => OnPropertyChanged(nameof(HasInfo));
    partial void OnSubtitleChanged(string value) => OnPropertyChanged(nameof(HasSubtitle));
    partial void OnBannerChanged(string value) => OnPropertyChanged(nameof(HasBanner));
    partial void OnFileNameChanged(string value) => OnPropertyChanged(nameof(HasFileName));
    /// <summary>0.43.0: Package only where the review offers it (the export arrow shows on every review form).</summary>
    [ObservableProperty] private bool _showPackage;
    private Func<Task<string>>? _export;
    private Func<string>? _package;
    private Action? _openFile;

    /// <summary>What the review shows over the form (file, export / package, the conflict).</summary>
    public void SetReviewHeader(string fileName, string subtitle, string banner, Func<Task<string>>? export, Func<string>? package,
                                Action? openFile, bool packaged)
    {
        FileName = fileName;
        Subtitle = subtitle;
        Banner = banner;
        _export = export;
        _package = package;
        _openFile = openFile;
        ShowReviewTools = export != null;
        ShowPackage = package != null;
        IsPackaged = packaged;
        Info = "";
        SetClaudeReview(null, null);
        SetClaudeExport(null);
        _profileCts?.Cancel();
        _profileCts = null;
        IsClaudeWorking = false;
        Progress.Stop();
    }

    /// <summary>0.56.0 (N19): the estimated percentage while Claude researches this supplier.</summary>
    public ClaudeProgress Progress { get; } = new();

    // ------------------------------------------------------------------ 0.37.0: Claude's review of the document
    /// <summary>What Claude read differently from the engine (the document's value in green); nothing is filled by itself.</summary>
    public ObservableCollection<ClaudeFindingView> ClaudeFindings { get; } = [];
    [ObservableProperty] private string _claudeSummary = "";
    [ObservableProperty] private bool _hasClaude;

    /// <summary>0.39.0: what Claude found online for a new supplier; "Use" puts it in its field (an empty one; Activities gets a new line).</summary>
    public ObservableCollection<ResearchView> ClaudeResearch { get; } = [];
    [ObservableProperty] private bool _hasResearch;
    /// <summary>0.46.0: "Found online (new supplier)" / "Found online" for a saved supplier.</summary>
    [ObservableProperty] private string _researchTitle = "";

    public void SetClaudeReview(BatchStudio.Core.Analysis.ReviewResult? review, Func<BatchStudio.Core.Analysis.ReviewFinding, bool>? covered)
    {
        ClaudeFindings.Clear();
        ClaudeResearch.Clear();
        HasResearch = false;
        if (review is not { Ok: true })
        {
            ClaudeSummary = "";
            HasClaude = false;
            return;
        }
        foreach (var f in review.Findings) ClaudeFindings.Add(new ClaudeFindingView(f, covered?.Invoke(f) == true));
        foreach (var r in review.Research)
        {
            if (AlreadyThere(r)) continue;                       // 0.47.0: already right in the record: not shown
            ClaudeResearch.Add(new ResearchView(r, UseResearch, IsEdit && DiffersFromSaved(r)));
            // a new supplier: the status goes straight into its field (the other details are filled by the review)
            if (!IsEdit && r.Field == "status" && ClaudeResearch[^1].CanUpdate && ResearchTarget("status") is { Value.Length: 0 })
                ClaudeResearch[^1].UseCommand.Execute(null);
        }
        HasResearch = ClaudeResearch.Count > 0;
        ResearchTitle = Loc.T(IsEdit ? "Claude.ResearchTitleKnown" : "Claude.ResearchTitle");
        ClaudeSummary = review.Findings.Count == 0 ? Loc.T("Claude.FormAgrees") : review.Summary;
        HasClaude = true;
        // 0.46.0: one line when closed; open by itself when a difference is still to decide
        int open = ClaudeFindings.Count(f => !f.Covered);
        var parts = new List<string> { Loc.T("Claude.BoxTitle") };
        parts.Add(review.Findings.Count == 0 ? Loc.T("Claude.BoxAgrees") : Loc.F("Claude.BoxDiffs", review.Findings.Count));
        if (ClaudeResearch.Count > 0) parts.Add(Loc.F("Claude.BoxOnline", ClaudeResearch.Count));
        ClaudeLine = string.Join("  ·  ", parts);
        ClaudeOpen = open > 0 || main.Settings.ClaudeBoxOpen;
    }

    /// <summary>0.47.0: the form's field already holds this value (same text once spaces and punctuation are put aside):
    /// nothing to update, the item is not shown.</summary>
    private bool AlreadyThere(BatchStudio.Core.Analysis.ResearchItem r)
    {
        static string K(string v) => System.Text.RegularExpressions.Regex.Replace((v ?? "").ToUpperInvariant(), @"[^\p{L}\p{N}]", "");
        var target = ResearchTarget(r.Field);
        if (target == null) return false;
        var saved = K(target.Value ?? "");
        var found = K(r.Value);
        if (found.Length == 0) return true;
        if (r.Field == "address") saved = saved.Replace("COMPANYADDRESS", "");
        if (r.Field == "category") return saved == found || saved.StartsWith(K(r.Value.Split('|')[0]));
        if (r.Field == "status") return saved == K(BatchStudio.Core.Analysis.RegistrationStatus.Normalize(r.Value) ?? r.Value);
        return r.Field is "activities" or "contact" ? saved.Contains(found) : saved == found;
    }

    /// <summary>The saved field has another value (Update replaces it).</summary>
    private bool DiffersFromSaved(BatchStudio.Core.Analysis.ResearchItem r) =>
        ResearchTarget(r.Field) is { } t && (t.Value ?? "").Trim().Length > 0 && !AlreadyThere(r);

    // ------------------------------------------------------------------ 0.48.0: profile brought up to date (Suppliers page ✳)
    private CancellationTokenSource? _profileCts;

    /// <summary>
    /// Claude searches the web from this saved supplier's record and proposes, field by field, what should change
    /// (Update buttons in its box); the banking details are never touched. The findings can be exported (✳ arrow).
    /// </summary>
    public async Task RefreshProfileAsync()
    {
        if (!IsEdit || IsClients || _editId == null || Page is not { } page) return;
        var claude = ClaudeReviewer.Find();
        if (claude == null) { Info = Loc.T("Claude.NotInstalled"); return; }
        var leads = page.SavedLeadsFor(_editId) ?? "";
        var name = Fields.OfType<NewFieldViewModel>().FirstOrDefault(f => f.Index == NameColumn(page.Headers))?.Value ?? "";
        var categories = ResearchTarget("category")?.Options?.Where(o => o.Trim().Length > 0).ToList();
        _profileCts?.Cancel();
        var cts = _profileCts = new CancellationTokenSource();
        var id = _editId;
        HasClaude = true;
        ClaudeOpen = true;
        ClaudeFindings.Clear();
        ClaudeResearch.Clear();
        HasResearch = false;
        ClaudeSummary = Loc.T("Claude.Researching");
        ClaudeLine = Loc.T("Claude.BoxTitle") + "  ·  " + Loc.T("Claude.Researching");
        IsClaudeWorking = true;
        Progress.Start(true);
        bool ended = false;
        try
        {
            var res = await ClaudeReviewer.ProfileAsync(claude, name, leads, categories, cts.Token);
            Progress.End(res.Ok);
            ended = true;
            if (cts.IsCancellationRequested || _editId != id || !IsOpen) return;
            if (!res.Ok)
            {
                ClaudeSummary = Loc.F("Claude.Failed", res.Error);
                return;
            }
            SetClaudeReview(res, null);
            if (res.Findings.Count == 0 && ClaudeResearch.Count == 0) ClaudeSummary = Loc.T("Claude.ProfileUpToDate") + "  " + res.Summary;
            else ClaudeSummary = res.Summary;
            SetClaudeExport(() => ProfileExport(name, res));
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!ended) Progress.Stop();
            if (_profileCts == cts) { _profileCts = null; IsClaudeWorking = false; }
        }
    }

    /// <summary>"Claude &lt;supplier&gt;.txt" on the Desktop: the summary and every finding with its source (never over another file).</summary>
    private static string ProfileExport(string name, BatchStudio.Core.Analysis.ReviewResult res)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("DEEPMATH - Claude's profile update - " + name);
        sb.AppendLine($"Researched: {DateTime.Now:yyyy-MM-dd HH:mm}  ({res.Seconds:0.0} s)");
        sb.AppendLine();
        sb.AppendLine("--- Claude's summary ---");
        sb.AppendLine(res.Summary);
        sb.AppendLine();
        sb.AppendLine("--- Found online and consolidated with the saved record (never banking data) ---");
        foreach (var x in res.Research)
            sb.AppendLine($"• {x.Field} ({x.Source.Replace('_', ' ')}{(x.Confirmed ? "" : ", unconfirmed")}): {x.Value}"
                          + (x.Url.Length > 0 ? " - " + x.Url : "") + (x.Note.Length > 0 ? " - " + x.Note : ""));
        if (res.Research.Count == 0) sb.AppendLine("nothing to change");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var stem = "Claude " + name.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
        var path = Path.Combine(desktop, stem + ".txt");
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(desktop, $"{stem} ({n}).txt");
        File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(true));
        return Loc.F("BankPdf.Done", Path.GetFileName(path));
    }

    /// <summary>
    /// 0.47.0: Update - Claude's value goes into the form's field (it replaces what is there; Save keeps it): the Chinese
    /// name, the address, the category, the registration status, the consolidated Company's Activities (a contact found
    /// online is added to the Activities). A "Bank info:" line of the Activities stays.
    /// </summary>
    private string UseResearch(BatchStudio.Core.Analysis.ResearchItem r)
    {
        var target = ResearchTarget(r.Field);
        if (target == null) return Loc.T("Claude.UseNoField");
        var now = (target.Value ?? "").Trim();
        switch (r.Field)
        {
            case "address":
                // 0.55.0 (A1): the Company Address field always starts with "Company Address: "
                target.Value = target.Caption.Contains("Company Address", StringComparison.OrdinalIgnoreCase)
                               && !r.Value.TrimStart().StartsWith("Company Address", StringComparison.OrdinalIgnoreCase) ? "Company Address: " + r.Value.Trim() : r.Value.Trim();
                break;
            case "category":
                var opt = target.Options?.FirstOrDefault(o => string.Equals(o.Trim(), r.Value.Trim(), StringComparison.OrdinalIgnoreCase))
                          ?? target.Options?.FirstOrDefault(o => o.StartsWith(r.Value.Split('|')[0].Trim(), StringComparison.OrdinalIgnoreCase));
                target.Value = opt ?? r.Value.Trim();
                break;
            case "activities":
                var bankInfo = now.Replace("\r", "").Split('\n').Where(l => l.TrimStart().StartsWith("Bank info:", StringComparison.OrdinalIgnoreCase)
                                                                          && !r.Value.Contains(l.Trim(), StringComparison.OrdinalIgnoreCase));
                target.Value = string.Join("\n", new[] { r.Value.Trim() }.Concat(bankInfo));
                break;
            case "contact":
                if (now.Contains(r.Value, StringComparison.OrdinalIgnoreCase)) return "";
                target.Value = now.Length == 0 ? r.Value : now + "\n" + r.Value;
                break;
            case "status":
                target.Value = BatchStudio.Core.Analysis.RegistrationStatus.Normalize(r.Value) ?? r.Value.Trim();
                break;
            default:
                target.Value = r.Value.Trim();
                break;
        }
        return "";
    }

    /// <summary>The form field a research value belongs to.</summary>
    private NewFieldViewModel? ResearchTarget(string field)
    {
        bool Is(NewFieldViewModel f, params string[] words) => words.Any(w => f.Caption.Contains(w, StringComparison.OrdinalIgnoreCase));
        var fields = Fields.OfType<NewFieldViewModel>().ToList();
        return field switch
        {
            "native_name" => fields.FirstOrDefault(f => Is(f, "Chinese", "Native", "Local")),
            "address" => fields.FirstOrDefault(f => Is(f, "Address") && !Is(f, "Bank")),
            "category" => fields.FirstOrDefault(f => Is(f, "Category")),
            "status" => fields.FirstOrDefault(f => IsStatusHeader(f.Caption)),
            _ => fields.FirstOrDefault(f => Is(f, "Activit")),
        };
    }

    // ------------------------------------------------------------------ 0.46.0: the saved record as a PDF
    /// <summary>A saved supplier (not a client, not a new one): its record can go out as "&lt;supplier&gt; INFO.pdf".</summary>
    public bool CanExportRecord => IsOpen && IsEdit && !IsClients;
    partial void OnIsOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(CanExportRecord));
        OnPropertyChanged(nameof(ShowClaudeIcon));
    }
    [ObservableProperty] private bool _isExportingRecord;

    [RelayCommand]
    private async Task ExportRecordAsync()
    {
        if (!CanExportRecord || IsExportingRecord || _editId == null || Page is not { } page) return;
        IsExportingRecord = true;
        try { if (await page.ExportSupplierPdfAsync(_editId) is { } done) Info = done; }
        finally { IsExportingRecord = false; }
    }

    // ------------------------------------------------------------------ 0.46.0: the Claude box opens / closes
    [ObservableProperty] private bool _claudeOpen = true;
    [ObservableProperty] private string _claudeLine = "";

    [RelayCommand]
    private void ToggleClaude()
    {
        ClaudeOpen = !ClaudeOpen;
        main.Settings.ClaudeBoxOpen = ClaudeOpen;        // the next forms open the same way
        main.SaveSettings();
    }

    [RelayCommand]
    private async Task ExportTextAsync()
    {
        if (_export == null) return;
        Info = await _export();
    }

    // ------------------------------------------------------------------ 0.40.0: Claude's final reading
    private Func<string>? _claudeExport;
    [ObservableProperty] private bool _hasClaudeExport;

    /// <summary>The "Claude &lt;file&gt;.txt" export of the review row (null: none - not reviewed).</summary>
    public void SetClaudeExport(Func<string>? export)
    {
        _claudeExport = export;
        HasClaudeExport = export != null;
        OnPropertyChanged(nameof(ShowClaudeIcon));
        OnPropertyChanged(nameof(ClaudeIconTip));
    }

    /// <summary>0.53.0: ✳ in the header of every saved supplier's form: it starts Claude's profile update; once Claude's
    /// result is in the form, it exports Claude's file.</summary>
    public bool ShowClaudeIcon => HasClaudeExport || CanExportRecord;
    public string ClaudeIconTip => Loc.T(HasClaudeExport ? "Claude.ExportTip" : "Claude.ResearchTip");

    /// <summary>0.53.0: Claude is working on this form (the moving bar under the title).</summary>
    [ObservableProperty] private bool _isClaudeWorking;

    [RelayCommand]
    private async Task ExportClaude()
    {
        if (_claudeExport == null)
        {
            if (CanExportRecord && !IsClaudeWorking) await RefreshProfileAsync();
            return;
        }
        try { Info = _claudeExport(); }
        catch (Exception ex) { Info = ex.Message; }
    }

    /// <summary>Fields Claude filled (green until saved) and the first account's changes (green marks).</summary>
    public void MarkClaude(IEnumerable<string> headers, IReadOnlyList<BatchStudio.Core.Analysis.TextSegment>? bankMarks,
        IReadOnlyDictionary<string, (string Text, bool Warn)>? badges = null)
    {
        var set = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);
        foreach (var f in Fields.OfType<NewFieldViewModel>())
        {
            f.IsClaude = set.Contains(f.Caption);
            if (badges != null && badges.TryGetValue(f.Caption, out var b)) { f.Badge = b.Text; f.BadgeWarn = b.Warn; }
            else { f.Badge = ""; f.BadgeWarn = false; }
        }
        if (bankMarks != null && Fields.OfType<BankGroupViewModel>().FirstOrDefault()?.Accounts.FirstOrDefault() is { } acc)
            acc.SetMarks(bankMarks, null);
    }

    [RelayCommand]
    private void Package()
    {
        if (_package == null || IsPackaged) return;
        try { Info = _package(); IsPackaged = true; }
        catch (Exception ex) { Info = Loc.F("Analysis.PackageFailed", ex.Message); }
    }

    [RelayCommand]
    private void OpenDocument() => _openFile?.Invoke();

    /// <summary>
    /// Review, known supplier: the document's new account as the next "Banking Details N", filled with what the engine read
    /// and selected (the radio), every account open to compare. Save writes it with the supplier. Returns its number.
    /// </summary>
    public int? AddReviewAccount(string bankText)
    {
        if (Fields.OfType<BankGroupViewModel>().FirstOrDefault() is not { } banks) return null;
        int before = banks.Accounts.Count;
        banks.AddCommand.Execute(null);
        if (banks.Accounts.Count == before) return null;          // no free account column
        var added = banks.Accounts[^1];
        added.Value = bankText.Replace("\r\n", "\n").Trim();
        added.IsDefault = true;
        foreach (var a in banks.Accounts) a.IsCollapsed = false;
        return added.Number;
    }

    /// <summary>
    /// 0.41.0: an account made to look like a saved one, as the next "Banking Details N" in light red (not the default),
    /// every account open to compare and export. Returns its number.
    /// </summary>
    public int? AddSuspectAccount(string bankText)
    {
        if (Fields.OfType<BankGroupViewModel>().FirstOrDefault() is not { } banks) return null;
        int before = banks.Accounts.Count;
        banks.AddCommand.Execute(null);
        if (banks.Accounts.Count == before) return null;
        var added = banks.Accounts[^1];
        added.Value = bankText.Replace("\r\n", "\n").Trim();
        added.IsDanger = true;
        foreach (var a in banks.Accounts) a.IsCollapsed = false;
        return added.Number;
    }

    // ------------------------------------------------------------------ 0.38.0: what a document changes in a saved account
    /// <summary>(saved account N and its header, the "N UPDATED" account and its header) while the form is open.</summary>
    private (int Saved, string SavedHeader, int Updated, string UpdatedHeader)? _updatedPair;
    /// <summary>After Save: the account the document's invoice uses (the kept one); null = unchanged.</summary>
    public int? ResolvedAccount { get; private set; }

    /// <summary>
    /// A changed value of saved account N: the document's version as "Banking Details N UPDATED" right under it (its new /
    /// changed characters green). Save with both kept asks which to keep; the kept one is account N.
    /// </summary>
    public int? AddUpdatedAccount(int savedNumber, string merged, IReadOnlyList<BatchStudio.Core.Analysis.TextSegment> marks)
    {
        if (Fields.OfType<BankGroupViewModel>().FirstOrDefault() is not { } banks) return null;
        var saved = banks.Accounts.FirstOrDefault(a => a.Number == savedNumber);
        if (saved == null) return null;
        int before = banks.Accounts.Count;
        banks.AddCommand.Execute(null);
        if (banks.Accounts.Count == before) return null;          // no free account column
        var added = banks.Accounts[^1];
        added.Value = merged;
        banks.Accepter = AcceptUpdatedAsync;                      // 0.44.0: Accept on the updated account
        added.SetMarks(marks, saved.Caption);
        // right under the saved account
        int at = banks.Accounts.IndexOf(saved) + 1;
        if (banks.Accounts.IndexOf(added) != at) banks.Accounts.Move(banks.Accounts.IndexOf(added), at);
        foreach (var a in banks.Accounts) a.IsCollapsed = !(a == saved || a == added);
        _updatedPair = (savedNumber, saved.Header, added.Number, added.Header);
        ResolvedAccount = savedNumber;
        return added.Number;
    }

    /// <summary>New lines of saved account N (nothing changed in it): the account shows them green; Save writes them.</summary>
    public bool MarkAccount(int number, string merged, IReadOnlyList<BatchStudio.Core.Analysis.TextSegment> marks)
    {
        if (Fields.OfType<BankGroupViewModel>().FirstOrDefault() is not { } banks) return false;
        var acc = banks.Accounts.FirstOrDefault(a => a.Number == number);
        if (acc == null) return false;
        acc.Value = merged;
        acc.SetMarks(marks, null);
        foreach (var a in banks.Accounts) a.IsCollapsed = a != acc;
        ResolvedAccount = number;
        return true;
    }

    /// <summary>Accept pressed: the updated version replaces saved account N without asking.</summary>
    private bool _acceptUpdated;

    /// <summary>
    /// 0.44.0: Accept on "N UPDATED": it takes saved account N's place (same number, its caption without UPDATED), becomes
    /// the active account and the supplier is saved now; the change is logged with the old text (supplier_changes.log).
    /// </summary>
    private async Task AcceptUpdatedAsync(BankAccountViewModel acc)
    {
        if (_updatedPair is not { } p || acc.Number != p.Updated || IsBusy) return;
        _acceptUpdated = true;
        try { await SaveAsync(); }
        finally { _acceptUpdated = false; }
    }

    /// <summary>Save with saved account N and "N UPDATED": which one stays (Yes: the updated, No: the saved, Cancel: both).</summary>
    private void ResolveUpdated()
    {
        if (_updatedPair is not { } p) return;
        string Val(string h) => _bankValues.TryGetValue(h, out var v) ? v.Trim() : "";
        bool hasSaved = Val(p.SavedHeader).Length > 0, hasUpd = Val(p.UpdatedHeader).Length > 0;
        void Default(int from, int to)
        {
            if (_bankValues.TryGetValue(SupplierBanks.DefaultHeader, out var d) && d.Trim() == from.ToString(System.Globalization.CultureInfo.InvariantCulture))
                _bankValues[SupplierBanks.DefaultHeader] = to <= 1 ? "" : to.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (hasUpd && _acceptUpdated)
        {
            _bankValues[p.SavedHeader] = Val(p.UpdatedHeader);
            _bankValues[p.UpdatedHeader] = "";
            _bankValues[SupplierBanks.DefaultHeader] = p.Saved <= 1 ? "" : p.Saved.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ResolvedAccount = p.Saved;
        }
        else if (hasSaved && hasUpd)
        {
            switch (Dialogs.Ask(Loc.F("Enrich.KeepAsk", p.Saved)))
            {
                case true:      // the document's version replaces the saved one (same number)
                    _bankValues[p.SavedHeader] = Val(p.UpdatedHeader);
                    _bankValues[p.UpdatedHeader] = "";
                    Default(p.Updated, p.Saved);
                    ResolvedAccount = p.Saved;
                    break;
                case false:     // the saved one stays as it was
                    _bankValues[p.UpdatedHeader] = "";
                    Default(p.Updated, p.Saved);
                    ResolvedAccount = p.Saved;
                    break;
                default:        // both kept: the updated one is its own account
                    ResolvedAccount = p.Updated;
                    break;
            }
        }
        else if (hasUpd)        // the saved account was deleted: the updated one takes its number
        {
            _bankValues[p.SavedHeader] = Val(p.UpdatedHeader);
            _bankValues[p.UpdatedHeader] = "";
            Default(p.Updated, p.Saved);
            ResolvedAccount = p.Saved;
        }
        else ResolvedAccount = hasSaved ? p.Saved : null;
        _updatedPair = null;
    }

    /// <summary>
    /// Opens the form filled with a new supplier's values (header → value, from the document) that are not saved yet:
    /// Save hands them to <paramref name="save"/> (an error text keeps the form open).
    /// </summary>
    public bool OpenDraft(IReadOnlyDictionary<string, string> values, string? themeHex, Func<ReviewDraft, string?> save)
    {
        IsClients = false;
        var page = Page;
        if (page == null) return false;
        var headers = page.Headers;
        Fields.Clear();
        _bankValues.Clear();
        _theme = null;
        Error = "";
        ExistingId = "";
        _editId = null;
        _original = [];
        _draftSave = save;
        Title = Loc.T("Inv.NewSupplier");
        string V(string h) => values.TryGetValue(h, out var v) ? v ?? "" : "";
        int baseCol = SupplierBanks.BaseColumn(headers);
        foreach (var (h, v) in values)
            if ((baseCol >= 0 && string.Equals(h, headers[baseCol], StringComparison.OrdinalIgnoreCase))
                || SupplierBanks.ExtraNumber(h) > 0 || SupplierBanks.IsDefaultHeader(h))
                _bankValues[h] = v;
        NewFieldViewModel? templateField = null;
        bool banksAdded = false;
        for (int i = 1; i < headers.Count; i++)               // the ID is given by Approve all
        {
            var h = headers[i];
            if (SupplierBanks.IsBankHeader(headers, i))
            {
                if (!banksAdded)
                {
                    banksAdded = true;
                    Fields.Add(new BankGroupViewModel(headers.Concat(_bankValues.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        k => _bankValues.TryGetValue(k, out var bv) ? bv : "", (k, bv) => _bankValues[k] = bv, expanded: true));
                }
                continue;
            }
            var value = V(h);
            var options = main.OptionsFor(page.Session.Definition.Key, h, []);
            if (options != null && value.Length > 0 && !options.Contains(value)) options = [value, .. options];
            var field = new NewFieldViewModel { Caption = h, Options = options, Value = value, Index = i, IsLong = IsLongField(h) };
            Fields.Add(field);
            if (h.Contains("TEMPLATE", StringComparison.OrdinalIgnoreCase))
            {
                templateField = field;
                Fields.Add(_theme = new ThemeFieldViewModel(main, "", value, deferred: true));
            }
        }
        _theme ??= new ThemeFieldViewModel(main, "", "INVOICE", deferred: true);
        if (!Fields.Contains(_theme)) Fields.Add(_theme);
        if (!string.IsNullOrEmpty(themeHex)) { _theme.Hex = themeHex; _ = _theme.CommitAsync(); }
        if (templateField != null)
        {
            var theme = _theme;
            templateField.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(NewFieldViewModel.Value)) _ = theme.UpdateAsync("", templateField.Value);
            };
        }
        PlaceStatusField(Page?.Headers ?? []);
        IsOpen = true;
        OnPropertyChanged(nameof(CanExportRecord));
        OnPropertyChanged(nameof(ShowClaudeIcon));
        return true;
    }

    private void SaveDraft(DataSetViewModel page)
    {
        var headers = page.Headers;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Fields.OfType<NewFieldViewModel>())
            if (f.Index >= 0 && f.Index < headers.Count) values[headers[f.Index]] = Clean(f.Value);
            else if (f.Index < 0 && IsStatusHeader(f.Caption)) values[StatusHeader] = Clean(f.Value);   // its column comes on Approve
        foreach (var (h, v) in _bankValues) values[h] = Clean(v);
        var name = values.TryGetValue(headers[NameColumn(headers)], out var n) ? n : "";
        if (name.Length == 0) { Error = Loc.F("Inv.PartyRequired", headers[NameColumn(headers)], headers[NameColumn(headers)]); return; }
        var template = Fields.OfType<NewFieldViewModel>().FirstOrDefault(f => f.Caption.Contains("TEMPLATE", StringComparison.OrdinalIgnoreCase))?.Value ?? "INVOICE";
        var draft = new ReviewDraft(name, values, _theme, template.Trim().Length > 0 ? template.Trim() : "INVOICE");
        var error = _draftSave!(draft);
        if (error != null) { Error = error; return; }
        _status = "";
        Reset();
        Closed?.Invoke(name);
    }

    // ------------------------------------------------------------------ 0.47.0: Registration Status
    /// <summary>The supplier's registration status (active / deregistered ...), kept with its record. Shown right after
    /// the name; its column is added at the END of the Suppliers sheet the first time it gets a value (VBA reads the
    /// other columns by their place).</summary>
    public const string StatusHeader = BatchStudio.Core.Analysis.RegistrationStatus.Header;
    public static bool IsStatusHeader(string h) => string.Equals(h?.Trim(), StatusHeader, StringComparison.OrdinalIgnoreCase);

    /// <summary>Suppliers: the status field right after the name (a new field, with no column yet, when the sheet has none).</summary>
    private void PlaceStatusField(IReadOnlyList<string> headers)
    {
        if (IsClients) return;
        var all = Fields.ToList();
        var status = all.OfType<NewFieldViewModel>().FirstOrDefault(f => IsStatusHeader(f.Caption))
                     ?? new NewFieldViewModel { Caption = StatusHeader, Value = "", Index = -1, Options = BatchStudio.Core.Analysis.RegistrationStatus.Values };
        Fields.Remove(status);
        int nameCol = NameColumn(headers);
        int at = Fields.ToList().FindIndex(f => f is NewFieldViewModel n && n.Index == nameCol);
        Fields.Insert(at < 0 ? Math.Min(1, Fields.Count) : at + 1, status);
    }

    /// <summary>Before a save: the status field gets its column (at the end of the sheet) once it has a value.</summary>
    private void MaterializeStatus(DataSetViewModel page)
    {
        if (Fields.OfType<NewFieldViewModel>().FirstOrDefault(f => IsStatusHeader(f.Caption) && f.Index < 0) is not { } st) return;
        if (Clean(st.Value).Length == 0) return;
        page.EnsureColumn(StatusHeader);
        st.Index = page.Headers.FindIndex(IsStatusHeader);
    }

    private readonly Dictionary<string, string> _bankValues = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Editing an existing record (its ID and values as loaded); null = a new record.</summary>
    private string? _editId;
    private string[] _original = [];
    public bool IsEdit => _editId != null;
    private ThemeFieldViewModel? _theme;
    private string _status = "";

    /// <summary>Raised after Save (name of the new record) or Cancel (null).</summary>
    public event Action<string?>? Closed;

    /// <summary>Status line to show after a save ("added" or the sheet's saving status).</summary>
    public string LastStatus => _status;

    private DataSetViewModel? Page => main.DataPages.FirstOrDefault(p => p.Session.Definition.Key == (IsClients ? "clients" : "suppliers"));

    public static bool IsLongField(string h) =>
        h.Contains("Address", StringComparison.OrdinalIgnoreCase) || h.Contains("Bank", StringComparison.OrdinalIgnoreCase) ||
        h.Contains("Activit", StringComparison.OrdinalIgnoreCase);

    public static string Clean(string? v) => (v ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    /// <summary>Opens an empty form (same columns as the sheet); category and template are pre-filled when given.</summary>
    public bool Open(bool isClients, string? category, string? template)
    {
        _draftSave = null;
        IsClients = isClients;
        _editId = null;
        _original = [];
        var page = Page;
        if (page == null) return false;
        var headers = page.Headers;
        Fields.Clear();
        _bankValues.Clear();
        _theme = null;
        Error = "";
        Title = Loc.T(isClients ? "Inv.NewClient" : "Inv.NewSupplier");
        bool suppliers = !isClients;
        BankGroupViewModel? banks = null;
        NewFieldViewModel? nameField = null, templateField = null;
        for (int i = 0; i < headers.Count; i++)
        {
            var h = headers[i];
            if (suppliers && SupplierBanks.IsBankHeader(headers, i))
            {
                // bank accounts (1, + more) as on the Suppliers page
                if (banks == null)
                {
                    banks = new BankGroupViewModel(headers, k => _bankValues.TryGetValue(k, out var v) ? v : "",
                        (k, v) => _bankValues[k] = v, expanded: true);
                    Fields.Add(banks);
                }
                continue;
            }
            var options = main.OptionsFor(page.Session.Definition.Key, h, []);
            string value = "";
            if (i == 0) value = page.NextId();
            else if (options != null && h.Contains("Category", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(category)) value = category;
            else if (options != null && h.Contains("TEMPLATE", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(template)) value = template;
            if (options != null && value.Length > 0 && !options.Contains(value)) options = [value, .. options];
            var field = new NewFieldViewModel { Caption = h, Options = options, Value = value, Index = i, IsLong = IsLongField(h) };
            Fields.Add(field);
            if (i == 1) nameField = field;
            // suppliers: the theme comes right after DEFAULT TEMPLATE (saved with the new supplier)
            if (suppliers && h.Contains("TEMPLATE", StringComparison.OrdinalIgnoreCase))
            {
                templateField = field;
                Fields.Add(_theme = new ThemeFieldViewModel(main, "", value, deferred: true));
            }
        }
        if (suppliers && _theme == null) Fields.Add(_theme = new ThemeFieldViewModel(main, "", template ?? "INVOICE", deferred: true));
        if (_theme is { } theme && templateField != null)
            templateField.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(NewFieldViewModel.Value)) _ = theme.UpdateAsync(nameField?.Value ?? "", templateField.Value);
            };
        PlaceStatusField(Page?.Headers ?? []);
        IsOpen = true;
        OnPropertyChanged(nameof(CanExportRecord));
        OnPropertyChanged(nameof(ShowClaudeIcon));
        return true;
    }

    /// <summary>Opens an existing supplier / client to check or change its details (Save writes them to the sheet).</summary>
    public bool OpenExisting(bool isClients, string id)
    {
        _draftSave = null;
        _updatedPair = null;
        ResolvedAccount = null;
        IsClients = isClients;
        var page = Page;
        if (page == null || page.RecordValues(id) is not { } values) return false;
        var headers = page.Headers;
        Fields.Clear();
        _bankValues.Clear();
        _theme = null;
        Error = "";
        _editId = id;
        _original = values;
        bool suppliers = !isClients;
        int nameCol = NameColumn(headers);
        Title = nameCol < values.Length ? values[nameCol] : id;
        for (int i = 1; i < headers.Count && i < values.Length; i++)
        {
            var h = headers[i];
            if (suppliers && SupplierBanks.IsBankHeader(headers, i))
            {
                if (!Fields.OfType<BankGroupViewModel>().Any())
                {
                    for (int j = 0; j < headers.Count && j < values.Length; j++)
                        if (SupplierBanks.IsBankHeader(headers, j)) _bankValues[headers[j]] = values[j];
                    var group = new BankGroupViewModel(headers, k => _bankValues.TryGetValue(k, out var v) ? v : "",
                        (k, v) => _bankValues[k] = v, expanded: false);
                    // the PDF icon of the Suppliers page: this account as a PDF on the Desktop (name / Chinese name / template as edited here)
                    group.Exporter = async acc =>
                    {
                        var done = await page.ExportBankPdfAsync(FormValue, acc);
                        if (done != null) Info = done;
                    };
                    Fields.Add(group);
                }
                continue;
            }
            var options = main.OptionsFor(page.Session.Definition.Key, h, []);
            if (options != null && values[i].Length > 0 && !options.Contains(values[i])) options = [values[i], .. options];
            Fields.Add(new NewFieldViewModel { Caption = h, Options = options, Value = values[i], Index = i, IsLong = IsLongField(h) });
            // suppliers: the theme right after DEFAULT TEMPLATE, saved at once (like the Suppliers page)
            if (suppliers && h.Contains("TEMPLATE", StringComparison.OrdinalIgnoreCase))
                Fields.Add(_theme = new ThemeFieldViewModel(main, Title, values[i]));
        }
        if (suppliers && _theme == null) Fields.Add(_theme = new ThemeFieldViewModel(main, Title, "INVOICE"));
        PlaceStatusField(Page?.Headers ?? []);
        IsOpen = true;
        OnPropertyChanged(nameof(CanExportRecord));
        OnPropertyChanged(nameof(ShowClaudeIcon));
        return true;
    }

    /// <summary>A field as it is now in the form (edited value), else the saved one.</summary>
    private string FormValue(string header)
    {
        if (Fields.OfType<NewFieldViewModel>().FirstOrDefault(f => string.Equals(f.Caption, header, StringComparison.OrdinalIgnoreCase)) is { } f) return f.Value ?? "";
        if (_bankValues.TryGetValue(header, out var b)) return b;
        var headers = Page?.Headers;
        int i = headers == null ? -1 : headers.FindIndex(h => string.Equals(h, header, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i < _original.Length ? _original[i] : "";
    }

    internal static int NameColumn(IReadOnlyList<string> headers)
    {
        for (int i = 0; i < headers.Count; i++)
            if (headers[i].Contains("Name", StringComparison.OrdinalIgnoreCase) && !headers[i].Contains("Chinese", StringComparison.OrdinalIgnoreCase)
                && !headers[i].Contains("Native", StringComparison.OrdinalIgnoreCase)) return i;
        return 1;
    }

    private async Task SaveExistingAsync(DataSetViewModel page)
    {
        ResolveUpdated();
        var values = (string[])_original.Clone();
        if (values.Length < page.Headers.Count)                        // a column added since it was loaded (Registration Status)
        {
            int old = values.Length;
            Array.Resize(ref values, page.Headers.Count);
            for (int k = old; k < values.Length; k++) values[k] = "";
        }
        foreach (var f in Fields.OfType<NewFieldViewModel>()) if (f.Index >= 0 && f.Index < values.Length) values[f.Index] = Clean(f.Value);
        // bank accounts: new columns (a second account ...) are added to the sheet
        foreach (var (header, value) in _bankValues)
        {
            if (page.Headers.FindIndex(h => string.Equals(h, header, StringComparison.OrdinalIgnoreCase)) < 0 &&
                value.Trim().Length == 0 && !SupplierBanks.IsDefaultHeader(header)) continue;
            page.EnsureColumn(header);
            int col = page.Headers.FindIndex(h => string.Equals(h, header, StringComparison.OrdinalIgnoreCase));
            if (col >= values.Length)
            {
                int old = values.Length;
                Array.Resize(ref values, page.Headers.Count);
                for (int k = old; k < values.Length; k++) values[k] = "";
            }
            values[col] = Clean(value);
        }
        var headers = page.Headers;
        int nameCol = NameColumn(headers);
        var name = nameCol < values.Length ? values[nameCol] : "";
        if (name.Length == 0) { Error = Loc.F("Inv.PartyRequired", headers[0], headers[nameCol]); return; }
        var others = (IsClients ? InvoiceService.Clients(page.Session.Current) : InvoiceService.Suppliers(page.Session.Current))
            .Where(p => !string.Equals(p.Id, _editId, StringComparison.OrdinalIgnoreCase));
        if (others.Any(p => string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)) || page.SameNameId(name, _editId) != null)
        { NameTaken(page, name, _editId); return; }

        // 0.38.0: every change of a saved supplier is logged with its old text
        if (!IsClients && main.Root is { } root)
            for (int c = 1; c < values.Length && c < headers.Count; c++)
            {
                var old = c < _original.Length ? _original[c] ?? "" : "";
                if (Clean(old) != Clean(values[c])) SupplierChangeLog.Write(root, _editId!, name, headers[c], old, values[c], "form");
            }

        IsBusy = true;
        try
        {
            page.UpdateRecord(_editId!, values);
            await page.SaveAsync();
            _status = page.IsDirty ? page.Status : Loc.F("Inv.PartySaved", name);
        }
        catch (Exception ex) { _status = $"{Loc.T("Status.Error")}: {ex.Message}"; }
        finally { IsBusy = false; }
        Reset();
        Closed?.Invoke(name);
    }

    [RelayCommand]
    private void Cancel()
    {
        Reset();
        Closed?.Invoke(null);
    }

    private void Reset()
    {
        IsOpen = false;
        _editId = null;
        _original = [];
        Fields.Clear();
        _bankValues.Clear();
        _theme = null;
        Error = "";
        ExistingId = "";
        _draftSave = null;
        _updatedPair = null;
        SetReviewHeader("", "", "", null, null, null, false);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var page = Page;
        if (page == null || IsBusy) return;
        Error = "";
        ExistingId = "";
        if (_draftSave == null) MaterializeStatus(page);
        if (_draftSave != null) { SaveDraft(page); return; }
        if (_editId != null) { await SaveExistingAsync(page); return; }
        var fields = Fields.OfType<NewFieldViewModel>().ToList();
        var headers = page.Headers;
        int nameCol = headers.FindIndex(h => h.Contains("Name", StringComparison.OrdinalIgnoreCase) &&
                                             !h.Contains("Chinese", StringComparison.OrdinalIgnoreCase) && !h.Contains("Native", StringComparison.OrdinalIgnoreCase));
        if (nameCol < 0) nameCol = 1;
        string ValueAt(int index) => fields.FirstOrDefault(f => f.Index == index) is { } f ? Clean(f.Value) : "";
        var id = ValueAt(0);
        var name = ValueAt(nameCol);
        if (id.Length == 0 || name.Length == 0) { Error = Loc.F("Inv.PartyRequired", headers[0], headers[nameCol]); return; }
        var existing = IsClients ? InvoiceService.Clients(page.Session.Current) : InvoiceService.Suppliers(page.Session.Current);
        if (existing.Any(p => string.Equals(p.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)) || page.SameNameId(name) != null)
        { NameTaken(page, name, null); return; }
        if (page.Session.Current.Rows.Any(r => string.Equals(r[0], id, StringComparison.OrdinalIgnoreCase)))
        { Error = Loc.F("Inv.PartyIdExists", id); return; }

        // extra bank accounts may need new columns
        foreach (var (header, value) in _bankValues)
            if (value.Trim().Length > 0 || SupplierBanks.IsDefaultHeader(header)) page.EnsureColumn(header);
        headers = page.Headers;
        var values = new string[headers.Count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = ValueAt(i);
            if (_bankValues.TryGetValue(headers[i], out var bank)) values[i] = Clean(bank);
        }
        string template = fields.FirstOrDefault(f => f.Caption.Contains("TEMPLATE", StringComparison.OrdinalIgnoreCase))?.Value ?? "INVOICE";

        IsBusy = true;
        try
        {
            page.AddRecord(values);
            await page.SaveAsync();
            // the theme picked in the form goes to CLIENT THEME MEMORY with the new supplier
            if (!IsClients && _theme != null) await _theme.FlushAsync(name, template);
            _status = page.IsDirty ? page.Status : Loc.F("Inv.PartyAdded", name);
        }
        catch (Exception ex) { _status = $"{Loc.T("Status.Error")}: {ex.Message}"; }
        finally { IsBusy = false; }

        Reset();
        Closed?.Invoke(name);
    }
}

/// <summary>
/// A new supplier checked in the Review form, not saved yet: its values (header → value, bank accounts included), the
/// theme picked and the template; Approve all writes it.
/// </summary>
public sealed record ReviewDraft(string Name, IReadOnlyDictionary<string, string> Values, ThemeFieldViewModel? Theme, string Template);

/// <summary>One difference as the form shows it: the field, the document's value (green), the engine's, why.</summary>
public sealed class ClaudeFindingView(BatchStudio.Core.Analysis.ReviewFinding f, bool covered = false)
{
    public string Label { get; } = BatchStudio.Core.Analysis.ClaudeReview.FieldLabel(f.Field);
    /// <summary>0.39.0: the saved supplier already has this value (shown for the engine's improvement; it holds nothing).</summary>
    public bool Covered { get; } = covered;
    public string Tag { get; } = "  ·  " + Loc.T("Claude.Kind." + f.Kind) + "  ·  " + Loc.T("Claude.Conf." + f.Confidence)
                                 + (covered ? "  ·  " + Loc.T("Claude.AlreadySaved") : f.IsRouting ? "  ·  " + Loc.T("Claude.BankHeld") : "");
    public string Document { get; } = f.Kind == "junk" && f.Document.Length == 0 ? "—" : f.Document;
    public string EngineLine { get; } = Loc.T("Claude.EngineRead") + " " + (f.Engine.Length > 0 ? f.Engine : "—");
    public string Note { get; } = f.Note;
    public bool HasNote => Note.Length > 0;
}

/// <summary>0.39.0: a detail Claude found online for a new supplier, with its source and a "Use" button.</summary>
public sealed partial class ResearchView : ObservableObject
{
    private readonly BatchStudio.Core.Analysis.ResearchItem _item;
    private readonly Func<BatchStudio.Core.Analysis.ResearchItem, string> _use;

    public ResearchView(BatchStudio.Core.Analysis.ResearchItem item, Func<BatchStudio.Core.Analysis.ResearchItem, string> use, bool differs = false)
    {
        _item = item;
        _use = use;
        Differs = differs;
    }

    /// <summary>0.46.0: the saved supplier has another value here (the saved one stays).</summary>
    public bool Differs { get; }

    public string Label => Loc.T("Claude.Research." + _item.Field);
    /// <summary>0.49.0: a status shows as the list's value ("Active"), with the registry's own words beside it.</summary>
    public string Value => _item.Field == "status" && BatchStudio.Core.Analysis.RegistrationStatus.Normalize(_item.Value) is { } st
        ? (string.Equals(st, _item.Value.Trim(), StringComparison.OrdinalIgnoreCase) ? st : $"{st}  ({_item.Value.Trim()})")
        : _item.Value;
    /// <summary>0.48.0: Claude did not confirm it (one source, a source it could not open, a guess): "unconfirmed" in orange.</summary>
    public string Unconfirmed => !_item.Confirmed && !(_item.Field == "status" && BatchStudio.Core.Analysis.RegistrationStatus.Normalize(_item.Value) == "Not found online")
        ? "  ·  " + Loc.T("Claude.Unconfirmed") : "";

    /// <summary>0.47.0: why it should change (the saved value, a conflict, the source) - Claude's note.</summary>
    public string Note => _item.Note;
    public bool HasNote => _item.Note.Trim().Length > 0 && CanUpdate;
    /// <summary>0.49.0: every proposal can be written - "not found" too (it becomes "Not found online").</summary>
    public bool CanUpdate => true;
    public System.Windows.FlowDirection Direction =>
        _item.Value.Count(c => c is >= '\u0600' and <= '\u06FF') * 2 > _item.Value.Count(char.IsLetter)
            ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight;
    public string Source => (_item.IsSuggestion ? Loc.T("Claude.SourceSuggested") : Loc.T("Claude.SourceOnline"))
                            + (Differs ? "  ·  " + Loc.T("Claude.DiffersSaved") : "");
    public string Url => _item.Url;
    public bool HasUrl => _item.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
    [ObservableProperty] private bool _used;
    [ObservableProperty] private string _message = "";

    [RelayCommand]
    private void Use()
    {
        if (Used) return;
        var error = _use(_item);
        if (error.Length > 0) { Message = error; return; }
        Message = "";
        Used = true;
    }

    [RelayCommand]
    private void OpenUrl() { if (HasUrl) Shell.OpenUrl(Url); }
}
