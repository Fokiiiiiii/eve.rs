using Eve.Modding;

namespace Eve.Host.Modding;

/// <summary>What a mod registers while it is initialized: kept until all of it went well, then applied at once.</summary>
internal sealed class ModRegistrations
{
    private readonly List<Func<CancellationToken, Task>> _pending = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private bool _closed;

    public void Add(Action apply) => Add(_ => { apply(); return Task.CompletedTask; });

    public void Add(Func<CancellationToken, Task> apply)
    {
        if (_closed)
            throw new InvalidOperationException($"a mod registers what it does in {nameof(IMod.InitializeAsync)}, not later");
        _pending.Add(apply);
    }

    /// <summary>Refuses a second registration of the same thing at the line that makes it.</summary>
    public void Claim(string what, string name)
    {
        if (!_names.Add($"{what} {name}"))
            throw new InvalidOperationException($"the {what} '{name}' is registered twice");
    }

    public void Close() => _closed = true;

    public async Task ApplyAsync(CancellationToken cancellationToken)
    {
        foreach (var apply in _pending)
            await apply(cancellationToken);
    }
}

internal sealed class ModLog(string id, Action<string> write) : IModLog
{
    public void Info(string message) => write($"mod {id}: {message}");
    public void Warning(string message) => write($"mod {id}: warning: {message}");
    public void Error(string message, Exception? error) => write($"mod {id}: error: {message}{(error is null ? "" : $": {error}")}");
}
