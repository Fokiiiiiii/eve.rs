using System.Globalization;
using Eve.Data;
using Eve.Marshal;
using Eve.Services;
using Npgsql;
using NpgsqlTypes;

namespace Eve.Host.Persistence;

internal sealed class StaffAuditStore(NpgsqlDataSource source, string schema)
{
    private readonly string _table = $"{Sql.QuoteSchema(schema)}.staff_action_audit";

    internal async ValueTask<PyValue> RunAsync(ServiceCall call, string command, string target, Func<ValueTask<PyValue>> action)
    {
        var account = call.Session.UserId ?? throw new InvalidOperationException("Staff audit requires an authenticated account.");
        var character = call.Session.CharacterId;
        await using var begin = source.CreateCommand(
            $"INSERT INTO {_table} (account_id, character_id, command, target, result) VALUES ($1, $2, $3, $4, 'started') RETURNING id");
        begin.Parameters.Add(new NpgsqlParameter { Value = account });
        begin.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)character ?? DBNull.Value });
        begin.Parameters.Add(new NpgsqlParameter { Value = command });
        begin.Parameters.Add(new NpgsqlParameter { Value = target });
        var id = (long)(await begin.ExecuteScalarAsync(call.Cancellation))!;

        PyValue answer;
        try
        {
            answer = await action();
        }
        catch (Exception error)
        {
            await FinishAsync(id, $"threw: {error.GetType().Name}");
            throw;
        }

        await FinishAsync(id, $"returned: {Describe(answer)}");
        return answer;
    }

    private async Task FinishAsync(long id, string result)
    {
        await using var update = source.CreateCommand($"UPDATE {_table} SET result = $2 WHERE id = $1");
        update.Parameters.Add(new NpgsqlParameter { Value = id });
        update.Parameters.Add(new NpgsqlParameter { Value = result });
        await update.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static string Describe(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyInt number => number.Value.ToString(CultureInfo.InvariantCulture),
        PyLong number => number.Value.ToString(CultureInfo.InvariantCulture),
        PyList list => $"[{string.Join(", ", list.Items.Select(Describe))}]",
        PyBool boolean => boolean.Value ? "true" : "false",
        PyNone => "None",
        _ => value.GetType().Name,
    };
}
