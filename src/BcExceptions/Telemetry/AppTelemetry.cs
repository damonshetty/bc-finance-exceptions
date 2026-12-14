using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace BcExceptions.Telemetry;

public sealed record EtlStageMetric(string Stage, int Runs, double LastMs, int LastRows);
public sealed record ExplainMetrics(int Total, int Ok, int Refused, int Withheld, int Errors, double AvgMs, double P50Ms, double P95Ms);
public sealed record GuardMetrics(int InputPassed, int InputQuarantined, int InputRefused, int OutputPassed, int OutputFailed, Dictionary<string, int> OutputFailuresByCheck);
public sealed record DecisionMetrics(int Approve, int Reject, int Escalate, int Total, double OverrideRatePct, double EscalationRatePct);
public sealed record TokenMetrics(long InputEstimated, long OutputEstimated, string Basis, decimal ActualCostUsd, decimal HostedEstimateUsd, string HostedAssumption);
public sealed record MetricsSummary(string PromptVersion, string ExplainerMode, EtlStageMetric[] Etl, ExplainMetrics Explain, GuardMetrics Guard,
    DecisionMetrics Decisions, TokenMetrics Tokens, string[] ActivitySources, string[] Meters, string Note);

/// <summary>
/// Emits OpenTelemetry-compatible signals using only System.Diagnostics (ActivitySource + Meter), so any OTel SDK / Azure Monitor
/// exporter can subscribe later without code changes. It also keeps a small in-process aggregate for the /metrics-summary panel.
/// </summary>
public sealed class AppTelemetry : IDisposable
{
    public const string SourceName = "BcExceptions";
    public static readonly ActivitySource Source = new(SourceName, "1.0.0");

    readonly Meter _meter = new(SourceName, "1.0.0");
    readonly Counter<long> _guardEvents, _decisions, _tokens, _explainCalls, _etlRows;
    readonly Histogram<double> _explainMs, _etlMs;
    readonly object _lock = new();
    readonly List<double> _lat = new();
    readonly Dictionary<string, (int runs, double lastMs, int lastRows)> _etl = new();
    readonly Dictionary<string, int> _outFail = new();
    int _ok, _refused, _withheld, _errors, _inPass, _inQuar, _inRef, _outPass, _outFail_;
    int _appr, _rej, _esc;
    long _tin, _tout;
    decimal _hostedUsd;
    string _promptVersion = "n/a", _mode = "n/a", _assumption = "";

    public AppTelemetry()
    {
        _guardEvents = _meter.CreateCounter<long>("bc.guard.events", description: "Guardrail outcomes by stage/outcome");
        _decisions = _meter.CreateCounter<long>("bc.review.decisions", description: "Human decisions by type");
        _tokens = _meter.CreateCounter<long>("bc.llm.tokens.estimated", unit: "{token}", description: "Estimated tokens (chars/4)");
        _explainCalls = _meter.CreateCounter<long>("bc.explain.calls", description: "Explain calls by status");
        _etlRows = _meter.CreateCounter<long>("bc.etl.rows", description: "Rows processed by ETL stage");
        _explainMs = _meter.CreateHistogram<double>("bc.explain.duration", unit: "ms", description: "Explanation latency incl. guards");
        _etlMs = _meter.CreateHistogram<double>("bc.etl.duration", unit: "ms", description: "ETL stage duration");
    }

    public void RecordEtl(string stage, double ms, int rows)
    {
        _etlMs.Record(ms, new KeyValuePair<string, object?>("stage", stage));
        _etlRows.Add(rows, new KeyValuePair<string, object?>("stage", stage));
        lock (_lock)
        {
            var cur = _etl.GetValueOrDefault(stage);
            _etl[stage] = (cur.runs + 1, ms, rows);
        }
    }

    public void RecordInputGuard(string outcome)
    {
        _guardEvents.Add(1, new KeyValuePair<string, object?>("stage", "input"), new KeyValuePair<string, object?>("outcome", outcome));
        lock (_lock) { if (outcome == "passed") _inPass++; else if (outcome == "quarantined") _inQuar++; else _inRef++; }
    }

