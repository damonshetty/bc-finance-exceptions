using System.Diagnostics.Metrics;
using BcExceptions.Audit;
using BcExceptions.Telemetry;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BcExceptions.Tests;

public class AuditStoreTests : IDisposable
{
    readonly string _dir = Fixture.TempDir("bcx-audit");
    readonly AuditStore _store;
    public AuditStoreTests() { _store = new AuditStore(Path.Combine(_dir, "audit.db"), TimeProvider.System); }
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    static AuditInput In(string ex, string decision, string note = "n") =>
        new(ex, decision, "d.shetty", note, "explain-2026-12-13.1", new[] { "PI-1", "PO-1" }, "HOLD_INVOICE_AND_QUERY_VENDOR", "local-mock");

    void Raw(string sql) { using var c = new SqliteConnection(_store.ConnectionString); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    [Fact]
    public void Append_records_every_required_field_and_chains_hashes()
    {
        var a = _store.Append(In("EXC-0001", "Approve"));
        var b = _store.Append(In("EXC-0002", "Reject", "wrong vendor"));
        Assert.Equal("GENESIS", a.PrevHash);
        Assert.Equal(a.RowHash, b.PrevHash);
        var rows = _store.List();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("EXC-0001", "Approve", "d.shetty", "explain-2026-12-13.1"), (rows[0].ExceptionId, rows[0].Decision, rows[0].Reviewer, rows[0].PromptVersion));
        Assert.Equal(new[] { "PI-1", "PO-1" }, rows[0].CitedRecordIds);
        Assert.True(rows[0].TimestampUtc > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.True(_store.Verify().Valid);
    }

    [Fact]
    public void Database_triggers_block_update_and_delete()
    {
        _store.Append(In("EXC-0001", "Approve"));
        var u = Assert.Throws<SqliteException>(() => Raw("UPDATE audit_log SET decision='Reject'"));
        Assert.Contains("append-only", u.Message);
        var d = Assert.Throws<SqliteException>(() => Raw("DELETE FROM audit_log"));
        Assert.Contains("append-only", d.Message);
        Assert.Single(_store.List());
    }

    [Fact]
    public void Hash_chain_detects_a_row_edited_after_dropping_the_triggers()
    {
        _store.Append(In("EXC-0001", "Approve")); _store.Append(In("EXC-0002", "Reject", "x")); _store.Append(In("EXC-0003", "Escalate", "y"));
        Raw("DROP TRIGGER audit_log_no_update");
        Raw("UPDATE audit_log SET decision='Approve' WHERE seq=2");
        var v = _store.Verify();
        Assert.False(v.Valid);
        Assert.Equal(2, v.BrokenAtSeq);
    }

    [Fact]
    public void Hash_chain_detects_a_removed_row()
    {
        _store.Append(In("EXC-0001", "Approve")); _store.Append(In("EXC-0002", "Reject", "x")); _store.Append(In("EXC-0003", "Escalate", "y"));
        Raw("DROP TRIGGER audit_log_no_delete");
        Raw("DELETE FROM audit_log WHERE seq=2");
        var v = _store.Verify();
        Assert.False(v.Valid);
        Assert.Equal(3, v.BrokenAtSeq);
    }

    [Fact]
    public void Latest_decision_per_exception_wins_and_log_keeps_the_history()
    {
        _store.Append(In("EXC-0001", "Escalate", "needs controller"));
        _store.Append(In("EXC-0001", "Approve"));
        Assert.Equal("Approve", _store.LatestDecisions()["EXC-0001"]);
        Assert.Equal(2, _store.List("EXC-0001").Count);
    }

    [Fact]
    public void Log_survives_reopening_the_database()
    {
        _store.Append(In("EXC-0001", "Approve"));
        var reopened = new AuditStore(Path.Combine(_dir, "audit.db"), TimeProvider.System);
        var next = reopened.Append(In("EXC-0002", "Reject", "x"));
        Assert.Equal(2, next.Seq);
        Assert.True(reopened.Verify().Valid);
    }
}

public class MetricsTests
{
    [Fact]
    public void Override_and_escalation_rates_are_computed_from_decisions()
    {
        var t = new AppTelemetry();
        t.RecordDecision("Approve"); t.RecordDecision("Reject"); t.RecordDecision("Escalate"); t.RecordDecision("Escalate");
        var d = t.Snapshot().Decisions;
        Assert.Equal((1, 1, 2, 4), (d.Approve, d.Reject, d.Escalate, d.Total));
        Assert.Equal(25.0, d.OverrideRatePct);
        Assert.Equal(50.0, d.EscalationRatePct);
    }

    [Fact]
    public void Rates_are_zero_not_NaN_before_any_decision()
    {
        var d = new AppTelemetry().Snapshot().Decisions;
        Assert.Equal(0, d.OverrideRatePct); Assert.Equal(0, d.Total);
    }

    [Fact]
    public void Latency_percentiles_and_token_totals()
    {
        var t = new AppTelemetry();
        for (int i = 1; i <= 100; i++) t.RecordExplain("ok", "local-mock", "v1", i, 10, 5, 0.000001m, "assumption");
        var s = t.Snapshot();
        Assert.Equal(100, s.Explain.Total);
        Assert.Equal(50, s.Explain.P50Ms); Assert.Equal(95, s.Explain.P95Ms);
        Assert.Equal((1000L, 500L), (s.Tokens.InputEstimated, s.Tokens.OutputEstimated));
        Assert.Equal(0m, s.Tokens.ActualCostUsd);
        Assert.Equal(0.0001m, s.Tokens.HostedEstimateUsd);
    }

    [Fact]
    public void Signals_are_emitted_on_a_standard_System_Diagnostics_meter_so_an_OpenTelemetry_exporter_could_subscribe()
    {
        var seen = new List<(string Instrument, long Value, string Tag)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == AppTelemetry.SourceName) l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((inst, v, tags, _) => seen.Add((inst.Name, v, string.Join(",", tags.ToArray().Select(x => x.Key + "=" + x.Value)))));
        listener.Start();
        var t = new AppTelemetry();
        t.RecordDecision("Reject");
        t.RecordInputGuard("refused");
        Assert.Contains(seen, s => s.Instrument == "bc.review.decisions" && s.Tag == "decision=Reject");
        Assert.Contains(seen, s => s.Instrument == "bc.guard.events" && s.Tag == "stage=input,outcome=refused");
    }
}
