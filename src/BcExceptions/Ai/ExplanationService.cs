using System.Diagnostics;
using BcExceptions.Domain;
using BcExceptions.Telemetry;

namespace BcExceptions.Ai;

public sealed record CostAssumptions(decimal InputUsdPerMillion, decimal OutputUsdPerMillion)
{
    public string Describe() => $"Illustrative placeholder rates (config Cost:InputUsdPerMillion={InputUsdPerMillion}, Cost:OutputUsdPerMillion={OutputUsdPerMillion}); check current pricing before quoting.";
}

/// <summary>Input guard -> prompt -> explainer -> output guard, with tracing and metrics. Fail-closed: anything that does not pass is withheld.</summary>
public sealed class ExplanationService(IExceptionExplainer explainer, AppTelemetry telemetry, TimeProvider clock, CostAssumptions cost)
{
    public const string WithheldMarker = "[withheld: possible prompt injection]";
    public const int MaxQuestionLength = 500;

    public async Task<ExplainResult> ExplainAsync(FinanceException ex, string? question, CancellationToken ct = default)
    {
        using var activity = AppTelemetry.Source.StartActivity("explain");
        activity?.SetTag("exception.id", ex.Id);
        activity?.SetTag("exception.type", ex.Type);
        var sw = Stopwatch.StartNew();
        var guard = new List<GuardCheck>();
        var quarantined = new List<QuarantinedItem>();

        // ---- input guard: the reviewer's question ----
        if (question != null && question.Length > MaxQuestionLength)
            return Finish("refused", $"Question longer than {MaxQuestionLength} characters.", null, "input", "question_length", false);
        if (InjectionScanner.IsSuspicious(question, out var qp))
            return Finish("refused", $"Question refused: it looks like an attempt to give the assistant instructions ({qp}).", null, "input", "question_clean", false);
        guard.Add(new("input", "question_clean", true, string.IsNullOrWhiteSpace(question) ? "no question supplied" : "no instruction-like text"));

        // ---- input guard: untrusted evidence text (quarantine, do not pass to the model) ----
        var evidence = new List<EvidenceItem>();
        foreach (var e in ex.Evidence)
        {
            if (InjectionScanner.IsSuspicious(e.Value, out var p))
            {
                quarantined.Add(new(e.RecordId, e.Field, p));
                evidence.Add(e with { Value = WithheldMarker });
            }
            else evidence.Add(e);
        }
        guard.Add(new("input", "evidence_clean", quarantined.Count == 0,
            quarantined.Count == 0 ? "no instruction-like text in source fields" : $"{quarantined.Count} source field(s) quarantined: " + string.Join(", ", quarantined.Select(q => $"{q.RecordId}.{q.Field} ({q.Pattern})"))));
        telemetry.RecordInputGuard(quarantined.Count == 0 ? "passed" : "quarantined");

        var prompt = PromptBuilder.Build(ex, evidence, question);
        ExplanationDraft draft;
        try { draft = await explainer.ExplainAsync(new ExplainRequest(ex, evidence, question, prompt), ct); }
        catch (Exception err)
        {
            return Finish("error", "Explainer failed: " + err.GetType().Name, null, null, null, true, prompt);
        }

        // ---- output guard ----
        var outChecks = OutputGuard.Validate(draft, evidence);
        guard.AddRange(outChecks);
        var failed = outChecks.Where(c => !c.Passed).Select(c => c.Name).ToList();
        telemetry.RecordOutputGuard(failed.Count == 0, failed);
        if (failed.Count > 0)
            return Finish("withheld", "Explanation withheld by output guard: " + string.Join(", ", failed), draft, null, null, true, prompt);
        return Finish("ok", null, draft, null, null, true, prompt);

        ExplainResult Finish(string status, string? reason, ExplanationDraft? d, string? failStage, string? failName, bool promptBuilt, PromptBundle? pb = null)
        {
            if (failStage != null)
            {
                guard.Add(new(failStage, failName!, false, reason ?? ""));
                telemetry.RecordInputGuard("refused");
            }
            pb ??= PromptBuilder.Build(ex, ex.Evidence, null);
            // a refused request never reaches the model, so it costs nothing
            int tin = promptBuilt ? PromptBuilder.EstimateTokens(pb.System + pb.User) : 0;
            int tout = d == null ? 0 : PromptBuilder.EstimateTokens(d.Text + d.Action.Description);
            var hosted = (tin * cost.InputUsdPerMillion + tout * cost.OutputUsdPerMillion) / 1_000_000m;
            // the draft is only returned to callers when it passed the output guard
            var released = status == "ok" ? d : null;
            double ms = sw.Elapsed.TotalMilliseconds;
            var meta = new ExplainMeta(pb.Version, pb.SystemHash, explainer.Name, explainer.Mode, Math.Round(ms, 3), tin, tout,
                explainer.Mode == "local-mock" ? 0m : hosted, hosted,
                explainer.Mode == "local-mock" ? "LOCAL MOCK: actual cost 0. hostedEstimateUsd is a what-if using " + cost.Describe() : "HOSTED: estimate from chars/4 tokens; " + cost.Describe());
            telemetry.RecordExplain(status, explainer.Mode, pb.Version, ms, tin, tout, hosted, cost.Describe());
            activity?.SetTag("explain.status", status);
            return new ExplainResult(ex.Id, status, reason, released, guard, quarantined, meta, clock.GetUtcNow());
        }
    }
}
