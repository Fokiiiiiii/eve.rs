using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eve.Marshal;
using Eve.Modding;
using Eve.Services;

namespace Eve.Host.Modding;

internal sealed class ModWindows(CharacterSessions sessions) : IService
{
    private sealed class View(ModPlayer player)
    {
        public ModPlayer Player { get; } = player;
        public bool Ready;
        public readonly CancellationTokenSource Left = new();
        public readonly Dictionary<(string Mod, string Id), OpenWindow> Open = [];
    }

    private sealed record OpenWindow(ModWindowDescription Description, ModWindowHandler Handler, IModLog Log, bool Rendered)
    {
        public string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
    }

    private readonly object _gate = new();
    private readonly Dictionary<ClientSession, View> _views = [];
    private bool _stopped;

    internal IModWindows For(string mod, IModLog log) => new Facet(this, mod, log);

    internal void Enter(ModPlayer player)
    {
        lock (_gate)
        {
            if (_stopped || !player.IsOnline)
                return;
            _views.Add(player.Session, new View(player));
            Send(player.Session, new { op = "hello" });
        }
    }

    internal void Leave(ClientSession session)
    {
        lock (_gate)
        {
            if (!_views.Remove(session, out var view))
                return;
            foreach (var window in view.Open.Values)
                Dismiss(session, window);
            _ = view.Left.CancelAsync();
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            foreach (var session in _views.Keys.ToArray())
                Leave(session);
        }
    }

    private View? Current(ClientSession session) =>
        _views.TryGetValue(session, out var view) && ReferenceEquals(sessions.Of(view.Player.CharacterId), session) ? view : null;

    private static void Send(ClientSession session, object message) =>
        session.SendNotification("OnModWindow", "clientID", new PyStr(JsonSerializer.Serialize(message, ModWindowDescription.Json)));

    private static void Dismiss(ClientSession session, OpenWindow window)
    {
        if (window.Rendered && !session.IsClosed)
            Send(session, new { op = "close", window.Token });
    }

    private static void Display(View view, OpenWindow window, OpenWindow? previous = null, string? changed = null, bool dialog = false)
    {
        var session = view.Player.Session;
        var form = window.Description.Window;
        if (window.Rendered)
        {
            Send(session, new { op = "show", window.Token, previous = previous?.Token, changed, window = form });
            return;
        }

        var title = WebUtility.HtmlEncode(form.Title);
        var body = window.Description.Plain(window.Token);
        if (!dialog && window.Description.Controls.Count == 0 && view.Player.SolarSystemId is not null && !view.Player.IsDocked)
        {
            session.SendNotification("OnIncomingTransmission", "shipid", Py.KeyVal(
                ("caption", new PyWString("Server mods")), ("header", new PyWString(" " + title)),
                ("text", new PyWString(body)), ("icon", PyNone.Instance), ("hasDungeonWarp", PyBool.False)), PyBool.False);
            return;
        }
        session.SendNotification("OnRemoteMessage", "clientID", new PyStr("CustomInfo"),
            Py.Dict(("info", new PyWString($"<b>{title}</b><br>{body}"))));
    }

    private sealed class Facet(ModWindows owner, string mod, IModLog log) : IModWindows
    {
        public bool Show(ModPlayer player, ModWindow window, ModWindowHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var description = new ModWindowDescription(window);
            lock (owner._gate)
            {
                if (!player.IsOnline || owner.Current(player.Session) is not { } view)
                    return false;
                if (view.Open.Remove((mod, window.Id), out var previous))
                    Dismiss(player.Session, previous);
                var open = new OpenWindow(description, handler, log, view.Ready);
                view.Open.Add((mod, window.Id), open);
                Display(view, open);
                return true;
            }
        }

        public bool Update(ModPlayer player, string windowId, ModElement replacement)
        {
            ArgumentNullException.ThrowIfNull(replacement);
            lock (owner._gate)
            {
                if (!player.IsOnline || owner.Current(player.Session) is not { } view || !view.Open.TryGetValue((mod, windowId), out var old))
                    return false;
                var description = new ModWindowDescription(old.Description.Window, replacement, old.Description.Values);
                var next = new OpenWindow(description, old.Handler, log, old.Rendered);
                view.Open[(mod, windowId)] = next;
                Display(view, next, old.Rendered ? old : null, replacement.Id);
                return true;
            }
        }

