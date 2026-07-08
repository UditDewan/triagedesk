using System.Net;

// ponytail: interpolated C# strings instead of a template engine — three pages of tables and forms
public static class Html
{
    public static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    public static string Layout(string title, string body) => $$"""
        <!doctype html>
        <html><head><meta charset="utf-8"><title>{{E(title)}} — TriageDesk</title>
        <style>
          body { font-family: system-ui, sans-serif; margin: 2rem auto; max-width: 72rem; padding: 0 1rem; color: #222; }
          table { border-collapse: collapse; width: 100%; margin-top: 1rem; }
          th, td { border: 1px solid #ccc; padding: .4rem .6rem; text-align: left; vertical-align: top; }
          th { background: #f2f2f2; }
          nav a { margin-right: 1.2rem; }
          input[type=text], textarea, select { font: inherit; padding: .3rem; }
          button { font: inherit; padding: .3rem .8rem; cursor: pointer; }
          .badge { background: #c0392b; color: #fff; padding: .1rem .45rem; border-radius: .3rem; font-size: .8rem; white-space: nowrap; }
          .prio-P1 { color: #c0392b; font-weight: bold; }
          .prio-P2 { color: #d35400; font-weight: bold; }
          .muted { color: #777; }
          .stats { display: flex; gap: 1.5rem; margin: 1rem 0; }
          .stats div { border: 1px solid #ccc; border-radius: .4rem; padding: .5rem 1.2rem; }
          .stats b { display: block; font-size: 1.5rem; }
        </style></head>
        <body>
        <h1>TriageDesk</h1>
        <nav><a href="/">Tickets</a><a href="/review">Review</a><a href="/audit">Audit</a></nav>
        {{body}}
        </body></html>
        """;

    public static string Index(List<Ticket> tickets, (long Total, double? OverrideRate, double? AvgConfidence) stats)
    {
        var rows = string.Join("\n", tickets.Select(t => $"""
            <tr>
              <td>{t.Id}</td>
              <td>{E(t.Subject)}<br><span class="muted">{E(Trunc(t.Body, 90))}</span></td>
              <td>{E(t.Status)}</td>
              <td>{E(t.Category)}</td>
              <td class="prio-{E(t.Priority)}">{E(t.Priority)}</td>
              <td>{E(t.Team)}</td>
              <td>{E(t.Summary)}</td>
              <td>{Conf(t.Confidence)}</td>
            </tr>
            """));
        return Layout("Tickets", $"""
            <div class="stats">
              <div><b>{stats.Total}</b>total tickets</div>
              <div><b>{(stats.OverrideRate is { } o ? o.ToString("0%") : "–")}</b>override rate</div>
              <div><b>{(stats.AvgConfidence is { } a ? a.ToString("0.00") : "–")}</b>avg. confidence</div>
            </div>
            <h2>New ticket</h2>
            <form method="post" action="/tickets">
              <p><input type="text" name="subject" placeholder="Subject" size="60" required></p>
              <p><textarea name="body" placeholder="Describe the problem" rows="3" cols="62" required></textarea></p>
              <p><button>Submit</button></p>
            </form>
            <h2>Tickets</h2>
            <table>
              <tr><th>#</th><th>Subject</th><th>Status</th><th>Category</th><th>Priority</th><th>Team</th><th>AI summary</th><th>Conf.</th></tr>
              {rows}
            </table>
            """);
    }

    public static string Review(List<Ticket> tickets)
    {
        var rows = string.Join("\n", tickets.Select(t => $"""
            <tr>
              <td>{t.Id}{(t.Confidence < 0.7 ? " <span class=\"badge\">Needs review</span>" : "")}</td>
              <td>{E(t.Subject)}<br><span class="muted">{E(Trunc(t.Body, 90))}</span></td>
              <td>{E(t.Summary)}<br><span class="muted">AI: {E(t.Category)} / {E(t.Priority)} / {E(t.Team)} · conf {Conf(t.Confidence)}</span></td>
              <td>
                <form method="post" action="/tickets/{t.Id}/approve"><button>Approve</button></form>
              </td>
              <td>
                <form method="post" action="/tickets/{t.Id}/override">
                  <select name="category">{Options(Triage.Categories, t.Category)}</select>
                  <select name="priority">{Options(Triage.Priorities, t.Priority)}</select>
                  <select name="team">{Options(Triage.Teams, t.Team)}</select>
                  <button>Save override</button>
                </form>
              </td>
            </tr>
            """));
        return Layout("Review", $"""
            <h2>Review queue</h2>
            <p class="muted">AI suggestions awaiting a human decision. Low-confidence tickets are flagged and sorted first.</p>
            <table>
              <tr><th>#</th><th>Ticket</th><th>AI suggestion</th><th></th><th>Override</th></tr>
              {rows}
            </table>
            """);
    }

    public static string Audit(List<Event> events)
    {
        var rows = string.Join("\n", events.Select(e => $"""
            <tr>
              <td>{E(e.Ts[..16].Replace("T", " "))}</td>
              <td>#{e.TicketId} {E(e.Subject)}</td>
              <td>{E(e.Actor)}</td>
              <td>{E(e.Action)}</td>
              <td>{Detail(e)}</td>
            </tr>
            """));
        return Layout("Audit", $"""
            <h2>Audit trail</h2>
            <p class="muted">Every create, AI triage, approval, and override — newest first.</p>
            <table>
              <tr><th>When (UTC)</th><th>Ticket</th><th>Actor</th><th>Action</th><th>Detail</th></tr>
              {rows}
            </table>
            """);
    }

    static string Detail(Event e)
    {
        if (e.Detail is null) return "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(e.Detail);
            var r = doc.RootElement;
            if (e.Action == "overridden") // before → after, the governance exhibit
            {
                var b = r.GetProperty("before");
                var a = r.GetProperty("after");
                return $"{Triple(b)} <b>→</b> {Triple(a)}";
            }
            if (e.Action == "ai_triaged")
                return E($"{r.GetProperty("Category")} / {r.GetProperty("Priority")} / {r.GetProperty("Team")}" +
                         $" · conf {r.GetProperty("Confidence").GetDouble():0.00}");
        }
        catch { /* unparseable detail — show raw below */ }
        return E(e.Detail);
    }

    static string Triple(System.Text.Json.JsonElement e) =>
        E($"{e.GetProperty("category")} / {e.GetProperty("priority")} / {e.GetProperty("team")}");

    static string Options(string[] values, string? selected) => string.Join("",
        values.Select(v => $"<option{(v == selected ? " selected" : "")}>{E(v)}</option>"));

    public static string Conf(double? c) => c is null ? "" : c.Value.ToString("0.00");

    static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
