using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

public class ApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    static ApiTests() => Environment.SetEnvironmentVariable("TRIAGEDESK_DB",
        Path.Combine(Path.GetTempPath(), $"triagedesk_test_{Guid.NewGuid():N}.db"));

    readonly WebApplicationFactory<Program> factory;

    public ApiTests(WebApplicationFactory<Program> factory) => this.factory = factory;

    HttpClient Client() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    static Dictionary<string, string> TicketForm(string subject) => new()
    {
        ["subject"] = subject,
        ["body"] = "test body for " + subject,
    };

    async Task<Ticket> CreateTicket(HttpClient client, string subject)
    {
        var resp = await client.PostAsync("/tickets", new FormUrlEncodedContent(TicketForm(subject)));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, resp.StatusCode);
        using var c = Db.Open();
        return Db.Tickets(c, "WHERE subject = $s", ("$s", subject)).Single();
    }

    [Fact]
    public async Task Health_ok()
    {
        var resp = await Client().GetAsync("/health");
        resp.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Create_ticket_persists_and_lists()
    {
        var client = Client();
        var subject = $"Test ticket {Guid.NewGuid():N}";
        await CreateTicket(client, subject);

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
}
