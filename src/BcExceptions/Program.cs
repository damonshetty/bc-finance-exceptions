using BcExceptions.Ai;
using BcExceptions.Audit;
using BcExceptions.Domain;
using BcExceptions.Etl;
using BcExceptions.Telemetry;
using System.Collections.Concurrent;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AppTelemetry>();
builder.Services.AddSingleton<TraceBuffer>();
builder.Services.AddSingleton<Pipeline>();
builder.Services.AddSingleton<WarehouseState>();
builder.Services.AddSingleton(sp => new AuditStore(Path.Combine(sp.GetRequiredService<WarehouseState>().DataDir, "audit.db"), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<IExceptionExplainer>(sp => ExplainerFactory.Create(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    return new CostAssumptions(cfg.GetValue("Cost:InputUsdPerMillion", 0.40m), cfg.GetValue("Cost:OutputUsdPerMillion", 1.60m));
});
builder.Services.AddSingleton<ExplanationService>();
builder.Services.AddSingleton<ExplainCache>();

var app = builder.Build();
app.Services.GetRequiredService<TraceBuffer>();                 // start listening for spans before the first ETL run
app.Services.GetRequiredService<WarehouseState>().Refresh();    // bronze -> silver -> gold at startup
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", (WarehouseState w, IExceptionExplainer ex) => Results.Ok(new
{
    status = "ok", pipelineRunAt = w.Current.RunAt, exceptions = w.Current.Exceptions.Count, explainerMode = ex.Mode, explainer = ex.Name, promptVersion = PromptBuilder.Version,
}));

app.MapGet("/api/layers", (WarehouseState w) => Results.Ok(new { w.Current.RunAt, w.Current.Layers }));
app.MapPost("/api/pipeline/run", (WarehouseState w, ExplainCache cache) => { w.Refresh(); cache.Clear(); return Results.Ok(new { w.Current.RunAt, w.Current.Layers }); });

app.MapGet("/api/exceptions", (WarehouseState w, AuditStore audit, string? type, string? entity, string? status) =>
{
    var latest = audit.LatestDecisions();
    var rows = w.Current.Exceptions
        .Select(e => ExceptionView.From(e, latest, includeEvidence: false))
        .Where(v => (type == null || v.Type == type) && (entity == null || v.Entities.Contains(entity.ToUpperInvariant())) && (status == null || v.Status.Equals(status, StringComparison.OrdinalIgnoreCase)))
        .ToList();
    return Results.Ok(new { count = rows.Count, items = rows });
});

app.MapGet("/api/exceptions/{id}", (string id, WarehouseState w, AuditStore audit) =>
    w.Find(id) is { } e ? Results.Ok(ExceptionView.From(e, audit.LatestDecisions(), includeEvidence: true)) : Results.NotFound(new { error = "unknown exception " + id }));

app.MapPost("/api/exceptions/{id}/explain", async (string id, ExplainBody? body, WarehouseState w, ExplanationService svc, ExplainCache cache, CancellationToken ct) =>
{
    if (w.Find(id) is not { } e) return Results.NotFound(new { error = "unknown exception " + id });
    var result = await svc.ExplainAsync(e, body?.Question, ct);
    if (result.Status == "ok" || string.IsNullOrWhiteSpace(body?.Question)) cache.Set(id, result);
    return Results.Ok(result);
});

app.MapPost("/api/exceptions/{id}/decision", async (string id, DecisionBody? body, WarehouseState w, AuditStore audit, ExplanationService svc, ExplainCache cache, AppTelemetry tel, CancellationToken ct) =>
{
    if (w.Find(id) is not { } e) return Results.NotFound(new { error = "unknown exception " + id });
    var decision = AuditStore.Decisions.FirstOrDefault(d => d.Equals(body?.Decision?.Trim(), StringComparison.OrdinalIgnoreCase));
    if (decision == null) return Results.BadRequest(new { error = "decision must be one of Approve, Reject, Escalate" });
    var reviewer = body?.Reviewer?.Trim();
    if (string.IsNullOrEmpty(reviewer) || reviewer.Length > 80) return Results.BadRequest(new { error = "reviewer is required (max 80 characters)" });
    var note = body?.Note?.Trim() ?? "";
    if (note.Length > 500) return Results.BadRequest(new { error = "note must be 500 characters or fewer" });
    if (decision != "Approve" && note.Length == 0) return Results.BadRequest(new { error = decision + " requires a reviewer note" });

    var expl = cache.Get(id) ?? await svc.ExplainAsync(e, null, ct);
    cache.Set(id, expl);
    if (decision == "Approve" && expl.Status != "ok")
        return Results.Conflict(new { error = "Cannot approve: there is no grounded explanation for this exception (" + expl.Status + "). Reject or escalate instead.", explanationStatus = expl.Status });

    var cited = expl.Explanation?.Citations.Select(c => c.RecordId).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList() ?? new List<string>();
    var entry = audit.Append(new AuditInput(id, decision, reviewer, note, expl.Meta.PromptVersion, cited, expl.Explanation?.Action.Kind ?? "(none)", expl.Meta.Mode));
    tel.RecordDecision(decision);
    return Results.Created("/api/audit", new { entry, note = "Decision recorded in the audit log. No ERP record was changed - this demo never writes back." });
});

app.MapGet("/api/audit", (AuditStore audit, string? exceptionId) => Results.Ok(new { items = audit.List(exceptionId) }));
app.MapGet("/api/audit/verify", (AuditStore audit) => Results.Ok(audit.Verify()));
app.MapGet("/metrics-summary", (AppTelemetry t) => Results.Ok(t.Snapshot()));
app.MapGet("/api/traces", (TraceBuffer t) => Results.Ok(new { items = t.Recent() }));

app.Run();

public sealed record ExplainBody(string? Question);
public sealed record DecisionBody(string? Decision, string? Reviewer, string? Note);

public sealed record ExceptionView(string Id, string Type, string Severity, string[] Entities, decimal AmountAtRisk, string Title, string Status, IReadOnlyList<EvidenceItem>? Evidence)
{
    public static ExceptionView From(FinanceException e, Dictionary<string, string> latest, bool includeEvidence) =>
        new(e.Id, e.Type, e.Severity, e.Entities, e.AmountAtRisk, e.Title,
            latest.TryGetValue(e.Id, out var d) ? d switch { "Approve" => "Approved", "Reject" => "Rejected", _ => "Escalated" } : "Open",
            includeEvidence ? e.Evidence : null);
}

public sealed class ExplainCache
{
    readonly ConcurrentDictionary<string, ExplainResult> _m = new();
    public ExplainResult? Get(string id) => _m.TryGetValue(id, out var r) ? r : null;
    public void Set(string id, ExplainResult r) => _m[id] = r;
    public void Clear() => _m.Clear();
}

/// <summary>Holds the latest bronze -> silver -> gold result. Data directory comes from Data:Dir (default ./data).</summary>
public sealed class WarehouseState(Pipeline pipeline, IConfiguration cfg)
{
    readonly object _lock = new();
    PipelineResult? _current;
    public string DataDir => Path.GetFullPath(cfg["Data:Dir"] ?? Path.Combine(Directory.GetCurrentDirectory(), "data"));
    public PipelineResult Current => _current ?? throw new InvalidOperationException("pipeline has not run");
    public void Refresh() { lock (_lock) { _current = pipeline.Run(DataDir, cfg.GetValue("Data:RegenerateBronze", true)); } }
    public FinanceException? Find(string id) => Current.Exceptions.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}

public partial class Program { }
