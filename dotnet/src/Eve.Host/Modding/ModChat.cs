using Eve.Host.Xmpp;
using Eve.Modding;

namespace Eve.Host.Modding;

internal sealed partial class ModContext
{
    void IModChat.OnLine(Func<ModChatLine, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Registrations.Add(() => _host.Chat.Observe(Log, handler));
    }

    void IModChat.Filter(Func<ModChatLine, CancellationToken, Task<string?>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Registrations.Add(() => _host.Chat.Add(Log, handler));
    }

    int IModChat.Send(string channel, string speaker, string text) => _host.Chat.Hub?.SendSystem(channel, null, speaker, text) ?? 0;

    bool IModChat.Tell(string channel, long characterId, string speaker, string text) =>
        _host.Chat.Hub?.SendSystem(channel, characterId, speaker, text) == 1;
}

internal sealed class ModChat
{
    private static readonly TimeSpan HandlerLimit = TimeSpan.FromMilliseconds(200);
    private readonly List<(IModLog Log, Func<ModChatLine, CancellationToken, Task<string?>> Run)> _filters = [];
    private readonly List<(IModLog Log, Func<ModChatLine, CancellationToken, Task> Run)> _observers = [];
    internal XmppChatHub? Hub { get; set; }

    internal void Add(IModLog log, Func<ModChatLine, CancellationToken, Task<string?>> run) => _filters.Add((log, run));
    internal void Observe(IModLog log, Func<ModChatLine, CancellationToken, Task> run) => _observers.Add((log, run));

    internal async Task<string?> ProcessAsync(ModChatLine line, CancellationToken token)
    {
        if (_filters.Count == 0 && _observers.Count == 0)
            return line.Text;
        var original = line;
        foreach (var observer in _observers)
            _ = RunAsync(observer.Log, async ct => { await observer.Run(original, ct); return original.Text; }, original.Text, token);

        // One deadline for the entire chain, including synchronous work before a handler's first await.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandlerLimit);
        foreach (var filter in _filters)
        {
            if (deadline.IsCancellationRequested)
                break;
            var current = line;
            var result = await RunAsync(filter.Log, ct => filter.Run(current, ct), current.Text, deadline.Token);
            if (result is null)
                return null;
            line = line with { Text = result };
        }
        return line.Text;
    }

    private static async Task<string?> RunAsync(IModLog log, Func<CancellationToken, Task<string?>> run, string fallback, CancellationToken token)
    {
        using var limit = new CancellationTokenSource();
        var ct = limit.Token;
        var task = Task.Run(() => run(ct), ct);
        try
        {
            var result = await task.WaitAsync(HandlerLimit, token);
            if (result is null || XmppChatHub.BodyError(System.Xml.XmlConvert.VerifyXmlChars(result)) is null)
                return result;
            log.Warning("chat handler returned invalid text");
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            // A callback registered on the mod's token must not delay delivery either.
            _ = limit.CancelAsync().ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            log.Warning("chat handler timed out or was cancelled");
            _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception) { log.Warning("chat handler failed"); }
        return fallback;
    }
}
