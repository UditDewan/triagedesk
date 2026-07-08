using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

public class ApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    const string ValidTriageJson = """
        {"category":"Network","priority":"P1","suggested_team":"Network Ops",
         "summary":"VPN outage blocking many users.","confidence":0.95}
        """;

    static ApiTests()
    {
        Environment.SetEnvironmentVariable("TRIAGEDESK_DB",
            Path.Combine(Path.GetTempPath(), $"triagedesk_test_{Guid.NewGuid():N}.db"));
        Triage.LlmHook = (_, _) => Task.FromResult(ValidTriageJson); // never hit the real API in tests
    }

    readonly WebApplicationFactory<Program> factory;

    public ApiTests(WebApplicationFactory<Program> factory) => this.factory = factory;

    HttpClient Client() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    async Task<Ticket> CreateTicket(HttpClient client, string subject)
    {
        var resp = await client.PostAsync("/tickets", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["subject"] = subject, ["body"] = "test body" }));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, resp.StatusCode);
        using var c = Db.Open();
        return Db.Tickets(c, "WHERE subject = $s", ("$s", subject)).Single();
    }

    // Runs body with a temporary LLM fake, then restores the default happy hook.
    async Task<Ticket> CreateWithHook(Func<string, string, Task<string>> hook, string subject)
    {
        var previous = Triage.LlmHook;
        Triage.LlmHook = hook;
        try { return await CreateTicket(Client(), subject); }
        finally { Triage.LlmHook = previous; }
    }

    [Fact]
    public async Task Health_ok()
    {
        var resp = await Client().GetAsync("/health");
        resp.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Create_ticket_persists_triage_and_lists()
    {
        var client = Client();
        var subject = $"Test ticket {Guid.NewGuid():N}";
        var t = await CreateTicket(client, subject);

        Assert.Equal("triaged", t.Status);
        Assert.Equal("Network", t.Category);
        Assert.Equal("P1", t.Priority);
        Assert.Equal("Network Ops", t.Team);
        Assert.Equal(0.95, t.Confidence);

        var html = await client.GetStringAsync("/");
        Assert.Contains(subject, html);
    }

    [Fact]
    public async Task Create_ticket_requires_subject_and_body()
    {
        var resp = await Client().PostAsync("/tickets", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["subject"] = "", ["body"] = "" }));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Malformed_llm_json_falls_back_after_one_retry()
    {
        var calls = 0;
        var t = await CreateWithHook(
            (_, _) => { calls++; return Task.FromResult("this is not json"); },
            $"Malformed {Guid.NewGuid():N}");

        Assert.Equal(2, calls); // retried exactly once
        Assert.Equal("needs_review", t.Status);
        Assert.Equal("Other", t.Category);
        Assert.Equal("P3", t.Priority);
        Assert.Equal(0.0, t.Confidence);
    }

    [Fact]
    public async Task Llm_timeout_falls_back()
    {
        var t = await CreateWithHook(
            (_, _) => throw new TaskCanceledException("simulated timeout"),
            $"Timeout {Guid.NewGuid():N}");

        Assert.Equal("needs_review", t.Status);
        Assert.Equal(0.0, t.Confidence);
    }

    [Fact]
    public async Task Approve_sets_status_and_decided_fields()
    {
        var client = Client();
        var t = await CreateTicket(client, $"Approve {Guid.NewGuid():N}");

        var resp = await client.PostAsync($"/tickets/{t.Id}/approve", null);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, resp.StatusCode);

        using var c = Db.Open();
        var after = Db.GetTicket(c, t.Id)!;
        Assert.Equal("approved", after.Status);
        Assert.Equal("demo-user", after.DecidedBy);
        Assert.NotNull(after.DecidedAt);
        Assert.Equal(t.Category, after.Category); // AI suggestion accepted as-is
    }

    [Fact]
    public async Task Override_applies_human_values()
    {
        var client = Client();
        var t = await CreateTicket(client, $"Override {Guid.NewGuid():N}");

        var resp = await client.PostAsync($"/tickets/{t.Id}/override", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["category"] = "Software",
                ["priority"] = "P3",
                ["team"] = "Applications",
            }));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, resp.StatusCode);

        using var c = Db.Open();
        var after = Db.GetTicket(c, t.Id)!;
        Assert.Equal("approved", after.Status);
        Assert.Equal("Software", after.Category);
        Assert.Equal("P3", after.Priority);
        Assert.Equal("Applications", after.Team);
        Assert.Equal("demo-user", after.DecidedBy);
    }

    [Fact]
    public async Task Override_rejects_values_outside_enums()
    {
        var client = Client();
        var t = await CreateTicket(client, $"BadOverride {Guid.NewGuid():N}");

        var resp = await client.PostAsync($"/tickets/{t.Id}/override", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["category"] = "Gadgets", ["priority"] = "P1", ["team"] = "Network Ops" }));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Review_queue_flags_low_confidence()
    {
        var t = await CreateWithHook(
            (_, _) => Task.FromResult("""
                {"category":"Other","priority":"P3","suggested_team":"Service Desk",
                 "summary":"Vague ticket.","confidence":0.4}
                """),
            $"LowConf {Guid.NewGuid():N}");

        var html = await Client().GetStringAsync("/review");
        Assert.Contains(t.Subject, html);
        Assert.Contains("Needs review", html);
    }

    [Fact]
    public async Task Every_action_writes_an_audit_event()
    {
        var client = Client();
        var t = await CreateTicket(client, $"Audit {Guid.NewGuid():N}");
        await client.PostAsync($"/tickets/{t.Id}/approve", null);

        using var c = Db.Open();
        var actions = Db.Events(c).Where(e => e.TicketId == t.Id).Select(e => e.Action).ToHashSet();
        Assert.Superset(new HashSet<string> { "created", "ai_triaged", "approved" }, actions);
    }

    [Fact]
    public async Task Override_event_records_before_and_after()
    {
        var client = Client();
        var t = await CreateTicket(client, $"AuditOverride {Guid.NewGuid():N}");
        await client.PostAsync($"/tickets/{t.Id}/override", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["category"] = "Software", ["priority"] = "P3", ["team"] = "Applications" }));

        using var c = Db.Open();
        var e = Db.Events(c).Single(e => e.TicketId == t.Id && e.Action == "overridden");
        Assert.Contains("\"before\"", e.Detail);
        Assert.Contains("Network", e.Detail);   // AI's suggestion
        Assert.Contains("Software", e.Detail);  // human's decision
    }

    [Fact]
    public async Task Override_with_unchanged_values_counts_as_approval()
    {
        var client = Client();
        var t = await CreateTicket(client, $"NoChange {Guid.NewGuid():N}");
        await client.PostAsync($"/tickets/{t.Id}/override", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["category"] = t.Category!, ["priority"] = t.Priority!, ["team"] = t.Team!,
            }));

        using var c = Db.Open();
        var events = Db.Events(c).Where(e => e.TicketId == t.Id).ToList();
        Assert.DoesNotContain(events, e => e.Action == "overridden");
        Assert.Contains(events, e => e.Action == "approved");
    }

    [Fact]
    public async Task Stats_reflect_override_rate()
    {
        using (var c = Db.Open()) { Db.Exec(c, "DELETE FROM tickets"); Db.Exec(c, "DELETE FROM events"); }
        var client = Client();

        var a = await CreateTicket(client, $"Stats1 {Guid.NewGuid():N}");
        var b = await CreateTicket(client, $"Stats2 {Guid.NewGuid():N}");
        await client.PostAsync($"/tickets/{a.Id}/approve", null);
        await client.PostAsync($"/tickets/{b.Id}/override", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["category"] = "Software", ["priority"] = "P3", ["team"] = "Applications" }));

        using var c2 = Db.Open();
        var stats = Db.Stats(c2);
        Assert.Equal(2, stats.Total);
        Assert.Equal(0.5, stats.OverrideRate);
        Assert.Equal(0.95, stats.AvgConfidence);
    }

    [Fact]
    public async Task Out_of_enum_values_fall_back()
    {
        var t = await CreateWithHook(
            (_, _) => Task.FromResult("""
                {"category":"Gadgets","priority":"P9","suggested_team":"A-Team",
                 "summary":"x","confidence":0.9}
                """),
            $"BadEnum {Guid.NewGuid():N}");

        Assert.Equal("needs_review", t.Status);
        Assert.Equal("Other", t.Category);
    }
}
