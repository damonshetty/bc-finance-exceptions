using BcExceptions.Ai;
using BcExceptions.Domain;
using BcExceptions.Etl;
using BcExceptions.Telemetry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BcExceptions.Tests;

public static class Fixture
{
    static readonly Lazy<PipelineResult> _result = new(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "bcx-tests-" + Guid.NewGuid().ToString("N"));
        return new Pipeline(new AppTelemetry(), TimeProvider.System).Run(dir, true);
    });
    public static PipelineResult Result => _result.Value;
    public static IReadOnlyList<FinanceException> Exceptions => Result.Exceptions;
    public static FinanceException Ex(string id) => Exceptions.Single(e => e.Id == id);
    public static FinanceException ForInvoice(string invoiceId) => Exceptions.Single(e => e.Evidence.Any(v => v.RecordId == invoiceId && v.Key.StartsWith("invoice")));

    public static string TempDir(string prefix = "bcx") => Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));

    public static (ExplanationService Svc, AppTelemetry Tel) Service(IExceptionExplainer? explainer = null)
    {
        var tel = new AppTelemetry();
        return (new ExplanationService(explainer ?? new MockExplainer(), tel, TimeProvider.System, new CostAssumptions(0.40m, 1.60m)), tel);
    }
}

/// <summary>Wraps another explainer and records what it was asked.</summary>
public sealed class RecordingExplainer(IExceptionExplainer inner) : IExceptionExplainer
{
    public int Calls; public ExplainRequest? Last;
    public string Name => inner.Name; public string Mode => inner.Mode;
    public Task<ExplanationDraft> ExplainAsync(ExplainRequest r, CancellationToken ct) { Calls++; Last = r; return inner.ExplainAsync(r, ct); }
}

/// <summary>A misbehaving model: takes the good mock draft and corrupts it, to prove the output guard fails closed.</summary>
public sealed class CorruptingExplainer(Func<ExplanationDraft, ExplanationDraft> corrupt) : IExceptionExplainer
{
    public string Name => "corrupting-test-double"; public string Mode => "hosted";
    public async Task<ExplanationDraft> ExplainAsync(ExplainRequest r, CancellationToken ct) => corrupt(await new MockExplainer().ExplainAsync(r, ct));
}

public sealed class ThrowingExplainer : IExceptionExplainer
{
    public string Name => "throws"; public string Mode => "hosted";
    public Task<ExplanationDraft> ExplainAsync(ExplainRequest r, CancellationToken ct) => throw new HttpRequestException("simulated 503");
}

public sealed class ApiFactory(IExceptionExplainer? explainer = null) : WebApplicationFactory<Program>
{
    public readonly string Dir = Fixture.TempDir("bcx-api");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Data:Dir", Dir);
        if (explainer != null)
            builder.ConfigureServices(s => { s.RemoveAll<IExceptionExplainer>(); s.AddSingleton(explainer); });
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch { /* best effort */ }
    }

    public async Task<JsonElement> Json(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<JsonElement>());
    public Task<HttpResponseMessage> Explain(HttpClient c, string id, string? question = null) => c.PostAsJsonAsync($"/api/exceptions/{id}/explain", new { question });
    public Task<HttpResponseMessage> Decide(HttpClient c, string id, string decision, string? reviewer = "d.shetty", string? note = null) =>
        c.PostAsJsonAsync($"/api/exceptions/{id}/decision", new { decision, reviewer, note });
}

public static class Rx
{
    public static string StripCitations(string s) => Regex.Replace(s, @"\[[A-Z]+-[A-Za-z0-9-]+\.[a-z_0-9]+=[^\]]*\]", "");
}
