using System.Text.Json;

namespace BcExceptions.Etl;

/// <summary>BRONZE: raw rows exactly as extracted. No cleaning, no typing.</summary>
public sealed record BronzeData(
    IReadOnlyList<JsonElement> Entities,
    IReadOnlyList<JsonElement> PurchaseOrders,
    IReadOnlyList<JsonElement> GoodsReceipts,
    IReadOnlyList<JsonElement> Invoices,
    IReadOnlyList<JsonElement> GlEntries,
    IReadOnlyList<Dictionary<string, string>> BankLines)
{
    public Dictionary<string, int> RowCounts() => new()
    {
        ["entities.json"] = Entities.Count, ["purchase_orders.json"] = PurchaseOrders.Count, ["goods_receipts.json"] = GoodsReceipts.Count,
        ["vendor_invoices.json"] = Invoices.Count, ["gl_entries.json"] = GlEntries.Count, ["bank_lines.csv"] = BankLines.Count,
    };
}

public static class BronzeReader
{
    public static BronzeData Read(string dir)
    {
        List<JsonElement> J(string f) => JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(Path.Combine(dir, f))) ?? new();
        var lines = File.ReadAllLines(Path.Combine(dir, "bank_lines.csv")).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var header = lines[0].Split(',');
        var bank = lines.Skip(1).Select(l =>
        {
            var parts = l.Split(',');
            var d = new Dictionary<string, string>();
            for (int i = 0; i < header.Length; i++) d[header[i]] = i < parts.Length ? parts[i] : "";
            return d;
        }).ToList();
        return new BronzeData(J("entities.json"), J("purchase_orders.json"), J("goods_receipts.json"), J("vendor_invoices.json"), J("gl_entries.json"), bank);
    }
}
