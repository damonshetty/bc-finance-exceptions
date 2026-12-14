using BcExceptions.Domain;
using BcExceptions.Etl;
using BcExceptions.Telemetry;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BcExceptions.Tests;

public class EtlTests
{
    static IReadOnlyList<FinanceException> Gold => Fixture.Exceptions;
    static SilverData Silver => Fixture.Result.Silver;

    [Fact]
    public void Bronze_is_deliberately_messy()
    {
        var dir = Path.Combine(Fixture.TempDir(), "bronze");
        BcExceptions.Data.SyntheticBronze.Write(dir);
        var inv = File.ReadAllText(Path.Combine(dir, "vendor_invoices.json"));
        Assert.Contains("\"£", inv);                 // pound-prefixed string amounts
        Assert.Contains("TBC", inv);                 // a bad amount
        Assert.Contains("\"company\": \"nwu\"", inv);  // inconsistent entity casing
        Assert.Contains("line_id,company,date,amount,reference", File.ReadAllText(Path.Combine(dir, "bank_lines.csv")));
    }

    [Theory]
    [InlineData("12500", 12500.00)]
    [InlineData("12,500.00", 12500.00)]
    [InlineData("£12,500.00", 12500.00)]
    [InlineData("-18450.00", -18450.00)]
    public void Silver_parses_every_amount_format(string raw, double expected) =>
        Assert.Equal((decimal)expected, SilverTransformer.Money(raw));

    [Theory]
    [InlineData("TBC")]
    [InlineData("")]
    [InlineData(null)]
    public void Silver_rejects_unparseable_amounts(string? raw) => Assert.Null(SilverTransformer.Money(raw));

    [Theory]
    [InlineData("2026-11-03")]
    [InlineData("03/11/2026")]
    [InlineData("3 Nov 2026")]
    public void Silver_parses_every_date_format_as_uk_dates(string raw) => Assert.Equal(new DateOnly(2026, 11, 3), SilverTransformer.Date(raw));

    [Fact]
    public void Silver_rejects_impossible_dates() => Assert.Null(SilverTransformer.Date("31/02/2026"));

    [Fact]
    public void Silver_quarantines_the_two_bad_rows_instead_of_dropping_them()
    {
        Assert.Equal(2, Silver.Rejected.Count);
        Assert.Contains(Silver.Rejected, r => r.Source == "vendor_invoices" && r.RowKey == "PI-CEI-29901" && r.Reason.Contains("amount"));
        Assert.Contains(Silver.Rejected, r => r.Source == "gl_entries" && r.RowKey == "GL-CEI-999999" && r.Reason.Contains("date"));
        Assert.DoesNotContain(Silver.Invoices, i => i.InvoiceId == "PI-CEI-29901");
    }

    [Fact]
    public void Silver_normalises_entity_codes()
    {
        var all = Silver.Invoices.Select(i => i.Entity).Concat(Silver.PurchaseOrders.Select(p => p.Entity)).Concat(Silver.BankLines.Select(b => b.Entity)).Distinct().OrderBy(x => x);
        Assert.Equal(new[] { "CEI", "NWU", "PGN" }, all);
    }

    [Fact]
    public void Gold_publishes_exactly_the_seven_planted_exceptions_in_a_stable_order()
    {
        Assert.Equal(7, Gold.Count);
        Assert.Equal(new[]
        {
            ("EXC-0001", ExceptionTypes.PoInvoiceVariance), ("EXC-0002", ExceptionTypes.PoInvoiceVariance), ("EXC-0003", ExceptionTypes.DuplicateInvoice),
            ("EXC-0004", ExceptionTypes.IntercompanyMismatch), ("EXC-0005", ExceptionTypes.IntercompanyMismatch),
            ("EXC-0006", ExceptionTypes.MissingGoodsReceipt), ("EXC-0007", ExceptionTypes.UnapprovedHighValue),
        }, Gold.Select(g => (g.Id, g.Type)).ToArray());
    }

