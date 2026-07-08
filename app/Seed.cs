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
        Db.Exec(c, "DELETE FROM events");

        foreach (var t in tickets)
        {
            var createdAt = DateTime.UtcNow.AddHours(-t.GetProperty("hours_ago").GetDouble());
            var status = t.GetProperty("status").GetString()!;
            var decided = status == "approved";
            string cat = t.GetProperty("category").GetString()!,
                pri = t.GetProperty("priority").GetString()!,
                team = t.GetProperty("team").GetString()!;
            // when the seed represents an override, ai_* holds the AI's original suggestion
            var overridden = t.TryGetProperty("ai_category", out _);
            string aiCat = overridden ? t.GetProperty("ai_category").GetString()! : cat,
                aiPri = overridden ? t.GetProperty("ai_priority").GetString()! : pri,
                aiTeam = overridden ? t.GetProperty("ai_team").GetString()! : team;
            var summary = t.GetProperty("summary").GetString()!;
            var confidence = t.GetProperty("confidence").GetDouble();

            Db.Exec(c, """
                INSERT INTO tickets (created_at, subject, body, status, category, priority,
                  suggested_team, summary, confidence, decided_by, decided_at)
                VALUES ($ca, $s, $b, $st, $c, $p, $t, $m, $f, $db, $da)
                """,
                ("$ca", createdAt.ToString("o")),
                ("$s", t.GetProperty("subject").GetString()),
                ("$b", t.GetProperty("body").GetString()),
                ("$st", status), ("$c", cat), ("$p", pri), ("$t", team),
                ("$m", summary), ("$f", confidence),
                ("$db", decided ? "demo-user" : null),
                ("$da", decided ? createdAt.AddHours(1).ToString("o") : null));
            var id = (long)Db.Scalar(c, "SELECT last_insert_rowid()")!;

            Db.AddEvent(c, id, "system", "created", ts: createdAt.ToString("o"));
            Db.AddEvent(c, id, "ai", "ai_triaged",
                JsonSerializer.Serialize(new TriageResult(aiCat, aiPri, aiTeam, summary, confidence)),
                createdAt.AddSeconds(5).ToString("o"));
            if (decided)
                Db.AddEvent(c, id, "demo-user", overridden ? "overridden" : "approved",
                    overridden
                        ? JsonSerializer.Serialize(new
                        {
                            before = new { category = aiCat, priority = aiPri, team = aiTeam },
                            after = new { category = cat, priority = pri, team },
                        })
                        : null,
                    createdAt.AddHours(1).ToString("o"));
        }
        Console.WriteLine($"Seeded {tickets.Count} tickets.");
    }
}
