using System.Text.RegularExpressions;
using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Tests;

[Collection(TraceSettings.Name)]
public sealed class UserErrorContractTests
{
    [Fact]
    public void Source_error_literals_are_client_dialogs_or_use_the_shared_notice()
    {
        DirectoryInfo? source = new DirectoryInfo(AppContext.BaseDirectory);
        while (source is not null && !Directory.Exists(Path.Combine(source.FullName, "dotnet", "src")))
            source = source.Parent;
        Assert.NotNull(source);
        var projects = Path.Combine(source.FullName, "dotnet", "src");
        var calls = new Regex("\\bMachoErrors\\.(?:ThrowUserError|UserErrorPayload|UserError)\\s*\\(\\s*\"(?<key>[A-Za-z0-9_]+)\"",
            RegexOptions.CultureInvariant);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var boundaries = new List<string>();
        var send = new Regex(@"\bResponseBuilder\s*\.\s*ErrorResponse\s*\(", RegexOptions.CultureInvariant);
        foreach (var path in SourceFiles(projects))
        {
            var code = File.ReadAllText(path);
            foreach (Match match in calls.Matches(code))
                keys.Add(match.Groups["key"].Value);
            if (send.IsMatch(code))
                boundaries.Add(Path.GetRelativePath(projects, path).Replace('\\', '/'));
        }
        Assert.True(keys.Count >= 300, "The scan should find literals across the service projects.");
        Assert.Equal("Eve.Services/PacketDispatcher.cs", Assert.Single(boundaries));

        foreach (var key in keys.Order(StringComparer.Ordinal))
        {
            var original = MachoErrors.UserError(key);
            var outgoing = MachoErrors.ForClient(original);
            if (MachoErrors.IsClientErrorKey(key))
                Assert.Same(original, outgoing);
            else
                AssertSmallNotice(outgoing.Payload);

            Assert.Equal(outgoing.UserErrorMessage,
                new MachoError(MachoErrorType.WrappedException, MachoErrors.UserErrorPayload(key)).UserErrorMessage);
        }
    }

    [Theory]
    [InlineData("AbyssalEntranceDeployment", "AbyssError")]
    [InlineData("AbyssalEntranceGateActivation", "AbyssError")]
    [InlineData("ActivateRandomJumpFilament", "RandomJumpError")]
    [InlineData("CallComponentFromClient", "RandomJumpError")]
    [InlineData("JoinPVPQueue", "PVPJumpError")]
    [InlineData("VoidSpacePlayerJump", "VoidSpaceJumpError")]
    [InlineData("ImportExportWithPlanet", "TaxChanged")]
    [InlineData("AddTarget", "DeniedShipChanged")]
    [InlineData("AddTarget", "TargetingAttemptCancelled")]
    [InlineData("AddTargetOBO", "DeniedShipChanged")]
    [InlineData("ActivateKillRight", "KillRightExpired")]
    [InlineData("BuyKillRight", "KillRightExpired")]
    public void Client_protocol_errors_pass_only_for_their_callers(string method, string key)
    {
        var original = MachoErrors.UserError(key, ("errors", new PyList([])));
        Assert.Same(original, MachoErrors.ForClient(original, method));
        AssertSmallNotice(MachoErrors.ForClient(original, "UnrelatedMethod").Payload);
    }

    [Theory]
    [InlineData("WarpScrambledByWarpDisruptionFieldGenerator")]
    [InlineData("SystemCheck_JumpFailed_StandingsTooLow")]
    [InlineData("SkillPrerequisitesForLaunching")]
    [InlineData("OnlineHasSkillPrerequisites")]
    [InlineData("CannotLoadNotEnoughCharges")]
    [InlineData("StructureReprocessingDenied")]
    [InlineData("CantEnterHighSec")]
    [InlineData("ShpScoopSecureCC")]
    public void Every_dialog_of_the_client_reaches_it(string key)
    {
        var original = MachoErrors.UserError(key);
        Assert.Same(original, MachoErrors.ForClient(original));
    }

    [Fact]
    public void A_client_dialog_keeps_its_arguments_and_drops_exception_diagnostics()
    {
        var original = MachoErrors.UserError("OnlyOneBoosterActive",
            ("typeName", new PyStr("Booster")), ("typeName2", new PyStr("Active booster")))
            with { Detail = new PyStr("diagnostic data") };

        var outgoing = MachoErrors.ForClient(original);

        Assert.Equal("OnlyOneBoosterActive", outgoing.UserErrorMessage);
        Assert.Same(original.Payload, outgoing.Payload);
        Assert.Null(outgoing.Detail);
    }

    [Fact]
    public void An_embedded_unknown_error_drops_the_original_key_and_arguments()
    {
        var payload = MachoErrors.UserErrorPayload("UNKNOWN_TEST_KEY",
            [new KeyValuePair<PyValue, PyValue>(new PyStr("detail"), new PyStr("internal detail"))]);

        AssertSmallNotice(payload);
    }

    internal static void AssertSmallNotice(PyValue payload)
    {
        var error = new MachoError(MachoErrorType.WrappedException, payload);
        Assert.Equal("CustomNotify", error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(payload).Header);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        var entry = Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries);
        Assert.Equal("notify", JsSemantics.StringValue(entry.Key));
        var localization = Assert.IsType<PyTuple>(entry.Value);
        Assert.Equal(102, Assert.IsType<PyInt>(localization.Items[0]).Value);
        Assert.Equal(259707, Assert.IsType<PyInt>(localization.Items[1]).Value);
    }

    private static IEnumerable<string> SourceFiles(string folder)
    {
        foreach (var path in Directory.EnumerateFiles(folder, "*.cs"))
            yield return path;
        foreach (var directory in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith('.') || name is "bin" or "obj")
                continue;
            foreach (var path in SourceFiles(directory))
                yield return path;
        }
    }
}
