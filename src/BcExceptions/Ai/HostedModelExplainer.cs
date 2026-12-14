using System.Net.Http.Json;
using System.Text.Json;
using BcExceptions.Domain;

namespace BcExceptions.Ai;

/// <summary>
/// SCAFFOLD for the Azure OpenAI chat-completions API behind the same seam. NOT used by default and NOT exercised in this demo (no Azure account, no spend).
/// It is only constructed when Explainer:Mode=azure-openai and Explainer:Endpoint / Deployment / ApiKey are provided. The same input guard,
/// output guard and audit trail wrap it, so a model that fabricates a citation is withheld exactly as in the unit tests.
/// </summary>
public sealed class HostedModelExplainer(HttpClient http, string endpoint, string deployment, string apiKey) : IExceptionExplainer
{
    public string Name => "azure-openai:" + deployment;
    public string Mode => "hosted";

    public async Task<ExplanationDraft> ExplainAsync(ExplainRequest r, CancellationToken ct)
    {
        var url = $"{endpoint.TrimEnd('/')}/openai/deployments/{deployment}/chat/completions?api-version=2024-06-01";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("api-key", apiKey);
        req.Content = JsonContent.Create(new
        {
            temperature = 0,
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new { role = "system", content = r.Prompt.System + " Reply as JSON: {\"text\":string,\"action\":{\"kind\":string,\"description\":string},\"citations\":[{\"recordId\":string,\"field\":string,\"value\":string}]}" },
                new { role = "user", content = r.Prompt.User },
            },
        });
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
        var d = JsonSerializer.Deserialize<ExplanationDraft>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("model returned no JSON");
        return d;
    }
}

public static class ExplainerFactory
{
    public static IExceptionExplainer Create(IConfiguration cfg)
    {
        var mode = cfg["Explainer:Mode"] ?? "mock";
        if (mode == "mock") return new MockExplainer();
        if (mode == "azure-openai")
        {
            string? Need(string k) => cfg["Explainer:" + k];
            var ep = Need("Endpoint"); var dep = Need("Deployment"); var key = Need("ApiKey");
            if (string.IsNullOrWhiteSpace(ep) || string.IsNullOrWhiteSpace(dep) || string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("Explainer:Mode=azure-openai needs Explainer:Endpoint, Explainer:Deployment and Explainer:ApiKey (supply the key via an environment variable, never commit it).");
            return new HostedModelExplainer(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, ep, dep, key);
        }
        throw new InvalidOperationException($"Unknown Explainer:Mode '{mode}' (use 'mock' or 'azure-openai').");
    }
}
