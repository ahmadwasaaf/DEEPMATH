using BatchStudio.Core.Analysis;

namespace BatchStudio.Core.Tests;

public class ClaudeReviewTests
{
    // the shape of Claude Code's answer (--output-format json) for a payment-provider letter like TESTS 43 (made-up values)
    private const string Tests43 = @"{""type"": ""result"", ""is_error"": false, ""duration_ms"": 11215, ""result"": ""{\""verdict\"": \""issues\"", \""findings\"": [{\""field\"": \""bank_details.Beneficiary Bank Address\"", \""engine\"": \""Unit 9, 3/F, Demo Plaza, 1 Sample Road, Kowloon, Hong Kong\"", \""document\"": \""FLOOR 32, DEMO BANK BUILDING, 4-4A EXAMPLE ROAD\"", \""kind\"": \""junk\"", \""confidence\"": \""medium\"", \""note\"": \""The engine used the payment provider's address from the footer.\""}, {\""field\"": \""bank_details.Branch Code\"", \""engine\"": \""\"", \""document\"": \""368\"", \""kind\"": \""missing\"", \""confidence\"": \""high\"", \""note\"": \""The Branch Code row shows 368.\""}, {\""field\"": \""bank_details.Currencies\"", \""engine\"": \""\"", \""document\"": \""USD\"", \""kind\"": \""missing\"", \""confidence\"": \""high\"", \""note\"": \""The Acceptable Currencies box lists USD.\""}, {\""field\"": \""bank_details.Note\"", \""engine\"": \""Only SWIFT(T/T TS/RTGS(HK I 1\"", \""document\"": \""Only SWIFT(T/T) or CHATS/RTGS(HK Local) payments are supported by the following account.\"", \""kind\"": \""wrong\"", \""confidence\"": \""high\"", \""note\"": \""Cut and garbled.\""}], \""summary\"": \""The bank address came from the payment provider's footer; branch code and currency are missing.\""}""}";

    [Fact]
    public void The_answer_of_Claude_Code_is_read_finding_by_finding()
    {
        var r = ClaudeReview.Parse(Tests43);
        Assert.True(r.Ok);
        Assert.Equal("issues", r.Verdict);
        Assert.Equal(4, r.Findings.Count);
        var addr = r.Findings[0];
        Assert.Equal("junk", addr.Kind);
        Assert.StartsWith("FLOOR 32, DEMO BANK", addr.Document);
        Assert.True(addr.IsBank);
        Assert.Contains(r.Findings, f => f.Document == "368" && f.Kind == "missing" && f.Confidence == "high");
        Assert.Contains(r.Findings, f => f.Document == "USD");
        Assert.True(r.HoldsBank);
    }

    [Fact]
    public void An_answer_in_a_code_block_and_an_agreement_are_read()
    {
        var r = ClaudeReview.Parse("Here it is:\n```json\n{\"verdict\":\"ok\",\"findings\":[],\"summary\":\"All match.\"}\n```");
        Assert.True(r.Ok);
        Assert.Empty(r.Findings);
        Assert.False(r.HoldsBank);
        Assert.Equal("All match.", r.Summary);
    }

    [Fact]
    public void An_error_or_no_answer_is_not_a_review()
    {
        Assert.False(ClaudeReview.Parse("{\"type\":\"result\",\"is_error\":true,\"result\":\"Not logged in\"}").Ok);
        Assert.False(ClaudeReview.Parse("I could not open the file.").Ok);
    }

