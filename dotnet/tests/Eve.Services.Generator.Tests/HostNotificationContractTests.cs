using Microsoft.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Eve.Services.Generator.Tests;

public sealed class HostNotificationContractTests
{
    private sealed record Send(string Name, int? ArgumentCount, string File, int Line);
    private sealed record Contract(string Counts, string Handler);

    [Fact]
    public void Host_and_simulation_notifications_are_documented_and_use_known_argument_counts()
    {
        var dotnet = FindSourceRoot();
        var manifest = Path.Combine(dotnet, "tests", "Eve.Services.Generator.Tests", "ClientNotificationHandlers.tsv");
        var contracts = File.ReadLines(manifest)
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('\t'))
            .ToDictionary(parts => parts[0], parts => new Contract(parts[1], parts[2]), StringComparer.Ordinal);
        Assert.All(contracts.Values, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Handler)));

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var sends = new List<Send>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dotnet, "src"), "*.cs", options))
        {
            var relative = Path.GetRelativePath(dotnet, file).Replace('\\', '/');
            var segments = relative.Split('/');
            // Build outputs and the protocol's interned string table are not event producers.
            if (segments.Any(segment => segment is "bin" or "obj" or "StringTable.g.cs"))
                continue;

            sends.AddRange(FindSends(File.ReadAllText(file), relative));
        }

        var repo = Path.GetDirectoryName(dotnet)!;
        var sim = Path.Combine(repo, "crates", "eve-space", "src");
        foreach (var file in Directory.EnumerateFiles(sim, "*.rs", options))
        {
            var relative = Path.GetRelativePath(repo, file).Replace('\\', '/');
            if (relative.Split('/').Contains("tests") || Path.GetFileName(file).EndsWith("_tests.rs", StringComparison.Ordinal)
                || Path.GetFileName(file) == "tests.rs")
                continue;

            sends.AddRange(FindRustSends(File.ReadAllText(file), relative));
        }

        Assert.NotEmpty(sends);
        Assert.Contains(sends, send => send.Name == "OnMailSent");
        var errors = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var send in sends)
        {
            var location = $"{send.File}:{send.Line}";
            if (!contracts.TryGetValue(send.Name, out var contract))
                errors.Add($"{location}: {send.Name} has no documented client handler.");
            else if (send.ArgumentCount is { } count && !Accepts(contract.Counts, count))
                errors.Add($"{location}: {send.Name} sends {count} arguments, client expects {contract.Counts} ({contract.Handler}).");
        }

        Assert.True(errors.Count == 0, string.Join('\n', errors));
    }

    [Fact]
    public void Scanner_reads_events_in_wrappers_and_counts_literal_arguments()
    {
        const string code = """
            session.SendNotification("NewWireEvent", "clientID", [one, two]);
            session.SendNotificationIfCorporation(owner, "OnCorporateUpdate", "clientID", new PyInt(1));
            session.SendServiceNotification("achievementTrackerMgr", "Reset", []);
            session.SendNotification("OnSwitch", "clientID", [one, .. other]);
            NotifyFleetMembers(roster, session, "OnFleetTest", new PyLong(id));
            sendNotification(characterId, "OnPilotTest", "charid", []);
            sendNotification("DirectDelegate", "clientID", new PyInt(1));
            _space.Tell(characterId, "OnRoomTest", "shipid", one, two);
            ClientNotification.Prepared implicitNotice = new("OnImplicit", "clientID", one, two);
            var notice = new ClientNotification.Prepared("OnPrepared", "clientID", 1, 2, 3);
            var name = accepted ? "OnAccepted" : "OnRejected";
            // session.SendNotification("OnComment", "clientID");
            """;

        var sends = FindSends(code, "source.cs").ToArray();
        Assert.Contains(sends, send => send.Name == "NewWireEvent" && send.ArgumentCount == 2);
        Assert.Contains(sends, send => send.Name == "OnCorporateUpdate" && send.ArgumentCount == 1);
        Assert.Contains(sends, send => send.Name == "Reset" && send.ArgumentCount == 0);
        Assert.Contains(sends, send => send.Name == "OnSwitch" && send.ArgumentCount is null);
        Assert.Contains(sends, send => send.Name == "OnFleetTest" && send.ArgumentCount == 1);
        Assert.Contains(sends, send => send.Name == "DirectDelegate" && send.ArgumentCount == 1);
        Assert.Contains(sends, send => send.Name == "OnPilotTest" && send.ArgumentCount == 0);
        Assert.Contains(sends, send => send.Name == "OnRoomTest" && send.ArgumentCount == 2);
        Assert.Contains(sends, send => send.Name == "OnImplicit" && send.ArgumentCount == 2);
        Assert.Contains(sends, send => send.Name == "OnPrepared" && send.ArgumentCount == 3);
        Assert.Contains(sends, send => send.Name == "OnAccepted");
        Assert.Contains(sends, send => send.Name == "OnRejected");
        Assert.DoesNotContain(sends, send => send.Name == "OnComment");

        const string rust = """
            Self::notify_charid(session, "NewSimEvent", vec![id(station), word("docked")]);
            Self::dogma_notify(recipient, "ClearThing", Vec::new());
            action(stamp, "OnLocal", [id(target), state]);
            payload::action(stamp, "OnNested", [id(target), state]);
            Out::ServiceNotify { session, service: "target", method: "FailLockTarget", args: vec![id(target)] }
            Out::ServiceNotify { session, service: "homefront", method: "TrafficCharge", args: payload }
            """;
        var rustSends = FindRustSends(rust, "source.rs").ToArray();
        Assert.Contains(rustSends, send => send.Name == "NewSimEvent" && send.ArgumentCount == 2);
        Assert.Contains(rustSends, send => send.Name == "ClearThing" && send.ArgumentCount == 0);
        Assert.Contains(rustSends, send => send.Name == "OnLocal" && send.ArgumentCount == 2);
        Assert.Contains(rustSends, send => send.Name == "OnNested" && send.ArgumentCount == 2);
        Assert.Contains(rustSends, send => send.Name == "FailLockTarget" && send.ArgumentCount == 1);
        Assert.DoesNotContain(rustSends, send => send.Name == "TrafficCharge");
    }

    private static readonly Regex RustSend = new(
        """\b(?:(?:Self|Scene)::(?:notify(?:_charid)?|dogma_notify|broadcast_notification)\(\s*[^,\r\n]+,\s*"(?<name>[A-Za-z_]\w*)"|Out::Notify\s*\{\s*[^,\r\n]+,\s*name:\s*"(?<name>[A-Za-z_]\w*)"|Out::ServiceNotify\s*\{\s*[^,\r\n]+,\s*service:\s*"(?<service>[A-Za-z_]\w*)",\s*method:\s*"(?<name>[A-Za-z_]\w*)"|(?:payload::)?action\(\s*[^,\r\n]+,\s*"(?<name>On[A-Z]\w*)")""",
        RegexOptions.CultureInvariant);
    private static readonly Regex RustLiteralArguments = new(
        """\G\s*,\s*(?:id_type:\s*"\w+",\s*)?(?:args:\s*)?(?:Vec::new\(\)|(?:vec!\s*)?(?<vector>\[))""",
        RegexOptions.CultureInvariant);

    private static IEnumerable<Send> FindRustSends(string source, string path)
    {
        foreach (Match match in RustSend.Matches(source))
        {
            var name = match.Groups["name"].Value;
            var service = match.Groups["service"].Value;
            // These IPC messages are consumed by SpaceSessions before client-service forwarding.
            if ((service, name) is ("homefront", "ObjectiveChanged" or "TrafficCharge")
                or ("npc", "BeltOccupied") or ("crimewatch", "NpcCombatActive" or "NpcCombatEnded"))
                continue;

            var args = RustLiteralArguments.Match(source, match.Index + match.Length);
            int? count = null;
            if (args.Success)
            {
                var vector = args.Groups["vector"];
                if (!vector.Success)
                    count = 0;
                else if (SyntaxFactory.ParseExpression(source, vector.Index, consumeFullText: false)
                    is CollectionExpressionSyntax { ContainsDiagnostics: false } collection)
                    count = Count([collection]);
            }

            var line = 1 + source.AsSpan(0, match.Index).Count('\n');
            yield return new(name, count, path, line);
        }
    }

    private static IEnumerable<Send> FindSends(string source, string path)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var method = invocation.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
                IdentifierNameSyntax id => id.Identifier.ValueText,
                _ => "",
            };
            var nameIndex = method switch
            {
                "SendNotification" => 0,
                "sendNotification" when invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax { Token.Value: string } => 0,
                "sendNotification" or "SendNotificationIfCorporation" or "SendServiceNotification" => 1,
                "NotifyFleetMembers" => 2,
                "Tell" when invocation.Expression is MemberAccessExpressionSyntax
                    { Expression: IdentifierNameSyntax { Identifier.ValueText: "_space" } } => 1,
                _ => -1,
            };
            var arguments = invocation.ArgumentList.Arguments;
            if (method == "Build" && invocation.Expression is MemberAccessExpressionSyntax
                { Expression: IdentifierNameSyntax { Identifier.ValueText: "ClientCallRequest" } } &&
                arguments.Count >= 5 &&
                arguments[2].Expression is LiteralExpressionSyntax { Token.ValueText: "objectCaching" })
            {
                foreach (var name in Names(arguments[3].Expression))
                    yield return new(name, Count([arguments[4].Expression]), path, Line(invocation));
            }
            if (nameIndex >= 0 && arguments.Count >= nameIndex + 2)
            {
                var firstPayload = method is "SendServiceNotification" or "NotifyFleetMembers"
                    ? nameIndex + 1 : nameIndex + 2;
                foreach (var name in Names(arguments[nameIndex].Expression))
                    yield return new(name, Count(arguments.Skip(firstPayload).Select(arg => arg.Expression)), path, Line(invocation));
            }
        }

        foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            if (creation.ArgumentList is not { Arguments: var args } || args.Count < 2)
                continue;
            if (creation is ObjectCreationExpressionSyntax typed
                ? typed.Type.ToString() != "ClientNotification.Prepared"
                : args[1].Expression is not LiteralExpressionSyntax { Token.ValueText: "clientID" or "charid" or "fleetid" })
                continue;
            foreach (var name in Names(args[0].Expression))
                yield return new(name, Count(args.Skip(2).Select(arg => arg.Expression)), path, Line(creation));
        }

        // Include literal event names carried through delegates, switches, prepared batches and outbox payloads.
        foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
        {
            if (!literal.IsKind(SyntaxKind.StringLiteralExpression))
                continue;
            var name = literal.Token.ValueText;
            if (name is "DoDestinyUpdate" || (name.Length > 2 && name.StartsWith("On", StringComparison.Ordinal) &&
                char.IsAsciiLetterUpper(name[2]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
            {
                // This is a provisional reply metadata key rather than a named push.
                if (name == "OnAgentProvisionalResponse" && path == "src/Eve.Services/PacketDispatcher.cs")
                    continue;
                yield return new(name, null, path, Line(literal));
            }
        }
    }

    private static IEnumerable<string> Names(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => [literal.Token.ValueText],
        ConditionalExpressionSyntax conditional => Names(conditional.WhenTrue).Concat(Names(conditional.WhenFalse)),
        SwitchExpressionSyntax choice => choice.Arms.SelectMany(arm => Names(arm.Expression)),
        _ => [],
    };

    private static int? Count(IEnumerable<ExpressionSyntax> arguments)
    {
        var expressions = arguments.ToArray();
        if (expressions.Length != 1)
            return expressions.Length;

        return expressions[0] switch
        {
            CollectionExpressionSyntax collection when collection.Elements.All(element => element is ExpressionElementSyntax)
                => collection.Elements.Count,
            ImplicitArrayCreationExpressionSyntax array => array.Initializer.Expressions.Count,
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.Count,
            ObjectCreationExpressionSyntax or LiteralExpressionSyntax => 1,
            _ => null,
        };
    }

    private static bool Accepts(string counts, int actual) =>
        counts.Split(',').Any(count =>
        {
            if (count.EndsWith('+'))
                return actual >= int.Parse(count.AsSpan(0, count.Length - 1), System.Globalization.CultureInfo.InvariantCulture);
            var bounds = count.Split('-');
            var min = int.Parse(bounds[0], System.Globalization.CultureInfo.InvariantCulture);
            var max = bounds.Length == 1 ? min : int.Parse(bounds[1], System.Globalization.CultureInfo.InvariantCulture);
            return actual >= min && actual <= max;
        });

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static string FindSourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Eve.Host")))
                return dir.FullName;
        throw new InvalidOperationException("Run the notification contract test from the source checkout.");
    }
}
