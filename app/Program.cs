using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

Db.Init();

if (args.Contains("seed")) { Seed.Run(); return; }

app.MapGet("/health", () => Results.Json(new { ok = true }));

app.MapGet("/", () =>
{
    using var c = Db.Open();
    return Results.Content(Html.Index(Db.Tickets(c), Db.Stats(c)), "text/html");
});

// ponytail: raw form reads, no antiforgery — single local demo user
app.MapPost("/tickets", async (HttpRequest req) =>
{
    var form = await req.ReadFormAsync();
    string subject = form["subject"].ToString().Trim(), body = form["body"].ToString().Trim();
    if (subject is "" || body is "") return Results.BadRequest("subject and body are required");

    using var c = Db.Open();
    var id = Db.InsertTicket(c, DateTime.UtcNow.ToString("o"), subject, body);
    Db.AddEvent(c, id, "demo-user", "created");

    // ponytail: synchronous LLM call, ~2-3s page response — no queue at demo scale
    var t = await Triage.Classify(subject, body);
    var status = t.Confidence == 0.0 ? "needs_review" : "triaged";
    Db.Exec(c, """
        UPDATE tickets SET status = $st, category = $c, priority = $p,
          suggested_team = $t, summary = $m, confidence = $f WHERE id = $id
        """,
        ("$st", status), ("$c", t.Category), ("$p", t.Priority), ("$t", t.Team),
        ("$m", t.Summary), ("$f", t.Confidence), ("$id", id));
    Db.AddEvent(c, id, "ai", "ai_triaged", JsonSerializer.Serialize(t));
    return Results.Redirect("/");
});

app.MapGet("/review", () =>
{
    using var c = Db.Open();
    // low-confidence first — this is the user-in-the-loop queue
    var tickets = Db.Tickets(c, """
        WHERE status IN ('triaged', 'needs_review')
        ORDER BY CASE WHEN COALESCE(confidence, 0) < 0.7 THEN 0 ELSE 1 END, id DESC
        """);
    return Results.Content(Html.Review(tickets), "text/html");
});

app.MapPost("/tickets/{id:long}/approve", (long id) =>
{
    using var c = Db.Open();
    if (Db.GetTicket(c, id) is null) return Results.NotFound();
    Db.Exec(c, "UPDATE tickets SET status = 'approved', decided_by = 'demo-user', decided_at = $n WHERE id = $id",
        ("$n", DateTime.UtcNow.ToString("o")), ("$id", id)); // ponytail: no auth — decided_by hardcoded until a 2nd user exists
    Db.AddEvent(c, id, "demo-user", "approved");
    return Results.Redirect("/review");
});

app.MapPost("/tickets/{id:long}/override", async (long id, HttpRequest req) =>
{
    var form = await req.ReadFormAsync();
    string cat = form["category"].ToString(), pri = form["priority"].ToString(), team = form["team"].ToString();
    if (!Triage.Categories.Contains(cat) || !Triage.Priorities.Contains(pri) || !Triage.Teams.Contains(team))
        return Results.BadRequest("invalid category, priority, or team");

    using var c = Db.Open();
    var t = Db.GetTicket(c, id);
    if (t is null) return Results.NotFound();

    Db.Exec(c, """
        UPDATE tickets SET status = 'approved', category = $c, priority = $p, suggested_team = $t,
          decided_by = 'demo-user', decided_at = $n WHERE id = $id
        """,
        ("$c", cat), ("$p", pri), ("$t", team), ("$n", DateTime.UtcNow.ToString("o")), ("$id", id));

    // an "override" that changes nothing is really an approval — keeps the override-rate metric honest
    if (cat != t.Category || pri != t.Priority || team != t.Team)
        Db.AddEvent(c, id, "demo-user", "overridden", JsonSerializer.Serialize(new
        {
            before = new { category = t.Category, priority = t.Priority, team = t.Team },
            after = new { category = cat, priority = pri, team },
        }));
    else
        Db.AddEvent(c, id, "demo-user", "approved");
    return Results.Redirect("/review");
});

app.MapGet("/audit", () =>
{
    using var c = Db.Open();
    return Results.Content(Html.Audit(Db.Events(c)), "text/html");
});

app.Run();

public partial class Program { } // test host entry point
