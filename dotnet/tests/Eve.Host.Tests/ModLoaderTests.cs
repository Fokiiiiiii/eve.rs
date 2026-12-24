using Eve.Host.Modding;
using Eve.Modding;

namespace Eve.Host.Tests;

public sealed class ModLoaderTests : IDisposable
{
    private readonly string _mods = Directory.CreateTempSubdirectory("eve-mods-").FullName;

    // a loaded assembly stays open until the tests exit
    public void Dispose()
    {
        try { Directory.Delete(_mods, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string Manifest(string id, string extra = "", int api = ModApi.Version, string assembly = "Some.dll") =>
        $$"""{ "id": "{{id}}", "name": "Mod {{id}}", "version": "1.2", "apiVersion": {{api}}, "assembly": "{{assembly}}", "entry": "Some.Mod"{{extra}} }""";

    private void Add(string folder, string manifest)
    {
        var path = Directory.CreateDirectory(Path.Combine(_mods, folder)).FullName;
        File.WriteAllText(Path.Combine(path, ModManifest.FileName), manifest);
    }

    [Fact]
    public void Mods_load_after_their_dependencies_and_otherwise_by_id()
    {
        Add("1", Manifest("alpha", """, "dependencies": ["zeta"]"""));
        Add("2", Manifest("zeta"));
        Add("3", Manifest("beta"));
        Add("4", Manifest("resting", """, "enabled": false"""));
        Directory.CreateDirectory(Path.Combine(_mods, "no-manifest"));

        var (mods, problems) = ModLoader.Discover(_mods);

        Assert.Equal(["zeta", "alpha", "beta"], mods.Select(mod => mod.Manifest.Id));
        Assert.Empty(problems);
    }

    [Fact]
    public void A_mod_without_its_dependency_a_circle_and_a_second_mod_of_the_same_id_are_left_out()
    {
        Add("1", Manifest("first"));
        Add("2", Manifest("first"));
        Add("3", Manifest("lonely", ""","dependencies":["nowhere"]"""));
        Add("4", Manifest("left", ""","dependencies":["right"]"""));
        Add("5", Manifest("right", ""","dependencies":["left"]"""));
        Add("6", Manifest("follower", ""","dependencies":["lonely"]"""));

        var (mods, problems) = ModLoader.Discover(_mods);

        Assert.Equal("1", Path.GetFileName(Assert.Single(mods).Path));
        foreach (var name in new[] { "2:", "lonely:", "left:", "right:", "follower:" })
            Assert.Contains(problems, problem => problem.StartsWith(name, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "id": "ok_id" }""")]
    [InlineData("""{ "id": "ok_id", "name": "n", "version": "1", "apiVersion": 1, "assembly": "a.dll", "entry": "E", "unknown": 1 }""")]
    public void A_manifest_that_cannot_be_read_is_refused(string json) => Assert.Throws<ModLoadException>(() => ModManifest.Parse(json));

    [Theory]
    [InlineData("Upper")]
    [InlineData("a")]
    [InlineData("1st")]
    [InlineData("with-hyphen")]
    [InlineData("quote\\\"; drop")]
    public void An_id_that_cannot_name_a_schema_is_refused(string id) => Assert.Throws<ModLoadException>(() => ModManifest.Parse(Manifest(id)));

    [Theory]
    [InlineData("../Other.dll")]
    [InlineData("..\\\\Other.dll")]
    [InlineData("C:/Other.dll")]
    [InlineData("")]
    public void The_assembly_stays_in_the_folder_of_the_mod(string assembly) =>
        Assert.Throws<ModLoadException>(() => ModManifest.Parse(Manifest("some_mod", assembly: assembly)));

    [Theory]
    [InlineData(ModApi.OldestSupported - 1)]
    [InlineData(ModApi.Version + 1)]
    public void A_mod_for_another_api_version_is_refused(int version) => Assert.Throws<ModLoadException>(() => ModManifest.Parse(Manifest("some_mod", api: version)));

    [Fact]
    public void A_missing_assembly_a_missing_class_and_a_class_that_is_no_mod_are_named()
    {
        var self = typeof(ModLoaderTests).Assembly.Location;
        File.Copy(self, Path.Combine(_mods, Path.GetFileName(self)));
        ModFolder Folder(string assembly, string entry) => new(_mods, ModManifest.Parse(Manifest("some_mod", assembly: assembly)) with { Entry = entry });

        Assert.Contains("not in the folder", Assert.Throws<ModLoadException>(() => ModLoader.CreateInstance(Folder("Absent.dll", "Some.Mod"))).Message);
        Assert.Contains("no class", Assert.Throws<ModLoadException>(() => ModLoader.CreateInstance(Folder(Path.GetFileName(self), "Some.Mod"))).Message);
        Assert.Contains("must be a class", Assert.Throws<ModLoadException>(() => ModLoader.CreateInstance(Folder(Path.GetFileName(self), typeof(ModLoaderTests).FullName!))).Message);
        Assert.Equal(typeof(ProbeMod).FullName, ModLoader.CreateInstance(Folder(Path.GetFileName(self), typeof(ProbeMod).FullName!)).GetType().FullName);
    }

    [Fact]
    public void Quoted_words_of_a_command_stay_together() =>
        Assert.Equal(["give", "Antimatter Charge S", "500", ""], ModWords.Split("give \"Antimatter Charge S\"  500 \"\""));
}
