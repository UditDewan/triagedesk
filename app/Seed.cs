using System.Text.Json;

public static class Seed
{
    // ponytail: seed wipes and reloads — deterministic demo reset, run from repo root
    public static void Run()
    {
        var tickets = JsonSerializer.Deserialize<List<JsonElement>>(
            File.ReadAllText(Path.Combine(Db.Root, "seed_tickets.json")))!;
        using var c = Db.Open();
        Db.Exec(c, "DELETE FROM tickets");

        foreach (var t in tickets)
        {
            var createdAt = DateTime.UtcNow.AddHours(-t.GetProperty("hours_ago").GetDouble());
            var status = t.GetProperty("status").GetString()!;
            var decided = status == "approved";
            Db.Exec(c, """
                INSERT INTO tickets (created_at, subject, body, status, category, priority,
                  suggested_team, summary, confidence, decided_by, decided_at)
                VALUES ($ca, $s, $b, $st, $c, $p, $t, $m, $f, $db, $da)
                """,
                ("$ca", createdAt.ToString("o")),
                ("$s", t.GetProperty("subject").GetString()),
                ("$b", t.GetProperty("body").GetString()),
                ("$st", status),
                ("$c", t.GetProperty("category").GetString()),
                ("$p", t.GetProperty("priority").GetString()),
                ("$t", t.GetProperty("team").GetString()),
                ("$m", t.GetProperty("summary").GetString()),
                ("$f", t.GetProperty("confidence").GetDouble()),
                ("$db", decided ? "demo-user" : null),
                ("$da", decided ? createdAt.AddHours(1).ToString("o") : null));
        }
        Console.WriteLine($"Seeded {tickets.Count} tickets.");
    }
}
