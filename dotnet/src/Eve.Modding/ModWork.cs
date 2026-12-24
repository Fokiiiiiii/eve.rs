using Eve.Events;
using Eve.Scheduler;
using Npgsql;

namespace Eve.Modding;

/// <summary>
/// One database transaction. Everything written with the same work happens together or not at all. The context of an event and that of a job can be given wherever a work is wanted, so a
/// reward and "this event is handled" are one step; <see cref="IModContext.InTransactionAsync{T}"/> makes one for anything else.
/// </summary>
public sealed class ModWork(NpgsqlConnection connection, NpgsqlTransaction transaction, Action<Func<CancellationToken, Task>> afterCommit)
{
    public NpgsqlConnection Connection { get; } = connection;
    public NpgsqlTransaction Transaction { get; } = transaction;

    /// <summary>Runs the callback once the transaction is committed: the place to tell a player. It is not repeated when it fails or the server stops.</summary>
    public void AfterCommit(Func<CancellationToken, Task> callback) => afterCommit(callback);

    /// <summary>The same for a callback that does not wait for anything.</summary>
    public void AfterCommit(Action callback) => afterCommit(_ => { callback(); return Task.CompletedTask; });

    public static implicit operator ModWork(EventContext context) => new(context.Connection, context.Transaction, context.AfterCommit);
    public static implicit operator ModWork(JobContext context) => new(context.Connection, context.Transaction, context.AfterCommit);
}
