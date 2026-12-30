using System.Xml.Linq;

namespace Eve.Host.Tests;

/// <summary>
/// The shape of the solution that docs/design/adr/0003 decides, kept by reading the project files: a domain module does not
/// know the wire or the legacy store. The Host retains a temporary legacy-store dependency while live data owners migrate.
/// </summary>
public class ArchitectureTests
{
    // Discovery sanity only: preserving the previous required modules does not limit the dynamic policy.
    private static readonly string[] RequiredDomainProjects =
    [
        "Eve.Data", "Eve.Sde", "Eve.Dogma", "Eve.Fitting", "Eve.Identity", "Eve.Inventory",
        "Eve.Skills", "Eve.Wallet", "Eve.Universe", "Eve.Characters", "Eve.Ships", "Eve.Space",
        "Eve.Npc", "Eve.Corporations", "Eve.Market", "Eve.Structures", "Eve.Scheduler", "Eve.Events",
    ];

    // ADR 0003 and FOUNDATIONS.md: discover gameplay modules and shared foundations automatically.
    // Host is composition; Macho/Marshal and Services are protocol adapters; ReadSide returns wire rowsets;
    // Modding is the plugin-facing integration layer; GameStore and Import are the legacy bridge.
    // Eve.Space is the simulation IPC foundation, which domain modules already use (e.g. Eve.Npc).
    private static bool IsDomainOrFoundation(string project) =>
        project is not ("Eve.Host" or "Eve.Macho" or "Eve.Marshal" or "Eve.ReadSide" or "Eve.Modding" or
            "Eve.GameStore" or "Eve.GameStore.Import" or "Eve.Services") &&
        !project.StartsWith("Eve.Services.", StringComparison.Ordinal);

    private static string Source
    {
        get
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "EveRs.slnx")))
                {
                    return Path.Combine(directory.FullName, "src");
                }
            }
            throw new InvalidOperationException("EveRs.slnx was not found above " + AppContext.BaseDirectory);
        }
    }

    /// <summary>Each source project and the projects it references, by name.</summary>
    private static Dictionary<string, string[]> References() =>
        Directory.GetFiles(Source, "*.csproj", SearchOption.AllDirectories).ToDictionary(
            file => Path.GetFileNameWithoutExtension(file),
            file => XDocument.Load(file).Descendants("ProjectReference")
                .Select(reference => Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value.Replace('\\', '/')))
                .ToArray());

    [Fact]
    public void The_projects_are_found()
    {
        var all = References();
        Assert.Contains("Eve.Host", all.Keys);
        Assert.True(all.Count >= 14, string.Join(", ", all.Keys));
        Assert.All(RequiredDomainProjects, project => Assert.Contains(project, all.Keys));
        Assert.Contains("Eve.Services", all.Keys);
        Assert.Contains("Eve.GameStore.Import", all.Keys);
        foreach (var (project, references) in all)
            foreach (var reference in references)
                Assert.True(all.ContainsKey(reference), $"{project} references undiscovered project {reference}");
    }

    [Fact]
    public void A_domain_module_builds_on_no_protocol_and_no_service()
    {
        var all = References();
        foreach (var (project, references) in all.Where(p => IsDomainOrFoundation(p.Key)))
        {
            var foreign = references.Where(r => !all.ContainsKey(r) || !IsDomainOrFoundation(r)).ToArray();
            Assert.True(foreign.Length == 0, $"{project} references {string.Join(", ", foreign)}: a domain module depends on domain modules and foundations only");
        }
    }

    // Return a concrete cycle, rather than enforcing a hand-maintained topological order.
    // The caller separately checks that every referenced project belongs to the allowed layer.
    private static string[]? FindDomainCycle(IReadOnlyDictionary<string, string[]> all)
    {
        var completed = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        var active = new HashSet<string>(StringComparer.Ordinal);

        string[]? Visit(string project)
        {
            if (completed.Contains(project))
                return null;
            if (!active.Add(project))
                return path.Skip(path.IndexOf(project)).Append(project).ToArray();
            path.Add(project);
            foreach (var reference in all[project].Where(r => all.ContainsKey(r) && IsDomainOrFoundation(r)))
            {
                if (Visit(reference) is { } cycle)
                    return cycle;
            }
            path.RemoveAt(path.Count - 1);
            active.Remove(project);
            completed.Add(project);
            return null;
        }

        foreach (var project in all.Keys.Where(IsDomainOrFoundation).OrderBy(p => p, StringComparer.Ordinal))
            if (Visit(project) is { } cycle)
                return cycle;
        return null;
    }

    [Fact]
    public void Domain_modules_do_not_depend_on_each_other_in_a_circle()
    {
        var cycle = FindDomainCycle(References());
        Assert.True(cycle is null, cycle is null ? "" : $"Domain cycle: {string.Join(" -> ", cycle)}");
    }

    [Fact]
    public void Newly_discovered_domains_and_foundations_participate_in_cycle_detection()
    {
        var graph = new Dictionary<string, string[]>
        {
            ["Eve.NewDomain"] = ["Eve.Scheduler"],
            ["Eve.Scheduler"] = ["Eve.NewDomain"],
            ["Eve.Services.NewAdapter"] = ["Eve.NewDomain"],
        };
        Assert.True(IsDomainOrFoundation("Eve.NewDomain"));
        Assert.True(IsDomainOrFoundation("Eve.Scheduler"));
        Assert.False(IsDomainOrFoundation("Eve.Services.NewAdapter"));
        Assert.Equal(new[] { "Eve.NewDomain", "Eve.Scheduler", "Eve.NewDomain" }, FindDomainCycle(graph));
        graph["Eve.Scheduler"] = [];
        Assert.Null(FindDomainCycle(graph));
    }

    [Fact]
    public void The_host_and_legacy_importer_are_the_only_projects_using_game_store()
    {
        foreach (var (project, references) in References())
        {
            // Host still opens and uses the legacy cache during normal runtime. Keep the exception
            // visible until the authoritative typed stores have replaced every live consumer.
            if (project is "Eve.GameStore.Import" or "Eve.Host")
            {
                Assert.Contains("Eve.GameStore", references);
                Assert.DoesNotContain("Eve.GameStore.Import", references);
                continue;
            }
            Assert.DoesNotContain("Eve.GameStore", references);
            Assert.DoesNotContain("Eve.GameStore.Import", references);
        }
    }
}
