using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SnowmeetApi.Services.Fnb.Kds;

public interface IKdsStateStore
{
    T Update<T>(Func<KdsProgressState, T> apply);
}

public sealed class KdsStateStore : IKdsStateStore
{
    readonly string _connectionString;

    public KdsStateStore(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
    }

    public T Update<T>(Func<KdsProgressState, T> apply)
    {
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "CREATE TABLE IF NOT EXISTS kds_state (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT payload FROM kds_state WHERE id = 1";
        var original = command.ExecuteScalar() as string;
        var state = original == null ? new KdsProgressState() : JsonSerializer.Deserialize<KdsProgressState>(original)!;
        var result = apply(state);
        var updated = JsonSerializer.Serialize(state);
        if (updated != original)
        {
            command.CommandText = """
                INSERT INTO kds_state (id, payload) VALUES (1, $payload)
                ON CONFLICT(id) DO UPDATE SET payload = excluded.payload
                """;
            command.Parameters.AddWithValue("$payload", updated);
            command.ExecuteNonQuery();
        }

        tx.Commit();
        return result;
    }
}

public sealed class KdsProgressState
{
    public DateTimeOffset? LastSnapshotAt { get; set; }
    public Dictionary<string, KdsDishProgress> Dishes { get; set; } = new();
    public Dictionary<Guid, KdsReceipt> Receipts { get; set; } = new();
}

public sealed record KdsReceipt(string Payload, DateTimeOffset At);

public sealed record KdsCompletion(string Status, decimal Quantity, DateTimeOffset ExpiresAt);
public sealed record KdsLineInfo(string OrderKey, string TableNo, DateTimeOffset? OpenedAt, KdsDish Dish);

public sealed class KdsDishProgress
{
    public decimal Pending { get; set; }
    public decimal Prepared { get; set; }
    public Dictionary<Guid, decimal> Cooking { get; set; } = new();
    public decimal Ready { get; set; }
    public decimal Served { get; set; }
    public int Version { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public KdsLineInfo? LineInfo { get; set; }
    public List<KdsCompletion> Completions { get; set; } = new();

    public void Reconcile(decimal total)
    {
        // Keep the most advanced portions when a table cancels part of a dish.
        decimal remaining = total;
        Served = Take(Served);
        Ready = Take(Ready);
        foreach (var batch in new List<Guid>(Cooking.Keys))
        {
            var keep = Take(Cooking[batch]);
            if (keep > 0) Cooking[batch] = keep;
            else Cooking.Remove(batch);
        }
        Prepared = Take(Prepared);
        Pending = remaining;

        decimal Take(decimal value)
        {
            var keep = Math.Min(remaining, value);
            remaining -= keep;
            return keep;
        }
    }

    public decimal Total => Pending + Prepared + Ready + Served + System.Linq.Enumerable.Sum(Cooking.Values);
}
