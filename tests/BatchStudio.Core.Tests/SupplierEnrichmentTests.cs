using BatchStudio.Core.Analysis;

namespace BatchStudio.Core.Tests;

public class SupplierEnrichmentTests
{
    private const string Saved = "Beneficiary Name: DEMO TRADING CO., LIMITED\nAccount Number: 5550001234\nBeneficiary Bank: DEMO CHOUZHOU COMMERCIAL BANK CO., LTD.\n"
                               + "Bank Address: NO.188, Sample Road, Taizhou Zhejiang China\nSWIFT/BIC: DEMOCNBJ or DEMOCNBJXXX\n"
                               + "Intermediary Bank: SAMPLE BANK, N.A. NEW YORK\nIntermediary SWIFT: SMPLUS33XXX";

    [Fact]
    public void Reading_slips_and_other_wordings_are_not_changes()
    {
        var doc = "Beneficiary Name: DEMO TRADING CO.,LIMITED\nAccount Number: 5550001234\nBeneficiary Bank: DEMO CHOUZHOU COMML BANK CO LTD\n"
                + "Beneficiary Bank Address: N0.188, Sample Road, Taizhou Zhejiang China\nBeneficiary Bank SWIFT/BIC: DEMOCNBJXXX\n"
                + "Correspondent Bank: SAMPLE BANK N.A, NEWYORK\nIntermediary Bank SWIFT/BIC: SMPLUS33XXX\nCurrency: USD\n"
                + "Payment Notes: Please include the invoice number.";
        var cmp = SupplierEnrichment.Compare(Saved, doc);
        Assert.False(cmp.HasChanged);               // notes are not routing data; N0.188, COMML, NEWYORK are the same
        Assert.Equal(new[] { "Currency" }, cmp.Added.Select(a => a.Label));   // 0.55.0: a currency the supplier lacks is offered
    }

    [Fact]
    public void A_country_or_currency_the_supplier_lacks_is_offered_once()
    {
        const string saved = "Account Number: 1\nSWIFT Code: DEMOHKHH\nSupported Currencies: HKD, USD";
        var doc = "Account Number: 1\nSWIFT/BIC: DEMOHKHH\nCountry/Region: Hong Kong (China)\nCurrency: USD\nBank Country: Hong Kong";
        var cmp = SupplierEnrichment.Compare(saved, doc);
        Assert.Equal(new[] { "Country/Region" }, cmp.Added.Select(a => a.Label));   // USD is kept already; "Bank Country" is the engine's guess
        Assert.False(SupplierEnrichment.Compare(saved + "\nCountry/Region: Hong Kong (China)", doc).Any);
    }

    [Fact]
    public void A_new_bank_line_is_added_and_shown_green()
    {
        var doc = "Account Number: 5550001234\nSWIFT/BIC: DEMOCNBJXXX\nBranch Code: 368\nBank Code / Clearing No.: 003";
        var cmp = SupplierEnrichment.Compare(Saved, doc);
        Assert.False(cmp.HasChanged);
        Assert.Equal(new[] { "Branch Code", "Bank Code / Clearing No." }, cmp.Added.Select(a => a.Label));
        var merged = SupplierEnrichment.Merge(Saved, cmp);
        Assert.EndsWith("Branch Code: 368\nBank Code / Clearing No.: 003", merged);
        var marks = SupplierEnrichment.Mark(Saved, merged);
        Assert.Equal(new[] { "Branch Code: 368", "Bank Code / Clearing No.: 003" }, marks.Where(m => m.Marked).Select(m => m.Text));
        Assert.StartsWith("Beneficiary Name: DEMO TRADING", marks[0].Text);
        Assert.False(marks[0].Marked);
    }

    [Fact]
    public void A_note_about_a_code_is_not_the_code()
    {
        var saved = "Account Number: 5550001234\nBranch Code: 368";
        var doc = "Account Number: 5550001234\nBranch Code: 368\nBranch Code Note: Payers paying from other banks do not need it";
        Assert.Equal("l:BRANCHCODENOTE", SupplierEnrichment.KeyOf("Branch Code Note"));
        Assert.False(SupplierEnrichment.IsRoutingLabel("Branch Code Note"));
        Assert.False(SupplierEnrichment.Compare(saved, doc).Any);
    }

    [Fact]
    public void A_changed_value_gives_the_updated_version_with_the_changed_characters_marked()
    {
        var doc = "Account Number: 5550001234\nIntermediary Bank SWIFT/BIC: SMPLUS44XXX";
        var cmp = SupplierEnrichment.Compare(Saved, doc);
        Assert.True(cmp.HasChanged);
        Assert.Equal("SMPLUS44XXX", cmp.Changed[0].Document.Value);
        var merged = SupplierEnrichment.Merge(Saved, cmp);
        Assert.Contains("Intermediary SWIFT: SMPLUS44XXX", merged);       // the saved label, the document's value
        Assert.DoesNotContain("SMPLUS33XXX", merged);
        var marked = SupplierEnrichment.Mark(Saved, merged).Where(m => m.Marked).Select(m => m.Text).ToList();
        Assert.Equal("44", string.Concat(marked));                       // only the changed characters
        Assert.Equal("SMPLUS33XXX", SupplierEnrichment.IntermediarySwift(Saved));
    }

    [Fact]
    public void A_bank_named_in_Chinese_is_not_compared_with_its_English_name()
    {
        var cmp = SupplierEnrichment.Compare("Beneficiary Bank: The Bank of Demo Asia, Limited\nAccount Number: 1", "Beneficiary Bank: 東亞銀行有限公司\nAccount Number: 1");
        Assert.False(cmp.Any);
    }

    [Fact]
    public void A_line_kept_elsewhere_in_the_supplier_is_not_new()
    {
        var cmp = SupplierEnrichment.Compare("Account Number: 1", "Account Number: 1\nIFSC Code: DEMO0000042", "Bank info: IFSC Code DEMO0000042");
        Assert.False(cmp.Any);
    }

    [Fact]
    public void What_Claude_finds_missing_but_the_supplier_has_saved_is_already_saved()
    {
        const string saved = "Account Number: 1\nBank Code: 003\nBranch Code: 368\nCurrency: USD";
        Assert.True(SupplierEnrichment.IsSaved("368", saved));
        Assert.True(SupplierEnrichment.IsSaved("USD", saved));
        Assert.False(SupplierEnrichment.IsSaved("369", saved));
        Assert.False(SupplierEnrichment.IsSaved("36", saved));        // a short value must be a whole saved value
        Assert.True(SupplierEnrichment.IsSaved("CITIUS33XXX", "Intermediary SWIFT: CITIUS33"));
        Assert.True(SupplierEnrichment.IsSaved("UTIB0000042", "Account Number: 1", "Bank info: IFSC UTIB0000042"));
    }
}
