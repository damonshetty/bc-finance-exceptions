using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace BcExceptions.Audit;

public sealed record AuditInput(string ExceptionId, string Decision, string Reviewer, string Note, string PromptVersion,
    IReadOnlyList<string> CitedRecordIds, string ProposedAction, string ExplainerMode);

public sealed record AuditEntry(long Seq, DateTimeOffset TimestampUtc, string ExceptionId, string Decision, string Reviewer, string Note,
    string PromptVersion, IReadOnlyList<string> CitedRecordIds, string ProposedAction, string ExplainerMode, string PrevHash, string RowHash);

public sealed record AuditVerification(bool Valid, int Rows, long? BrokenAtSeq, string Detail);

/// <summary>
/// Append-only decision log in SQLite. Immutability is enforced twice: database triggers abort any UPDATE/DELETE, and each row carries a SHA-256
/// hash chained to the previous row, so a tampered or removed row is detectable by Verify(). (A DB admin could still drop the triggers - the hash chain is what exposes that.)
/// </summary>
public sealed class AuditStore
{
    public static readonly string[] Decisions = { "Approve", "Reject", "Escalate" };
    const string Genesis = "GENESIS";
    readonly string _cs;
    readonly TimeProvider _clock;
    readonly object _lock = new();

    public AuditStore(string path, TimeProvider clock)
    {
        _cs = $"Data Source={path};Pooling=False";
        _clock = clock;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var c = Open();
        Exec(c, @"CREATE TABLE IF NOT EXISTS audit_log(
            seq INTEGER PRIMARY KEY AUTOINCREMENT, ts_utc TEXT NOT NULL, exception_id TEXT NOT NULL, decision TEXT NOT NULL, reviewer TEXT NOT NULL,
            note TEXT NOT NULL, prompt_version TEXT NOT NULL, cited_record_ids TEXT NOT NULL, proposed_action TEXT NOT NULL, explainer_mode TEXT NOT NULL,
            prev_hash TEXT NOT NULL, row_hash TEXT NOT NULL)");
        Exec(c, "CREATE TRIGGER IF NOT EXISTS audit_log_no_update BEFORE UPDATE ON audit_log BEGIN SELECT RAISE(ABORT, 'audit_log is append-only'); END");
        Exec(c, "CREATE TRIGGER IF NOT EXISTS audit_log_no_delete BEFORE DELETE ON audit_log BEGIN SELECT RAISE(ABORT, 'audit_log is append-only'); END");
    }

    SqliteConnection Open() { var c = new SqliteConnection(_cs); c.Open(); return c; }
    static void Exec(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    public string ConnectionString => _cs;

    public static string Hash(string prev, string ts, AuditInput i) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("|", prev, ts, i.ExceptionId, i.Decision, i.Reviewer, i.Note, i.PromptVersion, string.Join(",", i.CitedRecordIds), i.ProposedAction, i.ExplainerMode)))).ToLowerInvariant();

    public AuditEntry Append(AuditInput input)
    {
        lock (_lock)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            string prev = Genesis;
            using (var q = c.CreateCommand()) { q.Transaction = tx; q.CommandText = "SELECT row_hash FROM audit_log ORDER BY seq DESC LIMIT 1"; prev = q.ExecuteScalar() as string ?? Genesis; }
            var ts = _clock.GetUtcNow().ToString("o", CultureInfo.InvariantCulture);
            var hash = Hash(prev, ts, input);
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO audit_log(ts_utc,exception_id,decision,reviewer,note,prompt_version,cited_record_ids,proposed_action,explainer_mode,prev_hash,row_hash)
                VALUES(@ts,@ex,@d,@r,@n,@pv,@cr,@pa,@em,@ph,@rh); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("@ts", ts); cmd.Parameters.AddWithValue("@ex", input.ExceptionId); cmd.Parameters.AddWithValue("@d", input.Decision);
            cmd.Parameters.AddWithValue("@r", input.Reviewer); cmd.Parameters.AddWithValue("@n", input.Note); cmd.Parameters.AddWithValue("@pv", input.PromptVersion);
            cmd.Parameters.AddWithValue("@cr", string.Join(",", input.CitedRecordIds)); cmd.Parameters.AddWithValue("@pa", input.ProposedAction);
            cmd.Parameters.AddWithValue("@em", input.ExplainerMode); cmd.Parameters.AddWithValue("@ph", prev); cmd.Parameters.AddWithValue("@rh", hash);
            var seq = (long)cmd.ExecuteScalar()!;
            tx.Commit();
            return new AuditEntry(seq, DateTimeOffset.Parse(ts, CultureInfo.InvariantCulture), input.ExceptionId, input.Decision, input.Reviewer, input.Note,
                input.PromptVersion, input.CitedRecordIds, input.ProposedAction, input.ExplainerMode, prev, hash);
        }
    }

    public IReadOnlyList<AuditEntry> List(string? exceptionId = null)
    {
        lock (_lock)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT seq,ts_utc,exception_id,decision,reviewer,note,prompt_version,cited_record_ids,proposed_action,explainer_mode,prev_hash,row_hash FROM audit_log" +
                              (exceptionId != null ? " WHERE exception_id=@e" : "") + " ORDER BY seq";
            if (exceptionId != null) cmd.Parameters.AddWithValue("@e", exceptionId);
            using var r = cmd.ExecuteReader();
            var list = new List<AuditEntry>();
            while (r.Read())
                list.Add(new AuditEntry(r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    r.GetString(6), r.GetString(7).Split(',', StringSplitOptions.RemoveEmptyEntries), r.GetString(8), r.GetString(9), r.GetString(10), r.GetString(11)));
            return list;
        }
    }

    public Dictionary<string, string> LatestDecisions() =>
        List().GroupBy(e => e.ExceptionId).ToDictionary(g => g.Key, g => g.Last().Decision);

    public AuditVerification Verify()
    {
        var rows = List();
        string prev = Genesis;
        foreach (var e in rows)
        {
            var input = new AuditInput(e.ExceptionId, e.Decision, e.Reviewer, e.Note, e.PromptVersion, e.CitedRecordIds, e.ProposedAction, e.ExplainerMode);
            var expected = Hash(prev, e.TimestampUtc.ToString("o", CultureInfo.InvariantCulture), input);
            if (e.PrevHash != prev || e.RowHash != expected)
                return new AuditVerification(false, rows.Count, e.Seq, $"Hash chain broken at seq {e.Seq}: the row was altered, or an earlier row was removed.");
            prev = e.RowHash;
        }
        return new AuditVerification(true, rows.Count, null, rows.Count == 0 ? "Empty log." : $"All {rows.Count} rows chain correctly from genesis.");
    }
}