    [Fact]
    public void Variance_exception_has_exact_figures_and_cites_both_documents()
    {
        var e = Fixture.ForInvoice("PI-NWU-20041");
        Assert.Equal(ExceptionTypes.PoInvoiceVariance, e.Type);
        Assert.Equal(4800.00m, e.AmountAtRisk);
        Assert.Equal("Medium", e.Severity);
        Assert.Equal("52800.00", e.Evidence.Single(v => v.Key == "invoice_amount").Value);
        Assert.Equal("48000.00", e.Evidence.Single(v => v.Key == "po_amount").Value);
        Assert.Equal("4800.00", e.Evidence.Single(v => v.Key == "variance").Value);
        Assert.Equal("10.0", e.Evidence.Single(v => v.Key == "variance_pct").Value);
    }

    [Fact]
    public void Small_variance_over_both_thresholds_is_low_severity_and_flagged() =>
        Assert.Equal("Low", Fixture.ForInvoice("PI-PGN-20042").Severity);

    [Fact]
    public void Variance_within_two_percent_is_not_flagged() =>
        Assert.DoesNotContain(Gold, g => g.Evidence.Any(v => v.RecordId == "PI-CEI-20043"));

    [Fact]
    public void Variance_threshold_boundaries_are_exclusive()
    {
        SilverData One(decimal po, decimal inv) => new(
            new[] { new PurchaseOrder("PO-X-1", "NWU", "V", "Vend", new DateOnly(2026, 1, 1), po, "Released", "a") },
            new[] { new GoodsReceipt("GR-X-1", "PO-X-1", "NWU", new DateOnly(2026, 1, 2), po) },
            new[] { new VendorInvoice("PI-X-1", "NWU", "V", "Vend", "N1", "PO-X-1", new DateOnly(2026, 1, 3), inv, "a", null) },
            Array.Empty<GlEntry>(), Array.Empty<BankLine>(), Array.Empty<RejectedRow>());
        Assert.Empty(GoldDetector.Detect(One(1000m, 1050m)));      // exactly £50 over (5%): not above the £50 limit
        Assert.Empty(GoldDetector.Detect(One(10000m, 10200m)));    // exactly 2% over: not above the 2% limit
        Assert.Single(GoldDetector.Detect(One(10000m, 10200.01m))); // just past both
        Assert.Single(GoldDetector.Detect(One(10000m, 9700m)));     // under-billing is flagged too
    }

    [Fact]
    public void Duplicate_invoice_is_found_across_entities_despite_different_vendor_numbers_names_and_invoice_formatting()
    {
        var e = Gold.Single(g => g.Type == ExceptionTypes.DuplicateInvoice);
        Assert.Equal(new[] { "NWU", "PGN" }, e.Entities);
        Assert.Equal("High", e.Severity);
        Assert.Equal(18450.00m, e.AmountAtRisk);
        Assert.Contains(e.Evidence, v => v.RecordId == "PI-NWU-20051" && v.Field == "vendor_invoice_no" && v.Value == "TVC-77231");
        Assert.Contains(e.Evidence, v => v.RecordId == "PI-PGN-20052" && v.Field == "vendor_invoice_no" && v.Value == "tvc 77231");
        Assert.Equal(2, e.Evidence.Count(v => v.Key.StartsWith("bank_")));  // both were already paid
    }

    [Fact]
    public void Vendor_and_invoice_normalisation()
    {
        Assert.Equal(GoldDetector.VendorKey("Tarn Valley Civils Ltd"), GoldDetector.VendorKey("TARN VALLEY CIVILS LIMITED"));
        Assert.NotEqual(GoldDetector.VendorKey("Tarn Valley Civils Ltd"), GoldDetector.VendorKey("Tarn Valley Plant Ltd"));
        Assert.Equal("TVC77231", GoldDetector.InvoiceKey("tvc 77231"));
        Assert.Equal(GoldDetector.InvoiceKey("TVC-77231"), GoldDetector.InvoiceKey("tvc 77231"));
    }

    [Fact]
    public void Intercompany_amount_mismatch_reports_the_difference_and_both_sides()
    {
        var e = Gold.Single(g => g.Evidence.Any(v => v.Key == "ic_ref" && v.Value == "IC-2026-11-014"));
        Assert.Equal(540.00m, e.AmountAtRisk);
        Assert.Equal("9600.00", e.Evidence.Single(v => v.Key == "receivable_amount").Value);
        Assert.Equal("9060.00", e.Evidence.Single(v => v.Key == "payable_amount").Value);
    }

