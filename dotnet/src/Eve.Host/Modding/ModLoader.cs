using System.Reflection;
using System.Runtime.Loader;
using Eve.Modding;

namespace Eve.Host.Modding;

/// <summary>A folder with a manifest that can be used.</summary>
internal sealed record ModFolder(string Path, ModManifest Manifest);

/// <summary>Finds the mods in a folder, puts them in load order and makes the instance of their entry class.</summary>
internal static class ModLoader
{
    /// <summary>The usable mods in load order (a mod follows its dependencies, otherwise by id), and why each of the others is not loaded.</summary>
    internal static (IReadOnlyList<ModFolder> Mods, IReadOnlyList<string> Problems) Discover(string directory)
    {
        var problems = new List<string>();
        var found = new SortedDictionary<string, ModFolder>(StringComparer.Ordinal);
        foreach (var path in Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
        {
            var manifestPath = Path.Combine(path, ModManifest.FileName);
            if (!File.Exists(manifestPath))
                continue;
            try
            {
                var manifest = ModManifest.Parse(File.ReadAllText(manifestPath));
                if (!manifest.Enabled)
                    continue;
                if (!found.TryAdd(manifest.Id, new ModFolder(path, manifest)))
                    problems.Add($"{Path.GetFileName(path)}: a mod with the id '{manifest.Id}' is already in {Path.GetFileName(found[manifest.Id].Path)}");
            }
            catch (Exception error) when (error is ModLoadException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{Path.GetFileName(path)}: {error.Message}");
            }
        }

        var ordered = new List<ModFolder>();
        var placed = new Dictionary<string, bool>(StringComparer.Ordinal); // false: being visited, or refused
        foreach (var mod in found.Values)
            Visit(mod);
        return (ordered, problems);

        bool Visit(ModFolder mod)
        {
            var id = mod.Manifest.Id;
            if (placed.TryGetValue(id, out var isPlaced))
                return isPlaced;
            placed[id] = false;
            foreach (var dependency in mod.Manifest.Dependencies)
            {
                if (found.TryGetValue(dependency, out var other) && Visit(other))
                    continue;
                problems.Add($"{id}: the mod it depends on, '{dependency}', is missing, cannot be loaded or depends on '{id}' itself");
                return false;
            }
            ordered.Add(mod);
            return placed[id] = true;
        }
    }

    /// <summary>Loads the assembly of the mod and makes its entry class.</summary>
    internal static IMod CreateInstance(ModFolder mod)
    {
        var path = Path.Combine(mod.Path, mod.Manifest.Assembly);
        if (!File.Exists(path))
            throw new ModLoadException($"the assembly {mod.Manifest.Assembly} is not in the folder of the mod");
        try
        {
            var assembly = new ModAssemblies(mod.Manifest.Id, path).LoadFromAssemblyPath(path);
            var type = assembly.GetType(mod.Manifest.Entry)
                ?? throw new ModLoadException($"{mod.Manifest.Assembly} has no class {mod.Manifest.Entry}");
            if (!typeof(IMod).IsAssignableFrom(type) || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null)
                throw new ModLoadException($"{mod.Manifest.Entry} must be a class that implements {nameof(IMod)} and has a public constructor without parameters");
            return (IMod)Activator.CreateInstance(type)!;
        }
        catch (Exception error) when (error is not ModLoadException)
        {
            var cause = error is TargetInvocationException { InnerException: { } inner } ? inner : error;
            throw new ModLoadException($"{mod.Manifest.Assembly} cannot be loaded: {cause.Message}", cause);
        }
    }

    /// <summary>
    /// The assemblies of one mod. What the server has too comes from the server, so that both mean the same types; anything else comes from the folder of the mod, where two mods may
    /// have different versions of a library.
    /// </summary>
    private sealed class ModAssemblies(string id, string path) : AssemblyLoadContext("mod " + id)
    {
        private readonly AssemblyDependencyResolver _resolver = new(path);

        protected override Assembly? Load(AssemblyName name)
        {
            try
            {
                return Default.LoadFromAssemblyName(name);
            }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException)
            {
                return _resolver.ResolveAssemblyToPath(name) is { } file ? LoadFromAssemblyPath(file) : null;
            }
        }

        protected override nint LoadUnmanagedDll(string name) =>
            _resolver.ResolveUnmanagedDllToPath(name) is { } file ? LoadUnmanagedDllFromPath(file) : 0;
    }
}
