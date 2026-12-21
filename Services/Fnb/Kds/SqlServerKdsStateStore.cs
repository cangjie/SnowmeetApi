using System;
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace SnowmeetApi.Services.Fnb.Kds;

public sealed class SqlServerKdsStateStore(string connectionString) : IKdsStateStore
{
    public T Update<T>(Func<KdsProgressState, T> apply)
    {
        using var db = new SqlConnection(connectionString);
        db.Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandTimeout = 5;
        command.CommandText = """
            SELECT payload
            FROM dbo.kds_state WITH (UPDLOCK, HOLDLOCK)
            WHERE id = 1
            """;
        var original = command.ExecuteScalar() as string
            ?? throw new InvalidOperationException("KDS 状态尚未初始化，请先执行 KDS 建表脚本。");
        var state = JsonSerializer.Deserialize<KdsProgressState>(original)
            ?? throw new InvalidOperationException("KDS 状态内容无效。");
        var result = apply(state);
        var updated = JsonSerializer.Serialize(state);
        if (updated != original)
        {
            command.CommandText = """
                UPDATE dbo.kds_state
                SET payload = @payload, updated_at_utc = SYSUTCDATETIME()
                WHERE id = 1
                """;
            command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = updated;
            command.ExecuteNonQuery();
        }

        tx.Commit();
        return result;
    }
}
