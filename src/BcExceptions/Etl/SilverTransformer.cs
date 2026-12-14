using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BcExceptions.Domain;

namespace BcExceptions.Etl;

/// <summary>
/// SILVER: parse and validate. Amounts (12500, "12,500.00", "£12,500.00") become decimals, dates (ISO, UK dd/MM/yyyy, "3 Nov 2026") become DateOnly,
/// entity codes are trimmed/upper-cased and checked against the entity master. Rows that fail are quarantined in Rejected, never silently dropped.
/// </summary>
public static class SilverTransformer
{
    static readonly string[] DateFormats = { "yyyy-MM-dd", "dd/MM/yyyy", "d MMM yyyy" };

    public static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return null;
        var s = p.ValueKind switch { JsonValueKind.String => p.GetString(), JsonValueKind.Number => p.GetRawText(), _ => null };
        s = s == null ? null : Regex.Replace(s.Trim(), @"\s+", " ");
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static decimal? Money(string? raw)
    {
        if (raw == null) return null;
        var t = raw.Replace("£", "").Replace(",", "").Trim();
        return decimal.TryParse(t, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    public static DateOnly? Date(string? raw) =>
        raw != null && DateOnly.TryParseExact(raw, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    public static SilverData Transform(BronzeData b)
    {
        var rejected = new List<RejectedRow>();
        var entities = b.Entities.Select(e => Str(e, "code")!.ToUpperInvariant()).ToHashSet();
        string? Ent(JsonElement e) { var c = Str(e, "company")?.ToUpperInvariant(); return c != null && entities.Contains(c) ? c : null; }

        var pos = new List<PurchaseOrder>();
        foreach (var r in b.PurchaseOrders)
        {
            var key = Str(r, "po_no") ?? "(no key)"; var ent = Ent(r); var amt = Money(Str(r, "amount")); var dt = Date(Str(r, "order_date"));
            if (ent == null || amt == null || dt == null || Str(r, "po_no") == null) { rejected.Add(new("purchase_orders", key, Why(ent, amt, dt))); continue; }
            pos.Add(new(key, ent, Str(r, "vendor_no") ?? "", Str(r, "vendor_name") ?? "", dt.Value, amt.Value, Str(r, "status") ?? "", Str(r, "approved_by")));
        }

        var grs = new List<GoodsReceipt>();
        foreach (var r in b.GoodsReceipts)
        {
            var key = Str(r, "gr_no") ?? "(no key)"; var ent = Ent(r); var amt = Money(Str(r, "amount")); var dt = Date(Str(r, "received_date"));
            if (ent == null || amt == null || dt == null || Str(r, "po_no") == null) { rejected.Add(new("goods_receipts", key, Why(ent, amt, dt))); continue; }
            grs.Add(new(key, Str(r, "po_no")!, ent, dt.Value, amt.Value));
        }

        var invs = new List<VendorInvoice>();
        foreach (var r in b.Invoices)
        {
            var key = Str(r, "invoice_id") ?? "(no key)"; var ent = Ent(r); var amt = Money(Str(r, "gross_amount")); var dt = Date(Str(r, "invoice_date"));
            if (ent == null || amt == null || dt == null || Str(r, "invoice_id") == null || Str(r, "vendor_invoice_no") == null)
            { rejected.Add(new("vendor_invoices", key, Why(ent, amt, dt))); continue; }
            invs.Add(new(key, ent, Str(r, "vendor_no") ?? "", Str(r, "vendor_name") ?? "", Str(r, "vendor_invoice_no")!, Str(r, "po_no"), dt.Value, amt.Value, Str(r, "approved_by"), Str(r, "description")));
        }

        var gl = new List<GlEntry>();
        foreach (var r in b.GlEntries)
        {
            var key = Str(r, "entry_no") ?? "(no key)"; var ent = Ent(r); var dr = Money(Str(r, "debit")); var cr = Money(Str(r, "credit")); var dt = Date(Str(r, "posting_date"));
            if (ent == null || dr == null || cr == null || dt == null) { rejected.Add(new("gl_entries", key, Why(ent, dr ?? cr, dt))); continue; }
            gl.Add(new(key, ent, Str(r, "account") ?? "", dt.Value, dr.Value, cr.Value, Str(r, "document_no") ?? "", Str(r, "ic_ref"), Str(r, "counterparty")?.ToUpperInvariant(), Str(r, "description")));
        }

        var bank = new List<BankLine>();
        foreach (var r in b.BankLines)
        {
            var key = r.GetValueOrDefault("line_id") ?? "(no key)";
            var ent = r.GetValueOrDefault("company")?.Trim().ToUpperInvariant();
            var amt = Money(r.GetValueOrDefault("amount")); var dt = Date(r.GetValueOrDefault("date")?.Trim());
            if (ent == null || !entities.Contains(ent) || amt == null || dt == null) { rejected.Add(new("bank_lines", key, Why(ent, amt, dt))); continue; }
            bank.Add(new(key, ent, dt.Value, amt.Value, r.GetValueOrDefault("reference") ?? ""));
        }

        return new SilverData(pos, grs, invs, gl, bank, rejected);
    }

    static string Why(object? ent, object? amt, object? dt) =>
        ent == null ? "unknown or missing entity / key" : amt == null ? "unparseable amount" : dt == null ? "unparseable date" : "missing required field";
}
