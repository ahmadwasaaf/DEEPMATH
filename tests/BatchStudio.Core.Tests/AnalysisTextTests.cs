using BatchStudio.Core.Analysis;
using Xunit;

namespace BatchStudio.Core.Tests;

public class AnalysisTextTests
{
    [Fact]
    public void Text_has_the_engine_layout_and_v16_block()
    {
        var line = """{"file":"C:\\docs\\12000.png","name":"12000.png","ok":true,"amount":12000,"company_name":"ACME CO., LTD","company_address":"Yiwu","bank_details":"Beneficiary Name: ACME\nSWIFT: ABCDCNBJ","identifiers":{"account":["123"]},"notes":["swift_check","v16_filled"],"v16":{"changes":["swift ABCDCNBJ from extra OCR"],"checks":{"swift":"ok"}},"seconds":3.2}""";
        var r = AnalysisResult.Parse(line)!;
        var t = AnalysisText.TextOf(r, "DEEPMATH-ANALYZE 2.1", new DateTime(2026, 11, 17, 15, 0, 0));
        Assert.Contains("DEEPMATH analysis - 12000.png", t);
        Assert.Contains("Amount (from file name): 12000", t);
        Assert.Contains("--- Banking details ---\r\nBeneficiary Name: ACME", t);
        Assert.Contains("account: 123", t);
        Assert.Contains("- Check against the document before approving", t);
        Assert.Contains("--- What the engine did ---\r\n- swift ABCDCNBJ from extra OCR\r\n- check swift: ok", t);
        Assert.Contains("Time: 3.2s\r\n", t);
        Assert.Contains("--- Engine output (as returned) ---", t);
        Assert.Contains("\"company_address\": \"Yiwu\"", t);
        Assert.DoesNotContain("--- What DEEPMATH shows in Review ---", t);
        var withReview = AnalysisText.TextOf(r, "v", DateTime.Now, ["Status: Known supplier"]);
        Assert.Contains("--- What DEEPMATH shows in Review ---\r\nStatus: Known supplier", withReview);
    }

    [Fact]
    public void Document_total_is_read_and_written()
    {
        var line = """{"file":"x\\9000.pdf","name":"9000.pdf","ok":true,"amount":9000,"company_name":"ACME","bank_details":"Currency: USD","document_amount":10000.5,"document_currency":"EUR","notes":["currency_differs"],"identifiers":{"intermediary_swift":["GCLBUS33XXX"]}}""";
        var r = AnalysisResult.Parse(line)!;
        Assert.Equal(10000.5m, r.DocumentAmount);
        Assert.Equal("EUR", r.DocumentCurrency);
        var t = AnalysisText.TextOf(r, "v", DateTime.Now);
        Assert.Contains("Total in the document: EUR 10,000.5", t);
        Assert.Contains("- The document's currency is not the account's currency", t);
        Assert.Contains("intermediary_swift: GCLBUS33XXX", t);
        Assert.Empty(r.AccountIds);
    }
}

public class AnalysisCategoryTests
{
    private static readonly List<BatchStudio.Core.Invoices.CategoryInfo> Cats =
    [
        new("C1", "General Trading - Import & Export | تجارة عامة - استيراد وتصدير السلع", true),
        new("C2", "Industrial Fasteners & Hardware | مسامير ومعدات صناعية", true),
        new("C3", "Auto Spare Parts | قطع غيار سيارات", true),
    ];

    [Fact]
    public void Closest_category_else_general_trading()
    {
        Assert.Equal(Cats[1].Text, AnalysisRecords.CategoryFor("Industrial fasteners and maintenance components", Cats));
        Assert.Equal(Cats[0].Text, AnalysisRecords.CategoryFor("Precision motion control assemblies", Cats));
        Assert.Equal(Cats[0].Text, AnalysisRecords.CategoryFor("", Cats));
    }

    [Fact]
    public void Contact_goes_into_the_activities()
    {
        // 0.57.0 (B10): the address field keeps the address; phone / e-mail go into Company's Activities
        var r = new AnalysisResult { CompanyName = "X", Address = "1 Road", Contact = "Tel: 123456789 · Email: a@b.com", Activity = "Lamps" };
        var v = AnalysisRecords.NewSupplier(["ID", "Supplier Name (English)", "Company Address", "Company’s Activities"], "S1", r, null, null, null);
        Assert.Equal("Company Address: 1 Road", v[2]);
        Assert.Equal("Lamps\nTel: 123456789\nEmail: a@b.com", v[3]);
        // a sheet without an Activities column keeps them under the address
        var w = AnalysisRecords.NewSupplier(["ID", "Supplier Name (English)", "Company Address"], "S1", r, null, null, null);
        Assert.Equal("Company Address: 1 Road\nTel: 123456789\nEmail: a@b.com", w[2]);
    }

