namespace BcExceptions.Domain;

// ---- Silver layer: cleaned, typed, normalised records -------------------------------------------
public sealed record PurchaseOrder(string PoNo, string Entity, string VendorNo, string VendorName, DateOnly OrderDate, decimal Amount, string Status, string? ApprovedBy);
public sealed record GoodsReceipt(string GrNo, string PoNo, string Entity, DateOnly ReceivedDate, decimal Amount);
public sealed record VendorInvoice(string InvoiceId, string Entity, string VendorNo, string VendorName, string VendorInvoiceNo, string? PoNo, DateOnly InvoiceDate, decimal GrossAmount, string? ApprovedBy, string? Description);
public sealed record GlEntry(string EntryNo, string Entity, string Account, DateOnly PostingDate, decimal Debit, decimal Credit, string DocumentNo, string? IcRef, string? Counterparty, string? Description);
public sealed record BankLine(string LineId, string Entity, DateOnly Date, decimal Amount, string Reference);
public sealed record RejectedRow(string Source, string RowKey, string Reason);

public sealed record SilverData(
    IReadOnlyList<PurchaseOrder> PurchaseOrders,
    IReadOnlyList<GoodsReceipt> GoodsReceipts,
    IReadOnlyList<VendorInvoice> Invoices,
    IReadOnlyList<GlEntry> GlEntries,
    IReadOnlyList<BankLine> BankLines,
    IReadOnlyList<RejectedRow> Rejected);

// ---- Gold layer: curated Finance Exceptions Queue ------------------------------------------------
/// <summary>One cited fact. Key is a semantic name (invoice_amount); RecordId + Field + Value is what an explanation may cite.</summary>
public sealed record EvidenceItem(string Key, string RecordId, string Field, string Value, bool IsFreeText = false);

public static class ExceptionTypes
{
    public const string PoInvoiceVariance = "PO_INVOICE_VARIANCE";
    public const string DuplicateInvoice = "DUPLICATE_INVOICE";
    public const string IntercompanyMismatch = "INTERCOMPANY_MISMATCH";
    public const string MissingGoodsReceipt = "MISSING_GOODS_RECEIPT";
    public const string UnapprovedHighValue = "UNAPPROVED_HIGH_VALUE_INVOICE";
    public static readonly string[] Ordered = { PoInvoiceVariance, DuplicateInvoice, IntercompanyMismatch, MissingGoodsReceipt, UnapprovedHighValue };
}

public sealed record FinanceException(
    string Id, string Type, string Severity, string[] Entities, decimal AmountAtRisk, string Title,
    IReadOnlyList<EvidenceItem> Evidence);
