using System.Text.Json;
using Eve.Host.Modding;
using Eve.Macho;
using Eve.Marshal;
using Eve.Modding;
using Eve.Services;

namespace Eve.Host.Tests;

public sealed class ModWindowTests
{
    internal sealed class Sink(bool rendererOnly = false) : IPacketSink
    {
        public string Event = "";
        public readonly TaskCompletionSource<string> Shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<PyValue> Args = [];

        public void Send(PyValue packet)
        {
            var state = ((PyTuple)((PyObject)packet).Args).Items;
            if (state[0] is not PyInt { Value: MachoMessage.Notification })
                return;
            var name = MachoAddress.Decode(state[2]).BroadcastId!;
            if (rendererOnly && name != "OnModWindow")
                return;
            Event = name;
            var body = (PyBuffer)((PyTuple)((PyTuple)state[4]).Items[0]).Items[1];
            var notification = (PyTuple)MarshalCodec.Decode(body.Value.ToArray());
            Args = ((PyTuple)((PyTuple)notification.Items[1]).Items[1]).Items;
            if (Event == "OnModWindow" && Payload.GetProperty("op").GetString() == "show")
                Shown.TrySetResult(Token);
        }

        public JsonElement Payload => JsonSerializer.Deserialize<JsonElement>(Assert.IsType<PyBytes>(Args[0]).Value.Span);
        public string Token => Payload.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Window_answers_belong_to_one_live_session_and_revision()
    {
        var sessions = new CharacterSessions();
        var windows = new ModWindows(sessions);
        var sink = new Sink();
        var session = new ClientSession(sink) { CharacterId = 42 };
        sessions.Enter(42, session);
        var player = new ModPlayer(42, session);
        windows.Enter(player);
        var ui = windows.For("example", new ModLog("example", _ => { }));
        List<ModWindowAnswer> answers = [];
        Task Submit(ModWindowAnswer a, CancellationToken _) { answers.Add(a); return Task.CompletedTask; }
        ModElement[] items = [
            new("count", ModElementKind.Number, "Count") { Min = 1, Max = 3, Value = "2" },
            new("pick", ModElementKind.List, "Select") { Options = ["<url=bad>one", "two"], Value = "1" },
            new("send", ModElementKind.Button, "Send"),
            new("group", ModElementKind.Row) { Enabled = false, Children = [new("bad", ModElementKind.Button)] }
        ];
        Assert.Throws<ArgumentException>(() => ui.Show(player, new("duplicate", "Test", [items[0], items[0]]), Submit));
        var deep = items[0];
        for (var i = 0; i < 6; i++)
            deep = new("row" + i, ModElementKind.Row) { Children = [deep] };
        Assert.Throws<ArgumentException>(() => ui.Show(player, new("deep", "Test", [deep]), Submit));
        var fields = new ModWindowDescription(new("fields", "Fields", [
            new("note", ModElementKind.TextInput) { MaxLength = 3 },
            new("check", ModElementKind.Checkbox),
            new("pick", ModElementKind.Choice) { Options = ["First"] }
        ]));
        Assert.Null(fields.ParseValues("""{"note":"long","check":"true","pick":"1"}"""));
        Assert.Null(fields.ParseValues("""{"note":"abc","check":"yes","pick":"1"}"""));
        Assert.Null(fields.ParseValues("""{"note":"abc","check":"true","pick":"2"}"""));
        Assert.NotNull(fields.ParseValues("""{"note":"abc","check":"true","pick":"1"}"""));
        session.Set("solarsystemid", new PyInt(1));
        Assert.True(ui.Show(player, new("news", "News", [new("notice", ModElementKind.Text, "<b>")]), Submit));
        Assert.Equal("OnIncomingTransmission", sink.Event);
        Assert.True(ui.Close(player, "news"));
        var form = new ModWindow("form", "Test", items);
        ValueTask<PyValue> Call(ClientSession who, string method, params PyValue[] args) =>
            windows.CallAsync(new ServiceCall { Session = who, Method = method, Args = args });
        await Call(session, "Ready", new PyInt(2));
        Assert.True(ui.Show(player, form, Submit));
        Assert.Equal("OnRemoteMessage", sink.Event);
        var info = Assert.IsType<PyWString>(Assert.IsType<PyDict>(sink.Args[1]).Entries.Single().Value).Value;
        Assert.DoesNotContain("<url", info);
        var code = info.Split("!modui ")[1].Split(' ')[0];
        await windows.ChatAsync(new(player, $"{code} 1 4"), default);
        await windows.ChatAsync(new(player, $"{code} 2 2"), default);
        await windows.ChatAsync(new(player, $"{code} 3"), default);
        Assert.Equal("2", Assert.Single(answers).Values["count"]);
        Assert.Equal("2", answers[0].Values["pick"]);
        Assert.True(ui.Close(player, "form"));
        await windows.ChatAsync(new(player, $"{code} 3"), default);
        await Call(session, "Ready", new PyInt(1));
        Assert.True(ui.Show(player, form, Submit));
        Assert.Equal("OnModWindow", sink.Event);
        var first = sink.Token;
        items[0] = items[0] with { Max = 99 };
        const string valid = "{\"count\":\"3\",\"pick\":\"1\"}";
        ValueTask<PyValue> Answer(ClientSession who, string token, string id = "send", string values = valid) =>
            Call(who, "Answer", new PyStr(token), new PyStr(id), new PyStr(values));
        await Answer(new ClientSession { CharacterId = 42 }, first);
        await Answer(session, first, "bad");
        await Answer(session, first, "unknown");
        foreach (var invalid in new[] { "{}", "null", "{", "{\"count\":\"4\",\"pick\":\"1\"}", "{\"count\":\"2\",\"pick\":\"3\"}",
            "{\"count\":\"1\",\"count\":\"2\",\"pick\":\"1\"}", "{\"count\":\"1\",\"pick\":\"1\",\"extra\":\"\"}" })
            await Answer(session, first, values: invalid);
        Assert.Single(answers);
        Assert.True(ui.Update(player, "form", new("send", ModElementKind.Button, "Save")));
        var second = sink.Token;
        Assert.NotEqual(first, second);
        await Answer(session, first);
        Assert.Single(answers);
        await Call(session, "Answer", new PyWString(second), new PyBytes("send"u8.ToArray()), new PyBytes(System.Text.Encoding.ASCII.GetBytes(valid)));
        Assert.Equal(2, answers.Count);
        Assert.Same(session, answers[1].Player.Session);
        Assert.Equal(("form", "send"), (answers[1].WindowId, answers[1].ElementId));
        session.CharacterId = 43;
        await Answer(session, second);
        windows.Leave(session);
        session.CharacterId = 42;
        var next = new ClientSession(sink) { CharacterId = 42 };
        sessions.Enter(42, next);
        windows.Enter(new(42, next));
        await Answer(next, second);
        await Answer(session, second);
        Assert.False(ui.Show(player, form, Submit));
        await Call(next, "Ready", new PyInt(1));
        Assert.True(ui.Show(new(42, next), form, Submit));
        await Call(next, "Failed", new PyStr(sink.Token));
        Assert.Equal("OnRemoteMessage", sink.Event);
        await Call(next, "Ready", new PyInt(1));
        Assert.True(ui.Show(new(42, next), form, Submit));
        var dismissed = sink.Token;
        await Call(next, "Closed", new PyStr(dismissed));
        await Answer(next, dismissed);
        Assert.False(ui.Close(new(42, next), form.Id));
        Assert.True(ui.Show(new(42, next), form, Submit));
        var last = sink.Token;
        windows.Stop();
        await Answer(next, last);
        Assert.False(ui.Show(new(42, next), form, Submit));
        Assert.Equal(2, answers.Count);
    }
}
