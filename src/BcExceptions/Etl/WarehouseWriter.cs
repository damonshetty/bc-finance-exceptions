using System.Globalization;
using BcExceptions.Domain;
using Microsoft.Data.Sqlite;

namespace BcExceptions.Etl;

/// <summary>Persists the silver and gold layers into warehouse.db so they can be opened in any SQLite browser during a demo.</summary>
public static class WarehouseWriter
{
    public static void Write(string path, SilverData silver, IReadOnlyList<FinanceException> exceptions)
    {
        if (File.Exists(path)) File.Delete(path);
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        Table(c, "silver_purchase_orders", silver.PurchaseOrders);
        Table(c, "silver_goods_receipts", silver.GoodsReceipts);
        Table(c, "silver_vendor_invoices", silver.Invoices);
        Table(c, "silver_gl_entries", silver.GlEntries);
        Table(c, "silver_bank_lines", silver.BankLines);
        Table(c, "silver_rejected_rows", silver.Rejected);
        Table(c, "gold_exceptions", exceptions.Select(e => new { e.Id, e.Type, e.Severity, Entities = string.Join(",", e.Entities), e.AmountAtRisk, e.Title }));
        Table(c, "gold_exception_evidence", exceptions.SelectMany(e => e.Evidence.Select(v => new { ExceptionId = e.Id, v.Key, v.RecordId, v.Field, v.Value, v.IsFreeText })));
    }

    static string Snake(string n) => string.Concat(n.Select((ch, i) => i > 0 && char.IsUpper(ch) ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));

    static void Table<T>(SqliteConnection c, string name, IEnumerable<T> rows)
    {
        var props = typeof(T).GetProperties();
        static bool Num(Type t) => (Nullable.GetUnderlyingType(t) ?? t) == typeof(decimal);
        using (var create = c.CreateCommand())
        {
            create.CommandText = $"CREATE TABLE {name}({string.Join(",", props.Select(p => $"{Snake(p.Name)} {(Num(p.PropertyType) ? "REAL" : "TEXT")}"))})";
            create.ExecuteNonQuery();
        }
        using var tx = c.BeginTransaction();
        foreach (var row in rows)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO {name} VALUES({string.Join(",", props.Select((_, i) => "@p" + i))})";
            for (int i = 0; i < props.Length; i++)
            {
                var v = props[i].GetValue(row);
                cmd.Parameters.AddWithValue("@p" + i, v switch
                {
                    null => DBNull.Value,
                    decimal d => (double)d,
                    DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    bool b => b ? "1" : "0",
                    _ => v.ToString() ?? "",
                });
            }
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
