using System.Text.Json;

public record TriageResult(string Category, string Priority, string Team, string Summary, double Confidence);

public static class Triage
{
    public static readonly string[] Categories = ["Hardware", "Software", "Access & Accounts", "Network", "Security", "Other"];
    public static readonly string[] Priorities = ["P1", "P2", "P3", "P4"];
    public static readonly string[] Teams = ["Service Desk", "Network Ops", "Security Ops", "Desktop Support", "Applications"];

    // Tests replace this to fake the LLM; null = real API call.
    public static Func<string, string, Task<string>>? LlmHook;

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

    // Failure policy: any API error, timeout, or invalid JSON → retry once → fall back to
    // Other/P3/confidence 0, which the caller marks needs_review. Degrades to "human does it".
    public static async Task<TriageResult> Classify(string subject, string body)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try { return Parse(await (LlmHook ?? CallClaude)(subject, body)); }
            catch { /* ponytail: one retry, no backoff — demo-scale failure policy */ }
        }
        return new("Other", "P3", "Service Desk", "Automatic triage failed; needs human review.", 0.0);
    }

    static async Task<string> CallClaude(string subject, string body)
    {
        var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
            ?? throw new InvalidOperationException("ANTHROPIC_API_KEY not set");
        var prompt = File.ReadAllText(Path.Combine(Db.Root, "prompts", "triage.txt"))
            .Replace("{subject}", subject).Replace("{body}", body);

        // Schema-enforced JSON output; enums pinned server-side. temperature/top_p don't
        // exist on this model generation, so determinism comes from the schema + low effort.
        var payload = new
        {
            model = "claude-opus-4-8",
            max_tokens = 512,
            output_config = new
            {
                effort = "low",
                format = new
                {
                    type = "json_schema",
                    schema = new
                    {
                        type = "object",
                        properties = new
                        {
                            category = new { type = "string", @enum = Categories },
                            priority = new { type = "string", @enum = Priorities },
                            suggested_team = new { type = "string", @enum = Teams },
                            summary = new { type = "string" },
                            confidence = new { type = "number" },
                        },
                        required = new[] { "category", "priority", "suggested_team", "summary", "confidence" },
                        additionalProperties = false,
                    },
                },
            },
            messages = new[] { new { role = "user", content = prompt } },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = JsonContent.Create(payload);

        var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    static TriageResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var result = new TriageResult(
            r.GetProperty("category").GetString()!,
            r.GetProperty("priority").GetString()!,
            r.GetProperty("suggested_team").GetString()!,
            r.GetProperty("summary").GetString()!,
            r.GetProperty("confidence").GetDouble());

        if (!Categories.Contains(result.Category) || !Priorities.Contains(result.Priority) ||
            !Teams.Contains(result.Team) || result.Confidence is < 0 or > 1 ||
            string.IsNullOrWhiteSpace(result.Summary))
            throw new FormatException("triage JSON failed validation");
        return result;
    }
}
