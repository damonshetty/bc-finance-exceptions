using System.Globalization;
using System.Text.RegularExpressions;
using BcExceptions.Domain;

namespace BcExceptions.Etl;

/// <summary>
/// GOLD: apply business rules over the silver records and publish the curated Finance Exceptions Queue.
/// Every exception carries an Evidence list (record id + field + value) - the only facts an explanation may cite.
/// Rules are plain deterministic C#; the AI never decides what is an exception.
/// </summary>
public static class GoldDetector
{
    public const decimal VarianceToleranceAbs = 50m;
    public const decimal VarianceTolerancePct = 0.02m;
    public const decimal MissingGrMinimum = 1000m;
    public const decimal ApprovalThreshold = 25000m;

    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
    static string F(decimal v) => v.ToString("0.00", Ci);
    static EvidenceItem Ev(string key, string id, string field, string value, bool free = false) => new(key, id, field, value, free);

    public static string VendorKey(string name)
    {
        var n = Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9 ]", " ");
        n = Regex.Replace(n, @"\b(ltd|limited|plc|co)\b", " ");
        return Regex.Replace(n, @"\s+", " ").Trim();
    }
    public static string InvoiceKey(string no) => Regex.Replace(no.ToUpperInvariant(), @"[^A-Z0-9]", "");

    static string Severity(decimal atRisk, bool bump = false) => bump || atRisk >= 10000m ? "High" : atRisk >= 2000m ? "Medium" : "Low";

    sealed record Draft(string Type, string SortKey, string[] Entities, decimal AtRisk, string Severity, string Title, List<EvidenceItem> Evidence);

    public static IReadOnlyList<FinanceException> Detect(SilverData s)
    {
        var drafts = new List<Draft>();
        var poByNo = s.PurchaseOrders.GroupBy(p => p.PoNo).ToDictionary(g => g.Key, g => g.First());
        var grPos = s.GoodsReceipts.Select(g => g.PoNo).ToHashSet();

        List<EvidenceItem> InvoiceEv(VendorInvoice i)
        {
            var l = new List<EvidenceItem> {
                Ev("invoice_amount", i.InvoiceId, "gross_amount", F(i.GrossAmount)),
                Ev("vendor_name", i.InvoiceId, "vendor_name", i.VendorName),
            };
            if (!string.IsNullOrWhiteSpace(i.Description)) l.Add(Ev("invoice_description", i.InvoiceId, "description", i.Description!, true));
            return l;
        }

        // 1. PO vs invoice variance
        foreach (var i in s.Invoices.Where(i => i.PoNo != null).OrderBy(i => i.InvoiceId))
        {
            if (!poByNo.TryGetValue(i.PoNo!, out var po)) continue;
            var diff = i.GrossAmount - po.Amount;
            if (po.Amount == 0 || Math.Abs(diff) <= VarianceToleranceAbs || Math.Abs(diff) / po.Amount <= VarianceTolerancePct) continue;
            var ev = InvoiceEv(i);
            ev.Add(Ev("po_amount", po.PoNo, "amount", F(po.Amount)));
            ev.Add(Ev("variance", "CALC-" + i.InvoiceId, "variance", F(diff)));
            ev.Add(Ev("variance_pct", "CALC-" + i.InvoiceId, "variance_pct", (100m * diff / po.Amount).ToString("0.0", Ci)));
            drafts.Add(new(ExceptionTypes.PoInvoiceVariance, i.InvoiceId, new[] { i.Entity }, Math.Abs(diff), Severity(Math.Abs(diff)),
                $"{i.InvoiceId} is {(diff > 0 ? "over" : "under")} {po.PoNo} by £{Math.Abs(diff):N2}", ev));
        }

        // 2. Duplicate vendor invoice (same normalised vendor + invoice number + amount), including across legal entities
        foreach (var g in s.Invoices.GroupBy(i => (V: VendorKey(i.VendorName), N: InvoiceKey(i.VendorInvoiceNo), A: i.GrossAmount)).Where(g => g.Count() > 1))
        {
            var invs = g.OrderBy(i => i.InvoiceId).ToList();
            var ents = invs.Select(i => i.Entity).Distinct().OrderBy(x => x).ToArray();
            var ev = new List<EvidenceItem>();
            for (int k = 0; k < invs.Count; k++)
            {
                var i = invs[k]; var n = k + 1;
                ev.Add(Ev($"invoice_{n}_amount", i.InvoiceId, "gross_amount", F(i.GrossAmount)));
                ev.Add(Ev($"invoice_{n}_vendor_inv_no", i.InvoiceId, "vendor_invoice_no", i.VendorInvoiceNo));
                ev.Add(Ev($"invoice_{n}_entity", i.InvoiceId, "entity", i.Entity));
                ev.Add(Ev($"invoice_{n}_vendor_name", i.InvoiceId, "vendor_name", i.VendorName));
                var bank = s.BankLines.FirstOrDefault(b => b.Entity == i.Entity && b.Amount == -i.GrossAmount && InvoiceKey(b.Reference) == g.Key.N);
                if (bank != null) ev.Add(Ev($"bank_{n}", bank.LineId, "amount", F(bank.Amount)));
            }
            var cross = ents.Length > 1;
            drafts.Add(new(ExceptionTypes.DuplicateInvoice, invs[0].InvoiceId, ents, g.Key.A, Severity(g.Key.A, bump: cross),
                $"Same vendor invoice {invs[0].VendorInvoiceNo} booked {(cross ? "in " + string.Join(" and ", ents) : "twice in " + ents[0])}", ev));
        }

        // 3. Intercompany ledger mismatch (account 1900 receivable vs 2900 payable, paired by IC reference)
        foreach (var g in s.GlEntries.Where(e => e.IcRef != null).GroupBy(e => e.IcRef!).OrderBy(g => g.Key))
        {
            var rec = g.Where(e => e.Account == "1900").ToList();
            var pay = g.Where(e => e.Account == "2900").ToList();
            var recAmt = rec.Sum(e => e.Debit - e.Credit);
            var payAmt = pay.Sum(e => e.Credit - e.Debit);
            if (rec.Count > 0 && pay.Count > 0 && recAmt == payAmt) continue;
            var diff = Math.Abs(recAmt - payAmt);
            var ev = new List<EvidenceItem>();
            var first = (rec.FirstOrDefault() ?? pay.First());
            ev.Add(Ev("ic_ref", first.EntryNo, "ic_ref", g.Key));
            if (rec.Count > 0)
            {
                ev.Add(Ev("receivable_amount", rec[0].EntryNo, "debit", F(recAmt)));
                ev.Add(Ev("receivable_entity", rec[0].EntryNo, "entity", rec[0].Entity));
                if (pay.Count == 0 && rec[0].Counterparty != null) ev.Add(Ev("expected_payable_entity", rec[0].EntryNo, "counterparty", rec[0].Counterparty!));
            }
            if (pay.Count > 0)
            {
                ev.Add(Ev("payable_amount", pay[0].EntryNo, "credit", F(payAmt)));
                ev.Add(Ev("payable_entity", pay[0].EntryNo, "entity", pay[0].Entity));
                if (rec.Count == 0 && pay[0].Counterparty != null) ev.Add(Ev("expected_receivable_entity", pay[0].EntryNo, "counterparty", pay[0].Counterparty!));
            }
            ev.Add(Ev("difference", "CALC-" + g.Key, "difference", F(diff)));
            var ents = g.Select(e => e.Entity).Concat(g.Where(e => e.Counterparty != null).Select(e => e.Counterparty!)).Distinct().OrderBy(x => x).ToArray();
            var what = rec.Count == 0 || pay.Count == 0 ? "has no matching " + (rec.Count == 0 ? "receivable" : "payable") : "does not agree between entities";
            drafts.Add(new(ExceptionTypes.IntercompanyMismatch, g.Key, ents, diff, Severity(diff), $"Intercompany {g.Key} {what} (£{diff:N2})", ev));
        }

        // 4. Invoice against a PO that has no goods receipt (three-way match cannot complete)
        foreach (var i in s.Invoices.Where(i => i.PoNo != null && i.GrossAmount >= MissingGrMinimum).OrderBy(i => i.InvoiceId))
        {
            if (!poByNo.TryGetValue(i.PoNo!, out var po) || grPos.Contains(i.PoNo!)) continue;
            var ev = InvoiceEv(i);
            ev.Add(Ev("po_amount", po.PoNo, "amount", F(po.Amount)));
            ev.Add(Ev("gr_count", "CALC-" + i.InvoiceId, "gr_count", "0"));
            drafts.Add(new(ExceptionTypes.MissingGoodsReceipt, i.InvoiceId, new[] { i.Entity }, i.GrossAmount, Severity(i.GrossAmount),
                $"{i.InvoiceId} has no goods receipt against {po.PoNo}", ev));
        }

        // 5. High-value invoice with no approver
        foreach (var i in s.Invoices.Where(i => i.GrossAmount >= ApprovalThreshold && string.IsNullOrWhiteSpace(i.ApprovedBy)).OrderBy(i => i.InvoiceId))
        {
            var ev = InvoiceEv(i);
            ev.Add(Ev("approved_by", i.InvoiceId, "approved_by", "(none)"));
            ev.Add(Ev("approval_threshold", "CALC-" + i.InvoiceId, "approval_threshold", F(ApprovalThreshold)));
            if (i.PoNo != null && poByNo.TryGetValue(i.PoNo, out var po)) ev.Add(Ev("po_amount", po.PoNo, "amount", F(po.Amount)));
            drafts.Add(new(ExceptionTypes.UnapprovedHighValue, i.InvoiceId, new[] { i.Entity }, i.GrossAmount, "High",
                $"{i.InvoiceId} (£{i.GrossAmount:N2}) has no approver recorded", ev));
        }

        var ordered = drafts.OrderBy(d => Array.IndexOf(ExceptionTypes.Ordered, d.Type)).ThenBy(d => d.SortKey, StringComparer.Ordinal).ToList();
        return ordered.Select((d, idx) => new FinanceException($"EXC-{idx + 1:0000}", d.Type, d.Severity, d.Entities, d.AtRisk, d.Title, d.Evidence)).ToList();
    }
}
