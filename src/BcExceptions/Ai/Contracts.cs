using BcExceptions.Domain;

namespace BcExceptions.Ai;

public sealed record PromptBundle(string Version, string SystemHash, string System, string User);
public sealed record Citation(string RecordId, string Field, string Value);
public sealed record ProposedAction(string Kind, string Description);
public sealed record ExplanationDraft(string Text, ProposedAction Action, IReadOnlyList<Citation> Citations);
public sealed record ExplainRequest(FinanceException Exception, IReadOnlyList<EvidenceItem> Evidence, string? Question, PromptBundle Prompt);

/// <summary>
/// The seam. The default MockExplainer is deterministic and free. HostedModelExplainer (Azure OpenAI chat completions) or a Claude client
/// can be dropped in behind this interface - the guards and audit trail around it do not change.
/// </summary>
public interface IExceptionExplainer
{
    string Name { get; }
    string Mode { get; }
    Task<ExplanationDraft> ExplainAsync(ExplainRequest request, CancellationToken ct);
}

public sealed record GuardCheck(string Stage, string Name, bool Passed, string Detail);
public sealed record QuarantinedItem(string RecordId, string Field, string Pattern);
public sealed record ExplainMeta(string PromptVersion, string PromptHash, string Explainer, string Mode, double LatencyMs,
    int InputTokensEst, int OutputTokensEst, decimal ActualCostUsd, decimal HostedEstimateUsd, string CostNote);
public sealed record ExplainResult(string ExceptionId, string Status, string? Reason, ExplanationDraft? Explanation,
    IReadOnlyList<GuardCheck> Guard, IReadOnlyList<QuarantinedItem> Quarantined, ExplainMeta Meta, DateTimeOffset GeneratedAt);

public static class ActionKinds
{
    public static readonly string[] Allowed =
    {
        "HOLD_INVOICE_AND_QUERY_VENDOR", "BLOCK_DUPLICATE_AND_RECLAIM", "RAISE_IC_ADJUSTMENT_JOURNAL", "REQUEST_GOODS_RECEIPT", "ROUTE_FOR_APPROVAL",
    };
}
