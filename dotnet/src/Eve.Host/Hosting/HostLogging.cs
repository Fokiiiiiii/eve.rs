using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

/// <summary>Sentry startup for the host (the operator log lines are written where they are produced, with the "eve-host: " prefix).</summary>
internal static class HostLogging
{
    internal static IDisposable? StartSentry()
    {
        var sentryDsn = Env("SENTRY_DSN", "");
        if (string.IsNullOrWhiteSpace(sentryDsn))
            return null;
        var sentry = SentrySdk.Init(options =>
        {
            options.Dsn = sentryDsn;
            options.Environment = Env("SENTRY_ENVIRONMENT", "development");
            options.Release = $"eve-rs@{typeof(HostLogging).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";
            options.SendDefaultPii = false;
        });
        _plain = Console.Error;
        Console.SetError(new ReportingErrorWriter(_plain, static (line, group) => SentrySdk.CaptureMessage(line, scope =>
        {
            scope.SetFingerprint(group);
            scope.SetTag("source", "log");
        })));
        return sentry;
    }

    private static TextWriter? _plain;

    /// <summary>The error log without the reporting, for a line whose problem is captured with more detail where it is written.</summary>
    internal static TextWriter Plain => _plain ?? Console.Error;
}

/// <summary>Passes the error log on, and reports each line that tells of a failure: at most once a minute for lines that differ in numbers only.</summary>
internal sealed partial class ReportingErrorWriter(TextWriter inner, Action<string, string> report, TimeProvider? clock = null) : TextWriter
{
    private static readonly string[] Expected = ["[rpc-trace]", "[login-trace]", "[eventLog]", "[ClientStatLogger]", "audit "];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, long> _reported = [];

    [GeneratedRegex(@"\b(failed|failure|could not|cannot|did not|was not|were not|remains pending|retry|tried again|\w*exception|error|unhandled|unregistered|undecodable|refused|missing|listener stopped)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex Failure();

    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f-]{27}|\d+", RegexOptions.IgnoreCase)]
    private static partial Regex Varying();

    public override Encoding Encoding => inner.Encoding;
    public override void Write(char value) => inner.Write(value);
    public override void Write(string? value) => inner.Write(value);
    public override void Flush() => inner.Flush();

    public override void WriteLine(string? value)
    {
        inner.WriteLine(value);
        if (value is null || Expected.Any(prefix => value.StartsWith(prefix, StringComparison.Ordinal)) || !Failure().IsMatch(value))
            return;
        var group = Varying().Replace(value, "N");
        var now = _clock.GetTimestamp();
        lock (_reported)
        {
            if (_reported.TryGetValue(group, out var last) && _clock.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1))
                return;
            if (_reported.Count >= 1000)
                _reported.Clear();
            _reported[group] = now;
        }
        report(value, group);
    }
}
