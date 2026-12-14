using System.Diagnostics;
using System.Text.Json;
using BcExceptions.Data;
using BcExceptions.Domain;
using BcExceptions.Telemetry;

namespace BcExceptions.Etl;

public sealed record LayerSummary(
    Dictionary<string, int> BronzeFiles, Dictionary<string, int> SilverTables, int SilverRejected,
    Dictionary<string, int> GoldByType, int GoldTotal, Dictionary<string, object?> Samples);

public sealed record PipelineResult(SilverData Silver, IReadOnlyList<FinanceException> Exceptions, LayerSummary Layers, DateTimeOffset RunAt);

/// <summary>bronze -> silver -> gold. Each stage is a traced Activity and records duration/row metrics.</summary>
public sealed class Pipeline(AppTelemetry telemetry, TimeProvider clock)
{
    public PipelineResult Run(string dataDir, bool regenerateBronze)
    {
        using var root = AppTelemetry.Source.StartActivity("etl.run");
        var bronzeDir = Path.Combine(dataDir, "bronze");
        if (regenerateBronze || !File.Exists(Path.Combine(bronzeDir, "vendor_invoices.json"))) SyntheticBronze.Write(bronzeDir);

        BronzeData bronze; SilverData silver; IReadOnlyList<FinanceException> gold;
        var sw = Stopwatch.StartNew();
        using (var a = AppTelemetry.Source.StartActivity("etl.bronze.read"))
        {
            bronze = BronzeReader.Read(bronzeDir);
            int rows = bronze.RowCounts().Values.Sum();
            a?.SetTag("rows", rows);
            telemetry.RecordEtl("bronze", sw.Elapsed.TotalMilliseconds, rows);
        }
        sw.Restart();
        using (var a = AppTelemetry.Source.StartActivity("etl.silver.transform"))
        {
            silver = SilverTransformer.Transform(bronze);
            int rows = silver.PurchaseOrders.Count + silver.GoodsReceipts.Count + silver.Invoices.Count + silver.GlEntries.Count + silver.BankLines.Count;
            a?.SetTag("rows", rows); a?.SetTag("rejected", silver.Rejected.Count);
            telemetry.RecordEtl("silver", sw.Elapsed.TotalMilliseconds, rows);
        }
        sw.Restart();
        using (var a = AppTelemetry.Source.StartActivity("etl.gold.detect"))
        {
            gold = GoldDetector.Detect(silver);
            a?.SetTag("exceptions", gold.Count);
            telemetry.RecordEtl("gold", sw.Elapsed.TotalMilliseconds, gold.Count);
        }
        using (AppTelemetry.Source.StartActivity("etl.warehouse.write"))
            WarehouseWriter.Write(Path.Combine(dataDir, "warehouse.db"), silver, gold);

        var samples = new Dictionary<string, object?>
        {
            ["bronze.vendor_invoices.json[0..1]"] = bronze.Invoices.Take(2).Select(e => JsonSerializer.Deserialize<object>(e.GetRawText())).ToList(),
            ["bronze.bank_lines.csv[0..1]"] = bronze.BankLines.Take(2).ToList(),
            ["silver.vendor_invoices[0..1]"] = silver.Invoices.Take(2).ToList(),
            ["silver.rejected_rows"] = silver.Rejected,
            ["gold.exceptions[0]"] = gold.Take(1).Select(g => new { g.Id, g.Type, g.Severity, g.AmountAtRisk, g.Title, evidenceItems = g.Evidence.Count }).ToList(),
        };
        var layers = new LayerSummary(
            bronze.RowCounts(),
            new() { ["purchase_orders"] = silver.PurchaseOrders.Count, ["goods_receipts"] = silver.GoodsReceipts.Count, ["vendor_invoices"] = silver.Invoices.Count,
                    ["gl_entries"] = silver.GlEntries.Count, ["bank_lines"] = silver.BankLines.Count },
            silver.Rejected.Count,
            gold.GroupBy(g => g.Type).ToDictionary(g => g.Key, g => g.Count()), gold.Count, samples);
        return new PipelineResult(silver, gold, layers, clock.GetUtcNow());
    }
}
