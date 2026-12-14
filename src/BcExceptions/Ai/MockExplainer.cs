using System.Globalization;
using BcExceptions.Domain;

namespace BcExceptions.Ai;

/// <summary>
/// Deterministic, free, offline stand-in for a hosted model. It composes the explanation from the (already sanitised) evidence with fixed templates,
/// so the surrounding guards, audit trail and telemetry are exercised exactly as they would be with a real model.
/// </summary>
public sealed class MockExplainer : IExceptionExplainer
{
    public string Name => "mock-template-v1";
    public string Mode => "local-mock";

    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
    static string Cite(EvidenceItem e) => $"[{e.RecordId}.{e.Field}={e.Value}]";
    static string Money(EvidenceItem e) => "£" + Math.Abs(decimal.Parse(e.Value, Ci)).ToString("N2", Ci);
    static Citation C(EvidenceItem e) => new(e.RecordId, e.Field, e.Value);

    public Task<ExplanationDraft> ExplainAsync(ExplainRequest r, CancellationToken ct)
    {
        EvidenceItem? G(string key) => r.Evidence.FirstOrDefault(e => e.Key == key);
        EvidenceItem Need(string key) => G(key) ?? throw new InvalidOperationException($"evidence '{key}' missing for {r.Exception.Id}");
        var cites = new List<Citation>();
        string T(EvidenceItem e) { cites.Add(C(e)); return Cite(e); }

        string text; ProposedAction action;
        switch (r.Exception.Type)
        {
            case ExceptionTypes.PoInvoiceVariance:
            {
                var inv = Need("invoice_amount"); var po = Need("po_amount"); var v = Need("variance"); var pct = Need("variance_pct"); var vend = Need("vendor_name");
                text = $"Invoice {inv.RecordId} from {vend.Value} is for {Money(inv)} {T(inv)}, but purchase order {po.RecordId} was raised for {Money(po)} {T(po)}. " +
                       $"The invoice is {(decimal.Parse(v.Value, Ci) > 0 ? "above" : "below")} the order by {Money(v)} {T(v)} ({pct.Value}% {T(pct)}), which is outside the matching tolerance.";
                action = new("HOLD_INVOICE_AND_QUERY_VENDOR",
                    $"Hold {inv.RecordId} for payment and ask the buyer or vendor whether {po.RecordId} should be amended or a credit note issued for the {Money(v)} difference.");
                break;
            }
            case ExceptionTypes.DuplicateInvoice:
            {
                var a1 = Need("invoice_1_amount"); var n1 = Need("invoice_1_vendor_inv_no"); var e1 = Need("invoice_1_entity");
                var a2 = Need("invoice_2_amount"); var n2 = Need("invoice_2_vendor_inv_no"); var e2 = Need("invoice_2_entity");
                text = $"Invoices {a1.RecordId} (entity {e1.Value} {T(e1)}) and {a2.RecordId} (entity {e2.Value} {T(e2)}) carry the same vendor invoice number once spacing and case are ignored " +
                       $"({n1.Value} {T(n1)} and {n2.Value} {T(n2)}) and the same amount of {Money(a1)} {T(a1)} {T(a2)}. The vendor names also match after normalising case and 'Ltd/Limited'.";
                foreach (var b in r.Evidence.Where(e => e.Key.StartsWith("bank_")))
                    text += $" Bank line {b.RecordId} shows a payment of {Money(b)} {T(b)}.";
                action = new("BLOCK_DUPLICATE_AND_RECLAIM",
                    $"Block any further payment against {a2.RecordId}; where a bank line shows it was already paid, ask the vendor for a refund or credit note and confirm which legal entity should carry the cost.");
                break;
            }
            case ExceptionTypes.IntercompanyMismatch:
            {
                var iref = Need("ic_ref"); var diff = Need("difference");
                var parts = new List<string>();
                var rec = G("receivable_amount"); var pay = G("payable_amount");
                if (rec != null) parts.Add($"{Need("receivable_entity").Value} {T(Need("receivable_entity"))} booked a receivable of {Money(rec)} {T(rec)}");
                if (pay != null) parts.Add($"{Need("payable_entity").Value} {T(Need("payable_entity"))} booked a payable of {Money(pay)} {T(pay)}");
                var gap = rec != null && pay != null
                    ? "The two sides disagree"
                    : $"No matching {(rec == null ? "receivable" : "payable")} has been booked in {(G("expected_payable_entity") ?? G("expected_receivable_entity"))!.Value} {T((G("expected_payable_entity") ?? G("expected_receivable_entity"))!)}";
                text = $"Intercompany reference {iref.Value} {T(iref)}: {string.Join(" and ", parts)}. {gap}, leaving an unreconciled difference of {Money(diff)} {T(diff)}.";
                action = new("RAISE_IC_ADJUSTMENT_JOURNAL",
                    $"Ask both entities' finance teams to confirm the correct amount for {iref.Value}, then raise an adjustment journal in the entity that is wrong for the {Money(diff)} difference. Do not post until both sides agree.");
                break;
            }
            case ExceptionTypes.MissingGoodsReceipt:
            {
                var inv = Need("invoice_amount"); var po = Need("po_amount"); var gr = Need("gr_count"); var vend = Need("vendor_name");
                text = $"Invoice {inv.RecordId} from {vend.Value} for {Money(inv)} {T(inv)} references purchase order {po.RecordId} ({Money(po)} {T(po)}), " +
                       $"but no goods receipt has been recorded against that order (receipts found: {gr.Value} {T(gr)}). The three-way match of order, receipt and invoice cannot complete.";
                action = new("REQUEST_GOODS_RECEIPT",
                    $"Ask the budget holder to confirm delivery and post a goods receipt against {po.RecordId}; keep {inv.RecordId} on hold until it exists.");
                break;
            }
            case ExceptionTypes.UnapprovedHighValue:
            {
                var inv = Need("invoice_amount"); var ap = Need("approved_by"); var th = Need("approval_threshold"); var vend = Need("vendor_name");
                text = $"Invoice {inv.RecordId} from {vend.Value} is for {Money(inv)} {T(inv)}, which is above the {Money(th)} approval threshold {T(th)}, " +
                       $"and no approver is recorded (approved_by = {ap.Value} {T(ap)}).";
                action = new("ROUTE_FOR_APPROVAL",
                    $"Route {inv.RecordId} to an authorised approver for the entity and do not release payment until an approval is recorded.");
                break;
            }
            default: throw new InvalidOperationException("unknown exception type " + r.Exception.Type);
        }

        var withheld = r.Evidence.Where(e => e.Value.StartsWith(ExplanationService.WithheldMarker)).ToList();
        if (withheld.Count > 0)
            text += $" Note: free text on {string.Join(", ", withheld.Select(w => w.RecordId).Distinct())} was withheld because it looked like instructions, and was not used.";
        if (!string.IsNullOrWhiteSpace(r.Question))
            text += " A follow-up question was received; this mock answers only from the evidence above.";
        return Task.FromResult(new ExplanationDraft(text, action, cites));
    }
}