    [Fact]
    public void Company_address_label_written_once()
    {
        var r = new AnalysisResult { CompanyName = "X", Address = "Company Address: 2 Road" };
        var v = AnalysisRecords.NewSupplier(["ID", "Supplier Name (English)", "Company Address"], "S1", r, null, null, null);
        Assert.Equal("Company Address: 2 Road", v[2]);
    }
}

public class SwiftCompareTests
{
    [Fact]
    public void O_and_zero_are_one_in_the_location_part()
    {
        Assert.True(AnalysisMatcher.SameSwift("BHMBHKHOXXX", "BHMBHKH0XXX"));
        Assert.True(AnalysisMatcher.SameSwift("BEASHKHH", "BEASHKHHXXX"));
        Assert.False(AnalysisMatcher.SameSwift("BOFAUS3N", "B0FAUS3N"));        // the bank part never
        Assert.Equal("ICICINBBCTS", AnalysisMatcher.SwiftIn("Beneficiary Name: X\nIntermediary SWIFT: CITIUS33\nSWIFT CODE: ICICINBBCTS"));
    }
}

public class CandidateTests
{
    [Fact]
    public void Candidates_and_payment_notes_are_read_and_written_apart()
    {
        var line = """{"file":"x.pdf","name":"x.pdf","ok":true,"company_name":"V","bank_details":"Beneficiary Name: V","conflicts":[{"code":"conflicting_instructions","detail":"A / B"}],"bank_candidates":[{"account":"HK-EUR-1","currency":"EUR","swift":"VTPBHKHHXXX","bank":"T BANK","where":"Instruction A"}],"transaction_instructions":["Mandatory payment reference: PO-1"]}""";
        var r = AnalysisResult.Parse(line)!;
        Assert.Single(r.Candidates);
        Assert.Equal("HK-EUR-1 · EUR · VTPBHKHHXXX · T BANK - Instruction A", r.Candidates[0].ToString());
        var t = AnalysisText.TextOf(r, "v", DateTime.Now);
        Assert.Contains("--- Unverified bank candidates (never chosen automatically) ---\r\n- HK-EUR-1", t);
        Assert.Contains("--- This payment only (not saved with the supplier) ---\r\n- Mandatory payment reference: PO-1", t);
        Assert.DoesNotContain("PO-1", r.Bank);
    }

    [Fact]
    public void The_safe_cleaning_marker_is_not_a_remark()
    {
        var line = """{"file":"x\\60000.PNG","name":"60000.PNG","ok":true,"amount":60000,"company_name":"ACME","bank_details":"Branch Code: 863","notes":["ocr_cleaned","ocr_clean_safe"]}""";
        var t = AnalysisText.TextOf(AnalysisResult.Parse(line)!, "v", DateTime.Now);
        Assert.Contains("- Extra characters read from the photo were removed", t);
        Assert.DoesNotContain("- ocr_clean_safe", t);
    }

    [Fact]
    public void The_report_is_in_stages_with_the_raw_text_first()
    {
        var r = AnalysisResult.Parse("""{"file":"x\\5000.jpg","name":"5000.jpg","ok":true,"amount":5000,"company_name":"DEMO CO","bank_details":"Account Number: 123","raw_text":"BENEFICIARY: DEMO CO\nA/C NO: 123","identifiers":{"account":["123"]},"notes":[],"seconds":2}""")!;
        var t = AnalysisText.TextOf(r, "v", DateTime.Now, ["Status: New supplier"], ["Claude review: agrees (8.0 s)"], ["--- Banking details ---", "Account Number: 123"]);
        int s1 = t.IndexOf("===== STAGE 1 - Raw text read by the engine (unchanged) =====\r\nBENEFICIARY: DEMO CO\r\nA/C NO: 123");
        int s2 = t.IndexOf("===== STAGE 2 - Engine extraction =====");
        int s3 = t.IndexOf("===== STAGE 3 - Engine checks and corrections =====");
        int s4 = t.IndexOf("===== STAGE 4 - Claude review =====\r\nClaude review: agrees");
        int s5 = t.IndexOf("===== STAGE 5 - Against the saved suppliers =====");
        int s6 = t.IndexOf("===== STAGE 6 - Final data in the form =====");
        Assert.True(s1 >= 0 && s1 < s2 && s2 < s3 && s3 < s4 && s4 < s5 && s5 < s6);
        Assert.Contains("\"raw_text\": \"(stage 1)\"", t);          // not twice
    }
}
