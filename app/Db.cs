using Microsoft.Data.Sqlite;

public record Ticket(long Id, string CreatedAt, string Subject, string Body, string Status,
    string? Category, string? Priority, string? Team, string? Summary, double? Confidence,
    string? DecidedBy, string? DecidedAt);

public record Event(long Id, long TicketId, string Ts, string Actor, string Action,
    string? Detail, string? Subject);

public static class Db
{
    // repo root = nearest ancestor of the binary that has seed_tickets.json; makes paths cwd-independent
    public static readonly string Root = FindRoot();

    static string FindRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(System.IO.Path.Combine(dir, "seed_tickets.json")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? ".";
    }

    // ponytail: sqlite file, no ORM, no migrations — delete the file and re-seed while schema is fluid
    static string Path => Environment.GetEnvironmentVariable("TRIAGEDESK_DB")
        ?? System.IO.Path.Combine(Root, "app.db");

    public static SqliteConnection Open()
    {
        var c = new SqliteConnection($"Data Source={Path}");
        c.Open();
        return c;
    }

    public static void Init()
    {
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS tickets (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              created_at TEXT NOT NULL,
              subject TEXT NOT NULL,
              body TEXT NOT NULL,
              status TEXT NOT NULL DEFAULT 'new',       -- new | triaged | needs_review | approved
              category TEXT, priority TEXT, suggested_team TEXT,
              summary TEXT, confidence REAL,
              decided_by TEXT, decided_at TEXT
            )
            """);
        Exec(c, """
            CREATE TABLE IF NOT EXISTS events (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              ticket_id INTEGER NOT NULL,
              ts TEXT NOT NULL,
              actor TEXT NOT NULL,           -- 'system' | 'ai' | 'demo-user'
              action TEXT NOT NULL,          -- created | ai_triaged | approved | overridden
              detail TEXT                    -- JSON blob: before/after values
            )
            """);
    }

    public static void AddEvent(SqliteConnection c, long ticketId, string actor, string action,
        string? detail = null, string? ts = null) =>
        Exec(c, "INSERT INTO events (ticket_id, ts, actor, action, detail) VALUES ($t, $ts, $ac, $an, $d)",
            ("$t", ticketId), ("$ts", ts ?? DateTime.UtcNow.ToString("o")), ("$ac", actor), ("$an", action), ("$d", detail));

    public static List<Event> Events(SqliteConnection c)
    {
        using var cmd = Command(c, """
            SELECT e.id, e.ticket_id, e.ts, e.actor, e.action, e.detail, t.subject
            FROM events e LEFT JOIN tickets t ON t.id = e.ticket_id
            ORDER BY e.ts DESC, e.id DESC
            """, []);
        using var r = cmd.ExecuteReader();
        var list = new List<Event>();
        while (r.Read())
            list.Add(new Event(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
                Str(r, 5), Str(r, 6)));
        return list;
    }

    // The three honest numbers: volume, whether the AI earns trust, how sure it claims to be.
    public static (long Total, double? OverrideRate, double? AvgConfidence) Stats(SqliteConnection c)
    {
        var total = (long)Scalar(c, "SELECT COUNT(*) FROM tickets")!;
        var decisions = (long)Scalar(c, "SELECT COUNT(*) FROM events WHERE action IN ('approved', 'overridden')")!;
        var overridden = (long)Scalar(c, "SELECT COUNT(*) FROM events WHERE action = 'overridden'")!;
        var avgConf = Scalar(c, "SELECT AVG(confidence) FROM tickets WHERE confidence IS NOT NULL") as double?;
        return (total, decisions == 0 ? null : (double)overridden / decisions, avgConf);
    }

    public static void Exec(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, sql, args);
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c, sql, args);
        return cmd.ExecuteScalar();
    }

    public static long InsertTicket(SqliteConnection c, string createdAt, string subject, string body)
    {
        Exec(c, "INSERT INTO tickets (created_at, subject, body, status) VALUES ($ca, $s, $b, 'new')",
            ("$ca", createdAt), ("$s", subject), ("$b", body));
        return (long)Scalar(c, "SELECT last_insert_rowid()")!;
    }

    public static Ticket? GetTicket(SqliteConnection c, long id) =>
        Tickets(c, "WHERE id = $id", ("$id", id)).FirstOrDefault();

    public static List<Ticket> Tickets(SqliteConnection c, string tail = "ORDER BY id DESC",
        params (string Name, object? Value)[] args)
    {
        using var cmd = Command(c,
            $"SELECT id, created_at, subject, body, status, category, priority, suggested_team, " +
            $"summary, confidence, decided_by, decided_at FROM tickets {tail}", args);
        using var r = cmd.ExecuteReader();
        var list = new List<Ticket>();
        while (r.Read())
            list.Add(new Ticket(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                Str(r, 5), Str(r, 6), Str(r, 7), Str(r, 8),
                r.IsDBNull(9) ? null : r.GetDouble(9), Str(r, 10), Str(r, 11)));
        return list;
    }

    static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    static SqliteCommand Command(SqliteConnection c, string sql, (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}
