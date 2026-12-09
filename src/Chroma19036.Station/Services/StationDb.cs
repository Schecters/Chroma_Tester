using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Chroma19036.Station.Services;

public sealed record OutboxRow(long Seq, string Id, string Type, string At, string? EmployeeId, string Source, string Data);

public sealed record RunCounts(int Total, int Pass, int Fail);

/// <summary>SQLite ในเครื่อง (%ProgramData%\ChromaStation\station.db): outbox ที่รอส่ง server, ผลเทส, snapshot ก่อนแก้</summary>
public sealed class StationDb
{
    readonly string cs;

    public StationDb(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        cs = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
    }

    SqliteConnection Open()
    {
        var c = new SqliteConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

    public void Init()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS outbox(
              seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, type TEXT NOT NULL, at TEXT NOT NULL,
              employee_id TEXT, source TEXT NOT NULL, data TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS runs(
              id INTEGER PRIMARY KEY AUTOINCREMENT, started_at TEXT NOT NULL, ended_at TEXT, source TEXT, sn TEXT, employee_id TEXT,
              memory_no INTEGER, memory_name TEXT, result TEXT NOT NULL, fail_step INTEGER, fail_code INTEGER, fail_text TEXT,
              reason TEXT, steps TEXT);
            CREATE INDEX IF NOT EXISTS ix_runs_started ON runs(started_at);
            CREATE TABLE IF NOT EXISTS snapshots(
              id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, reason TEXT NOT NULL, data TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        using var del = c.CreateCommand();
        del.CommandText = "DELETE FROM snapshots WHERE at < $cut";
        del.Parameters.AddWithValue("$cut", DateTimeOffset.Now.AddDays(-90).ToString("yyyy-MM-dd HH:mm:ss.fff"));
        del.ExecuteNonQuery();
    }

    // ---------------- outbox ----------------

    public void InsertOutbox(string id, string type, string at, string? employeeId, string source, string data)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO outbox(id,type,at,employee_id,source,data) VALUES($id,$t,$at,$e,$s,$d)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$at", at);
        cmd.Parameters.AddWithValue("$e", (object?)employeeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$s", source);
        cmd.Parameters.AddWithValue("$d", data);
        cmd.ExecuteNonQuery();
    }

    public List<OutboxRow> PeekOutbox(int limit)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT seq,id,type,at,employee_id,source,data FROM outbox ORDER BY seq LIMIT $n";
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<OutboxRow>();
        while (r.Read())
            list.Add(new OutboxRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6)));
        return list;
    }

    public int DeleteOutbox(IEnumerable<string> ids)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var n = 0;
        foreach (var id in ids)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM outbox WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            n += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return n;
    }

    public void MarkAttempt(IEnumerable<long> seqs)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var s in seqs)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE outbox SET attempts=attempts+1 WHERE seq=$s";
            cmd.Parameters.AddWithValue("$s", s);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public int OutboxCount()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM outbox";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ---------------- runs ----------------

    public long CreateRun(string startedAt, string source, string? sn, string? employeeId, int memoryNo, string? memoryName)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO runs(started_at,source,sn,employee_id,memory_no,memory_name,result) VALUES($at,$src,$sn,$e,$m,$mn,'Running');
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$at", startedAt);
        cmd.Parameters.AddWithValue("$src", source);
        cmd.Parameters.AddWithValue("$sn", (object?)sn ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$e", (object?)employeeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$m", memoryNo);
        cmd.Parameters.AddWithValue("$mn", (object?)memoryName ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    public void CompleteRun(long id, string endedAt, string result, int failStep, int failCode, string? failText, string? reason, object steps)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            UPDATE runs SET ended_at=$e, result=$r, fail_step=$fs, fail_code=$fc, fail_text=$ft, reason=$re, steps=$st WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$e", endedAt);
        cmd.Parameters.AddWithValue("$r", result);
        cmd.Parameters.AddWithValue("$fs", failStep);
        cmd.Parameters.AddWithValue("$fc", failCode);
        cmd.Parameters.AddWithValue("$ft", (object?)failText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$re", (object?)reason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$st", JsonSerializer.Serialize(steps, StationSettings.JsonCompact));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>ยอดเทสตั้งแต่ from (เวลาเครื่อง) — นับเฉพาะรอบที่จบแล้ว</summary>
    public RunCounts CountRuns(DateTime from, DateTime to)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), COALESCE(SUM(result='PASS'),0), COALESCE(SUM(result='FAIL'),0)
            FROM runs WHERE started_at >= $f AND started_at < $t AND result <> 'Running'
            """;
        cmd.Parameters.AddWithValue("$f", from.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        cmd.Parameters.AddWithValue("$t", to.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        using var r = cmd.ExecuteReader();
        r.Read();
        return new RunCounts(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    // ---------------- snapshots ----------------

    public void AddSnapshot(string reason, object data)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO snapshots(at,reason,data) VALUES($at,$r,$d)";
        cmd.Parameters.AddWithValue("$at", Now());
        cmd.Parameters.AddWithValue("$r", reason);
        cmd.Parameters.AddWithValue("$d", JsonSerializer.Serialize(data, StationSettings.JsonCompact));
        cmd.ExecuteNonQuery();
    }
}
