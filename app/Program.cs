var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

Db.Init();

if (args.Contains("seed")) { Seed.Run(); return; }

app.MapGet("/health", () => Results.Json(new { ok = true }));

app.MapGet("/", () =>
{
    using var c = Db.Open();
    return Results.Content(Html.Index(Db.Tickets(c)), "text/html");
});

// ponytail: raw form reads, no antiforgery — single local demo user
app.MapPost("/tickets", async (HttpRequest req) =>
{
    var form = await req.ReadFormAsync();
    string subject = form["subject"].ToString().Trim(), body = form["body"].ToString().Trim();
    if (subject is "" || body is "") return Results.BadRequest("subject and body are required");

    using var c = Db.Open();
    var id = Db.InsertTicket(c, DateTime.UtcNow.ToString("o"), subject, body);

    // ponytail: synchronous LLM call, ~2-3s page response — no queue at demo scale
    var t = await Triage.Classify(subject, body);
    var status = t.Confidence == 0.0 ? "needs_review" : "triaged";
    Db.Exec(c, """
        UPDATE tickets SET status = $st, category = $c, priority = $p,
          suggested_team = $t, summary = $m, confidence = $f WHERE id = $id
        """,
        ("$st", status), ("$c", t.Category), ("$p", t.Priority), ("$t", t.Team),
        ("$m", t.Summary), ("$f", t.Confidence), ("$id", id));
    return Results.Redirect("/");
});

app.Run();

public partial class Program { } // test host entry point
