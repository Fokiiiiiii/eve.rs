using System.Reflection;
using Eve.Marshal;
using Eve.Services;
using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class SessionRestoreLockTests
{
    [Fact]
    public void Restoring_attributes_notifies_observers_after_releasing_the_session_lock()
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(7));
        var previous = session.SnapshotAttributes();
        session.Set("charid", new PyInt(8));
        session.Set("temporary", new PyInt(1));
        var gate = typeof(ClientSession).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var called = false;
        session.AttributesChanged += (current, names) =>
        {
            called = true;
            Assert.False(Monitor.IsEntered(gate));
            Assert.Equal(7, current.GetInt("charid"));
            Assert.Null(current.Get("temporary"));
            Assert.Contains("charid", names);
        };
        session.RestoreAttributes(previous);
        Assert.True(called);
    }
}