    [Fact]
    public void Intercompany_with_no_counterpart_is_flagged_and_matched_pair_is_not()
    {
        var e = Gold.Single(g => g.Evidence.Any(v => v.Key == "ic_ref" && v.Value == "IC-2026-11-019"));
        Assert.Equal(15000.00m, e.AmountAtRisk);
        Assert.Equal("PGN", e.Evidence.Single(v => v.Key == "expected_payable_entity").Value);
        Assert.DoesNotContain(e.Evidence, v => v.Key == "payable_amount");
        Assert.DoesNotContain(Gold, g => g.Evidence.Any(v => v.Value == "IC-2026-11-010"));
    }

    [Fact]
    public void Missing_goods_receipt_flags_po_invoices_only()
    {
        var e = Fixture.ForInvoice("PI-CEI-20061");
        Assert.Equal(ExceptionTypes.MissingGoodsReceipt, e.Type);
        Assert.Equal("0", e.Evidence.Single(v => v.Key == "gr_count").Value);
        Assert.DoesNotContain(Gold, g => g.Evidence.Any(v => v.RecordId == "PI-NWU-20081"));   // non-PO invoice: nothing to match
    }

    [Fact]
    public void Unapproved_high_value_invoice_is_flagged_but_approved_high_value_is_not()
    {
        var e = Fixture.ForInvoice("PI-PGN-20071");
        Assert.Equal(ExceptionTypes.UnapprovedHighValue, e.Type);
        Assert.Equal("High", e.Severity);
        Assert.Equal("(none)", e.Evidence.Single(v => v.Key == "approved_by").Value);
        Assert.DoesNotContain(Gold, g => g.Evidence.Any(v => v.RecordId == "PI-NWU-20082"));
        Assert.True(e.Evidence.Single(v => v.Key == "invoice_description").IsFreeText);
    }

    [Fact]
    public void Clean_three_way_matched_filler_raises_nothing() =>
        Assert.DoesNotContain(Gold.SelectMany(g => g.Evidence), v => System.Text.RegularExpressions.Regex.IsMatch(v.RecordId, @"^PI-[A-Z]{3}-200(0[1-9]|1[0-8])$"));

    [Fact]
    public void Ids_and_order_are_deterministic_across_runs()
    {
        var again = new Pipeline(new AppTelemetry(), TimeProvider.System).Run(Fixture.TempDir(), true).Exceptions;
        Assert.Equal(Gold.Select(g => g.Id + g.Title), again.Select(g => g.Id + g.Title));
    }

    [Fact]
    public void Warehouse_file_contains_silver_and_gold_tables()
    {
        var dir = Fixture.TempDir();
        new Pipeline(new AppTelemetry(), TimeProvider.System).Run(dir, true);
        using var c = new SqliteConnection($"Data Source={Path.Combine(dir, "warehouse.db")};Pooling=False");
        c.Open();
        long Count(string t) { using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM " + t; return (long)cmd.ExecuteScalar()!; }
        Assert.Equal(7, Count("gold_exceptions"));
        Assert.Equal(2, Count("silver_rejected_rows"));
        Assert.Equal(63, Count("silver_vendor_invoices"));
        Assert.True(Count("gold_exception_evidence") > 20);
    }

    [Fact]
    public void Every_stage_emits_a_span_and_metrics()
    {
        using var traces = new TraceBuffer();
        var tel = new AppTelemetry();
        new Pipeline(tel, TimeProvider.System).Run(Fixture.TempDir(), true);
        var names = traces.Recent().Select(s => s.Name).ToHashSet();
        Assert.Superset(new HashSet<string> { "etl.run", "etl.bronze.read", "etl.silver.transform", "etl.gold.detect", "etl.warehouse.write" }, names);
        Assert.Equal(new[] { "bronze", "gold", "silver" }, tel.Snapshot().Etl.Select(e => e.Stage));
    }
}