        public bool Close(ModPlayer player, string windowId)
        {
            lock (owner._gate)
            {
                if (!player.IsOnline || owner.Current(player.Session) is not { } view || !view.Open.Remove((mod, windowId), out var open))
                    return false;
                Dismiss(player.Session, open);
                return true;
            }
        }
    }

    public string Name => "modWindows";
    public bool HasMethod(string method) => method is "Ready" or "Answer" or "Closed" or "Failed";

    private static string? Text(PyValue value) => value switch
    {
        PyStr s => s.Value,
        PyWString s => s.Value,
        PyBytes s when s.Value.Length <= ModWindowDescription.MaxAnswerBytes && s.Value.Span.IndexOfAnyInRange((byte)128, byte.MaxValue) < 0 => Encoding.ASCII.GetString(s.Value.Span),
        _ => null
    };

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        View view;
        OpenWindow window;
        ModWindowAnswer answer;
        lock (_gate)
        {
            if (Current(call.Session) is not { } current)
                return PyNone.Instance;
            view = current;
            if (call.Method == "Ready")
            {
                if (call.Args is [PyInt { Value: 1 }])
                    view.Ready = true;
                return PyNone.Instance;
            }
            if (Text(call.Arg(0)) is not { Length: 12 } token)
                return PyNone.Instance;
            var entry = view.Open.FirstOrDefault(x => x.Value.Rendered && x.Value.Token == token);
            if (entry.Value is not { } open)
                return PyNone.Instance;
            window = open;
            if (call.Method == "Failed" && call.Args.Count == 1)
            {
                view.Ready = false;
                var fallback = new OpenWindow(open.Description, open.Handler, open.Log, false);
                view.Open[entry.Key] = fallback;
                Display(view, fallback, dialog: true);
                return PyNone.Instance;
            }
            if (call.Method == "Closed" && call.Args.Count == 1)
            {
                view.Open.Remove(entry.Key);
                return PyNone.Instance;
            }
            if (call.Method != "Answer" || call.Args.Count != 3 || Text(call.Arg(1)) is not { } id || !open.Description.CanSubmit(id)
                || Text(call.Arg(2)) is not { } json || open.Description.ParseValues(json) is not { } values)
                return PyNone.Instance;
            answer = new(view.Player, entry.Key.Id, id, values);
        }
        await DispatchAsync(view, window, answer);
        return PyNone.Instance;
    }

    internal async Task<string?> ChatAsync(ModCommandCall call, CancellationToken cancellationToken)
    {
        var parts = call.Argument.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        View view;
        OpenWindow window;
        ModWindowAnswer answer;
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested || !call.Player.IsOnline || Current(call.Player.Session) is not { } current)
                return null;
            view = current;
            if (parts.Length == 0)
                return string.Join('\n', view.Open.Values.Where(w => !w.Rendered).Select(w => $"!modui {w.Token} {WebUtility.HtmlEncode(w.Description.Window.Title)}"));
            var entry = view.Open.FirstOrDefault(x => !x.Value.Rendered && x.Value.Token == parts[0]);
            if (entry.Value is not { } open)
                return null;
            window = open;
            if (parts.Length == 1)
            {
                Display(view, window, dialog: true);
                return null;
            }
            var description = window.Description;
            if (!int.TryParse(parts[1], out var n) || n < 0 || n > description.Controls.Count)
                return null;
            if (n == 0 && parts.Length == 2)
            {
                view.Open.Remove(entry.Key);
                return "Window closed.";
            }
            if (n == 0)
                return null;
            var control = description.Controls[n - 1];
            if (control.Kind != ModElementKind.Button)
            {
                var value = parts.Length == 3 ? parts[2] : "";
                if (!ModWindowDescription.Valid(control, value))
                    return "Invalid value.";
                description.Values[control.Id] = value;
                if (!description.CanSubmit(control.Id))
                    return "Value set.";
            }
            else if (parts.Length != 2)
                return null;
            answer = new(view.Player, entry.Key.Id, control.Id, new Dictionary<string, string>(description.Values));
        }
        await DispatchAsync(view, window, answer);
        return null;
    }

    private async Task DispatchAsync(View view, OpenWindow window, ModWindowAnswer answer)
    {
        var token = view.Left.Token;
        lock (_gate)
        {
            if (Current(answer.Player.Session) != view || !view.Open.ContainsValue(window))
                return;
        }
        try { await window.Handler(answer, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { window.Log.Error($"the handler of window '{answer.WindowId}' failed", error); }
    }
}