    public void RecordOutputGuard(bool passed, IEnumerable<string> failedChecks)
    {
        _guardEvents.Add(1, new KeyValuePair<string, object?>("stage", "output"), new KeyValuePair<string, object?>("outcome", passed ? "passed" : "failed"));
        lock (_lock)
        {
            if (passed) _outPass++;
            else { _outFail_++; foreach (var c in failedChecks) _outFail[c] = _outFail.GetValueOrDefault(c) + 1; }
        }
    }

    public void RecordExplain(string status, string mode, string promptVersion, double ms, int inTok, int outTok, decimal hostedUsd, string assumption)
    {
        _explainMs.Record(ms, new KeyValuePair<string, object?>("status", status), new KeyValuePair<string, object?>("mode", mode));
        _explainCalls.Add(1, new KeyValuePair<string, object?>("status", status));
        _tokens.Add(inTok + outTok, new KeyValuePair<string, object?>("mode", mode));
        lock (_lock)
        {
            _lat.Add(ms); if (_lat.Count > 1000) _lat.RemoveAt(0);
            switch (status) { case "ok": _ok++; break; case "refused": _refused++; break; case "withheld": _withheld++; break; default: _errors++; break; }
            _tin += inTok; _tout += outTok; _hostedUsd += hostedUsd;
            _promptVersion = promptVersion; _mode = mode; _assumption = assumption;
        }
    }

    public void RecordDecision(string decision)
    {
        _decisions.Add(1, new KeyValuePair<string, object?>("decision", decision));
        lock (_lock) { if (decision == "Approve") _appr++; else if (decision == "Reject") _rej++; else _esc++; }
    }

    static double Pct(List<double> sorted, double p) => sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

    public MetricsSummary Snapshot()
    {
        lock (_lock)
        {
            var sorted = _lat.OrderBy(x => x).ToList();
            int total = _ok + _refused + _withheld + _errors;
            int dec = _appr + _rej + _esc;
            return new MetricsSummary(
                _promptVersion, _mode,
                _etl.Select(kv => new EtlStageMetric(kv.Key, kv.Value.runs, Math.Round(kv.Value.lastMs, 2), kv.Value.lastRows)).OrderBy(e => e.Stage).ToArray(),
                new ExplainMetrics(total, _ok, _refused, _withheld, _errors, Math.Round(sorted.Count == 0 ? 0 : sorted.Average(), 3), Math.Round(Pct(sorted, .5), 3), Math.Round(Pct(sorted, .95), 3)),
                new GuardMetrics(_inPass, _inQuar, _inRef, _outPass, _outFail_, new Dictionary<string, int>(_outFail)),
                new DecisionMetrics(_appr, _rej, _esc, dec, dec == 0 ? 0 : Math.Round(100.0 * _rej / dec, 1), dec == 0 ? 0 : Math.Round(100.0 * _esc / dec, 1)),
                new TokenMetrics(_tin, _tout, "estimated as characters/4 - not provider-reported usage", 0m, Math.Round(_hostedUsd, 6), _assumption),
                new[] { SourceName }, new[] { SourceName },
                "Local mock: actual cost is 0. 'Hosted estimate' is what the same tokens WOULD cost at the illustrative per-million-token rates in config - a what-if, not a quote or a measurement.");
        }
    }

    public void Dispose() => _meter.Dispose();
}

public sealed record TraceSpan(string Name, DateTimeOffset Start, double DurationMs, Dictionary<string, string?> Tags);

/// <summary>Keeps the last 100 finished spans from our ActivitySource so the demo can show traces without any collector.</summary>
public sealed class TraceBuffer : IDisposable
{
    readonly ConcurrentQueue<TraceSpan> _spans = new();
    readonly ActivityListener _listener;
    public TraceBuffer()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AppTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                _spans.Enqueue(new TraceSpan(a.OperationName, a.StartTimeUtc, Math.Round(a.Duration.TotalMilliseconds, 3),
                    a.TagObjects.ToDictionary(t => t.Key, t => t.Value?.ToString())));
                while (_spans.Count > 100) _spans.TryDequeue(out _);
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }
    public IReadOnlyList<TraceSpan> Recent() => _spans.Reverse().ToList();
    public void Dispose() => _listener.Dispose();
}