    [Fact]
    public void Only_sure_banking_differences_hold_the_row()
    {
        var r = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":[{\"field\":\"company_address\",\"engine\":\"\",\"document\":\"Room 5\",\"kind\":\"missing\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Account Number\",\"engine\":\"123\",\"document\":\"128\",\"kind\":\"wrong\",\"confidence\":\"low\"}]}");
        Assert.Equal(2, r.Findings.Count);
        Assert.False(r.HoldsBank);          // the address is not banking; the account difference is unclear (low)
        Assert.Equal("Company address", ClaudeReview.FieldLabel("company_address"));
        Assert.Equal("Branch Code", ClaudeReview.FieldLabel("bank_details.Branch Code"));
    }

    [Fact]
    public void The_engine_reading_goes_to_Claude_as_json()
    {
        var j = ClaudeReview.EngineJson(new AnalysisResult { CompanyName = "义乌 TEST CO., LTD", Bank = "Account Number: 1\nSWIFT: ABCDCNBJ" });
        Assert.Contains("\"company_name\": \"义乌 TEST CO., LTD\"", j);
        Assert.Contains("SWIFT: ABCDCNBJ", j);
        Assert.Contains("document.jpeg", ClaudeReview.Prompt("document.jpeg"));
    }

    [Fact]
    public void Online_research_of_a_new_supplier_is_read_and_never_banking()
    {
        var r = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":["
            + "{\"field\":\"native_name\",\"value\":\"示例阀门有限公司\",\"source\":\"suggested_translation\",\"url\":\"\"},"
            + "{\"field\":\"address\",\"value\":\"22 Demo Street, Kowloon\",\"source\":\"online\",\"url\":\"https://example.com/about\"},"
            + "{\"field\":\"bank_details.SWIFT\",\"value\":\"DEMOHKHH\",\"source\":\"online\"}]}");
        Assert.True(r.Ok);
        Assert.Equal(3, r.Research.Count);                       // a banking "finding" from the web is dropped
        Assert.Equal("unknown", r.Research[2].Value);            // 0.54.0: no status given -> "unknown"
        Assert.Equal("status", r.Research[2].Field);
        Assert.True(r.Research[0].IsSuggestion);
        Assert.Equal("https://example.com/about", r.Research[1].Url);
        Assert.Contains("native_name", ClaudeReview.ResearchPrompt("document.pdf"));
        Assert.Contains("document.pdf", ClaudeReview.ResearchPrompt("document.pdf"));
        Assert.DoesNotContain("native_name", ClaudeReview.Prompt("document.pdf"));
    }

    [Fact]
    public void A_new_supplier_as_Claude_approves_it()
    {
        var r = new AnalysisResult
        {
            CompanyName = "DEMO RIVER CO., LTD.",
            Address = "20/F, DEMO TOWER, 1 SAMPLE STREET",
            Bank = "Beneficiary Name: DEMO RIVER CO., LTD.\nAccount Number: 3970000001\nBeneficiary Bank Address: Unit 9, Provider Plaza\nSWIFT/BIC: DEMOHKHX\nBranch Code: 39",
        };
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Branch Code\",\"engine\":\"39\",\"document\":\"391\",\"kind\":\"wrong\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Bank Code\",\"engine\":\"\",\"document\":\"006\",\"kind\":\"missing\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Beneficiary Bank Address\",\"engine\":\"Unit 9, Provider Plaza\",\"document\":\"\",\"kind\":\"junk\",\"confidence\":\"high\"},"
            + "{\"field\":\"business_category\",\"engine\":\"Valves\",\"document\":\"\",\"kind\":\"junk\",\"confidence\":\"high\"}],"
            + "\"research\":[{\"field\":\"native_name\",\"value\":\"示例河流有限公司\",\"source\":\"suggested_translation\"},"
            + "{\"field\":\"address\",\"value\":\"Somewhere online\",\"source\":\"online\"},"
            + "{\"field\":\"activities\",\"value\":\"شركة تجريبية لتوريد الصمامات.\",\"source\":\"online\"},"
            + "{\"field\":\"contact\",\"value\":\"Tel 000-111\",\"source\":\"online\"}]}");
        var f = ClaudeFinal.From(r, rv);
        Assert.Contains("Branch Code: 391", f.Bank);
        Assert.DoesNotContain("Branch Code: 39\n", f.Bank + "\n");
        Assert.Contains("Bank Code: 006", f.Bank);
        Assert.DoesNotContain("Provider Plaza", f.Bank);           // junk removed
        Assert.Contains("Account Number: 3970000001", f.Bank);
        Assert.Equal("示例河流有限公司", f.LocalName);               // online / suggested: only into the empty field
        Assert.Equal("20/F, DEMO TOWER, 1 SAMPLE STREET", f.Address); // the document's address is kept
        Assert.Equal("شركة تجريبية لتوريد الصمامات.\nTel 000-111\n■ تنبيهات | Warnings\n" + ClaudeFinal.SuggestedNameWarning, f.Activity);   // 0.61.0 (R21)
        Assert.True(rv.HoldsBank);                                 // a routing value (branch code) differs
    }

    [Fact]
    public void A_missing_beneficiary_is_the_supplier_name_too()
    {
        var r = new AnalysisResult { CompanyName = "", Bank = "Account Number: 5550001\nSWIFT/BIC: DEMOHKHX" };
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Beneficiary Name\",\"engine\":\"\",\"document\":\"DEMO SEA GROUP CO., LIMITED\",\"kind\":\"missing\",\"confidence\":\"high\"}]}");
        var f = ClaudeFinal.From(r, rv);
        Assert.Equal("DEMO SEA GROUP CO., LIMITED", f.Name);
        Assert.Contains("Beneficiary Name: DEMO SEA GROUP CO., LIMITED", f.Bank);
        Assert.Contains("company_name", ClaudeReview.Prompt("d.pdf"));
    }

    [Fact]
    public void Section_headings_get_their_english()
    {
        Assert.Equal("■ نبذة عامة | Overview", ActivitySections.Heading("■ نبذة عامة"));
        Assert.Equal("■ النشاط التجاري | Business Activities", ActivitySections.Heading("■ النشاط والمنتجات"));
        Assert.Equal("■ المعايير والشهادات المعلنة | Standards & Certifications", ActivitySections.Heading("■ المعايير والشهادات"));
        Assert.Equal("■ تنبيهات | Warnings", ActivitySections.Heading("■ تنبيهات | Warnings"));
        Assert.Equal("نص عادي", ActivitySections.Heading("نص عادي"));
    }

    [Fact]
    public void Junk_with_the_documents_value_replaces_the_line()
    {
        var r = new AnalysisResult
        {
            CompanyName = "DEMO LAMP CO., LTD",
            Bank = "Beneficiary Name: DEMO LAMP CO., LTD\nAccount Number: 1234500000\nBeneficiary Bank Address: NO. 1 SAMPLE ROAD, DEMO CITY, 315000 422 aM\nSWIFT/BIC: DEMOCN2NXXX",
        };
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Beneficiary Bank Address\",\"engine\":\"NO. 1 SAMPLE ROAD, DEMO CITY, 315000 422 aM\",\"document\":\"NO. 1 SAMPLE ROAD, DEMO CITY, 315000\",\"kind\":\"junk\",\"confidence\":\"high\"}]}");
        var f = ClaudeFinal.From(r, rv);
        Assert.Contains("Beneficiary Bank Address: NO. 1 SAMPLE ROAD, DEMO CITY, 315000", f.Bank);
        Assert.DoesNotContain("422 aM", f.Bank);
    }

    [Fact]
    public void Only_routing_differences_hold_the_row()
    {
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Payment Service Provider\",\"engine\":\"\",\"document\":\"DEMO PAY\",\"kind\":\"missing\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Note\",\"engine\":\"\",\"document\":\"Charges SHA\",\"kind\":\"missing\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Supported Currencies\",\"engine\":\"\",\"document\":\"USD\",\"kind\":\"missing\",\"confidence\":\"high\"}]}");
        Assert.Equal(3, rv.Findings.Count);
        Assert.False(rv.HoldsBank);
    }

    [Fact]
    public void Registry_name_category_summary_first_and_account_without_spaces()
    {
        var r = new AnalysisResult
        {
            CompanyName = "DEMO XIN TRADING CO LIMITED",
            Bank = "Beneficiary Name: DEMO XIN TRADING CO LIMITED\nAccount Number: NRA3308 0020 20100007 2275\nIntermediary Bank: DEMO BANK N.A., NEW YORK\nIntermediary SWIFT (11 Characters): DEMOUS33XXX",
            Activity = "Trading (from the document)",
        };
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Account Number\",\"engine\":\"NRA3308 0020 20100007 2275\",\"document\":\"NRA3308 0020 2010 0007 2275\",\"kind\":\"wrong\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Intermediary SWIFT (11 Characters)\",\"engine\":\"DEMOUS33XXX\",\"document\":\"DEMOUS33XX\",\"kind\":\"wrong\",\"confidence\":\"high\",\"note\":\"invalid in the document (10 characters)\"}],"
            + "\"research\":[{\"field\":\"contact\",\"value\":\"Tel 000\",\"source\":\"online\"},"
            + "{\"field\":\"native_name\",\"value\":\"示範貿易有限公司\",\"source\":\"registry\",\"url\":\"https://www.cr.gov.hk\",\"note\":\"a directory writes 示範亞貿易有限公司\"},"
            + "{\"field\":\"activities\",\"value\":\"شركة تجارية خاصة.\",\"source\":\"online\"},"
            + "{\"field\":\"category\",\"value\":\"General Trading - Import & Export | تجارة عامة\",\"source\":\"online\"}]}");
        var f = ClaudeFinal.From(r, rv);
        Assert.Contains("Account Number: NRA33080020201000072275", f.Bank);   // no spaces, every character kept
        Assert.Contains("DEMOUS33XXX", f.Bank);                                // the document's invalid SWIFT is not copied
        Assert.Equal("示範貿易有限公司", f.LocalName);
        Assert.Equal("registry", f.NativeSource);
        Assert.Equal("a directory writes 示範亞貿易有限公司", rv.Research.First(x => x.Field == "native_name").Note);
        Assert.Equal("شركة تجارية خاصة.\nTrading (from the document)\nTel 000", f.Activity);   // summary first, contact last
        Assert.StartsWith("General Trading", f.Category);
        Assert.Contains("Categories:", ClaudeReview.ResearchPrompt("document.jpeg", ["Agriculture & Irrigation | الزراعة والري"]));
        Assert.Contains("- Agriculture & Irrigation | الزراعة والري", ClaudeReview.ResearchPrompt("document.jpeg", ["Agriculture & Irrigation | الزراعة والري"]));
    }

    [Fact]
    public void Name_corrected_in_both_places_translation_added_and_unconfirmed_research_marked()
    {
        var r = new AnalysisResult
        {
            CompanyName = "WOCX DEMO LIMITED",
            Address = "FLAT 1 DEMO HOUSE",
            Bank = "Beneficiary Name: WOCX DEMO LIMITED\nAccount Number: NRA100200300\nNotes: 示例说明不收款",
        };
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Beneficiary Name\",\"engine\":\"WOCX DEMO LIMITED\",\"document\":\"WDCX DEMO LIMITED\",\"kind\":\"wrong\",\"confidence\":\"high\"}],"
            + "\"translations\":[{\"label\":\"bank_details.Notes\",\"text\":\"Sample note: payments not accepted\"}],"
            + "\"research\":[{\"field\":\"native_name\",\"value\":\"示範有限公司\",\"source\":\"online\",\"confirmed\":false},"
            + "{\"field\":\"address\",\"value\":\"Somewhere else\",\"source\":\"online\",\"confirmed\":true},"
            + "{\"field\":\"category\",\"value\":\"General Trading\",\"source\":\"registry\"}]}");
        var f = ClaudeFinal.From(r, rv);
        Assert.Equal("WDCX DEMO LIMITED", f.Name);                 // the supplier's name follows the beneficiary
        Assert.Contains("Beneficiary Name: WDCX DEMO LIMITED", f.Bank);
        Assert.Contains("Notes: 示例说明不收款\nNotes (translation): Sample note: payments not accepted", f.Bank);
        Assert.Equal("FLAT 1 DEMO HOUSE", f.Address);              // the document's address is never replaced
        Assert.Contains("native_name", f.Unconfirmed);
        Assert.DoesNotContain("category", f.Unconfirmed);          // a registry is confirmed
        Assert.Contains("former", ClaudeReview.ResearchPrompt("document.png"));
        Assert.Contains("translations", ClaudeReview.Prompt("document.png"));
    }

    [Fact]
    public void A_company_not_active_in_the_registry_is_reported()
    {
        var rv = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":["
            + "{\"field\":\"status\",\"value\":\"Lapsed\",\"source\":\"registry\",\"url\":\"https://example.org/x\"}]}");
        Assert.NotNull(rv.ClosedStatus);
        Assert.Equal("Lapsed", rv.ClosedStatus!.Value);
        Assert.True(ClaudeReview.IsClosedStatus("注销"));
        Assert.False(ClaudeReview.IsClosedStatus("active"));
        Assert.False(ClaudeReview.IsClosedStatus("存续"));
        var ok = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":[{\"field\":\"status\",\"value\":\"active\",\"source\":\"registry\"}]}");
        Assert.Null(ok.ClosedStatus);
        Assert.Contains("deregistered", ClaudeReview.ResearchPrompt("document.png"));
    }

    [Fact]
    public void Saved_leads_translation_rule_and_not_found()
    {
        Assert.False(ClaudeFinal.MostlyChinese("Mainland China (中国大陆)"));
        Assert.True(ClaudeFinal.MostlyChinese("打款的资金用途写货款（Payment for goods），或者不写"));
        var p = ClaudeReview.ResearchPrompt("document.png", null, "Chinese Name: 示范贸易有限责任公司");
        Assert.Contains("ALREADY SAVED", p);
        Assert.Contains("WITHOUT LOSING ANY FACT", p);
        Assert.Contains("never transliterated", p);
        Assert.Contains("breaks the activities", p);
        Assert.DoesNotContain("contact|", ClaudeReview.ResearchPrompt("document.png"));
        Assert.Contains("示范贸易有限责任公司", p);
        Assert.DoesNotContain("ALREADY SAVED", ClaudeReview.ResearchPrompt("document.png"));
        var rv = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":[{\"field\":\"status\",\"value\":\"not found\",\"source\":\"online\"}]}");
        Assert.True(rv.NotFoundAnywhere);
        Assert.Null(rv.ClosedStatus);
        var r = new AnalysisResult { Bank = "Account Number: 123", Activity = "Bank info: Business Account; accepts SWIFT" };
        Assert.Contains("Business Account", ClaudeReview.EngineJson(r));
    }

    [Fact]
    public void Profile_prompt_and_english_address()
    {
        var p = ClaudeReview.ProfilePrompt("DEMO TRADING CO.,LTD", "Chinese Name: 示范贸易有限责任公司");
        Assert.Contains("NO document", p);
        Assert.Contains("ALREADY SAVED", p);
        Assert.Contains("ENGLISH / Latin letters only", p);
        var rv = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":["
            + "{\"field\":\"address\",\"value\":\"黄河北路, 天元区 (Huanghe North Road, Tianyuan District)\",\"source\":\"online\"},"
            + "{\"field\":\"native_name\",\"value\":\"示范贸易有限责任公司\",\"source\":\"registry\"}]}");
        Assert.Equal("Huanghe North Road, Tianyuan District", rv.Research.Single(x => x.Field == "address").Value);
        var only = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":[{\"field\":\"address\",\"value\":\"黄河北路\",\"source\":\"online\"}]}");
        Assert.Empty(only.Research);
    }

    [Fact]
    public void Registration_status_is_one_of_the_list()
    {
        Assert.Equal("Active", RegistrationStatus.Normalize("active (开业 / 存续)"));
        Assert.Equal("Active", RegistrationStatus.Normalize("存续"));
        Assert.Equal("Not found online", RegistrationStatus.Normalize("not found"));
        Assert.Equal("Deregistered", RegistrationStatus.Normalize("注销"));
        Assert.Equal("Revoked", RegistrationStatus.Normalize("吊销，未注销"));
        Assert.Equal("Lapsed", RegistrationStatus.Normalize("LAPSED"));
        Assert.Equal("Lapsed", RegistrationStatus.Normalize("inactive"));
        Assert.Null(RegistrationStatus.Normalize(""));
        Assert.Equal("Dormant", RegistrationStatus.Normalize("dormant"));            // 0.58.0
        Assert.True(RegistrationStatus.IsWarning("Dormant"));
        Assert.False(RegistrationStatus.IsWarning("Active"));
    }

    [Fact]
    public void A_latin_native_name_is_dropped_and_dormant_is_flagged()
    {
        // 0.58.0 (R17 / R18): a UK company's "native name" is its English name; dormant + a strike-off notice holds the row
        var rv = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":["
            + "{\"field\":\"native_name\",\"value\":\"DEMO WORLD TRADE CO., LTD\",\"source\":\"registry\"},"
            + "{\"field\":\"native_name\",\"value\":\"演示貿易有限公司\",\"source\":\"registry\"},"
            + "{\"field\":\"status\",\"value\":\"active\",\"source\":\"registry\",\"note\":\"dormant accounts; strike-off notice 2025-02-25, discontinued\"}]}");
        Assert.Equal("演示貿易有限公司", rv.Research.Single(x => x.Field == "native_name").Value);
        Assert.NotNull(rv.DormantOrStrikeOff);
        Assert.Null(rv.ClosedStatus);
    }

    [Fact]
    public void A_denied_strike_off_notice_is_not_dormant()
    {
        // 0.61.0 (B14): "No strike-off notice was found" is not a strike-off notice
        var rv = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":["
            + "{\"field\":\"status\",\"value\":\"active\",\"source\":\"online\",\"note\":\"Directories list it as Live. No strike-off notice found.\"}]}");
        Assert.Null(rv.DormantOrStrikeOff);
    }

    [Fact]
    public void A_missing_bank_line_goes_in_its_place()
    {
        // 0.61.0 (B15): the account and the bank Claude adds are not put at the end
        var r = new AnalysisResult { CompanyName = "DEMO CO., LIMITED",
            Bank = "Beneficiary Name: DEMO CO., LIMITED\nBeneficiary Bank Address: NO.1 DEMO ROAD\nBeneficiary Bank SWIFT/BIC: DEMOCNSHXXX" };
        var rv = ClaudeReview.Parse("{\"verdict\":\"issues\",\"findings\":["
            + "{\"field\":\"bank_details.Account Number\",\"engine\":\"\",\"document\":\"NRA5550001\",\"kind\":\"missing\",\"confidence\":\"high\"},"
            + "{\"field\":\"bank_details.Beneficiary Bank\",\"engine\":\"\",\"document\":\"DEMO COMMERCIAL BANK\",\"kind\":\"missing\",\"confidence\":\"high\"}]}");
        var lines = ClaudeFinal.From(r, rv).Bank.Split('\n');
        Assert.StartsWith("Account Number:", lines[1]);
        Assert.StartsWith("Beneficiary Bank:", lines[2]);
        Assert.StartsWith("Beneficiary Bank Address:", lines[3]);
    }

    [Fact]
    public void A_suggested_chinese_name_adds_a_warning()
    {
        // 0.61.0 (R21): the guessed name stays in its field and the supplier is asked for the real one
        var r = new AnalysisResult { CompanyName = "DEMO ELECTRONIC CO., LIMITED", Bank = "Account Number: 123456789" };
        var rv = ClaudeReview.Parse("{\"verdict\":\"ok\",\"findings\":[],\"research\":["
            + "{\"field\":\"native_name\",\"value\":\"演示電子有限公司\",\"source\":\"suggested_translation\"},"
            + "{\"field\":\"activities\",\"value\":\"■ نبذة عامة | Overview\\nشركة تجريبية.\",\"source\":\"online\"}]}");
        var f = ClaudeFinal.From(r, rv);
        Assert.Equal("演示電子有限公司", f.LocalName);
        Assert.Contains("■ تنبيهات | Warnings\n" + ClaudeFinal.SuggestedNameWarning, f.Activity);
    }

    [Fact]
    public void A_warning_goes_into_the_warnings_section()
    {
        var a = "■ نبذة عامة | Overview\nنص.\n■ تنبيهات | Warnings\nتنبيه أول.\nBank info: X";
        Assert.Equal("■ نبذة عامة | Overview\nنص.\n■ تنبيهات | Warnings\nتنبيه أول.\nتنبيه ثان.\nBank info: X",
            ActivitySections.AddWarning(a, "تنبيه ثان."));
    }

    [Fact]
    public void A_name_cut_short_by_the_form_is_the_same_supplier()
    {
        // 0.62.0 (B19): "... Trading Limite" (the form's field was too short) is "... TRADING LIMITED"
        double same = AnalysisMatcher.Similarity(AnalysisMatcher.NormalizeName("Demoba International Trading Limite"),
                                                 AnalysisMatcher.NormalizeName("DEMOBA INTERNATIONAL TRADING LIMITED"));
        Assert.True(same >= AnalysisMatcher.SameNameScore, same.ToString());
        double other = AnalysisMatcher.Similarity(AnalysisMatcher.NormalizeName("Lunaro International Trading Limite"),
                                                  AnalysisMatcher.NormalizeName("DEMOBA INTERNATIONAL TRADING LIMITED"));
        Assert.True(other < AnalysisMatcher.SameNameScore, other.ToString());
    }
}
