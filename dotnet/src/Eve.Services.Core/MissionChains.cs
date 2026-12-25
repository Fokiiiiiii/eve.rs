using System.Text.RegularExpressions;

namespace Eve.Services.Core;

/// <summary>
/// The missions that follow one another, as their names say it: "The Missing Reporters - Political Foes (2 of 3)" is the second part of "The Missing Reporters".
/// The static data has no link between them. Parts belong together when the name before the dash, the number of parts and the level are the same and the
/// factions do not differ; a part may exist in several versions.
/// </summary>
public sealed partial class MissionChains
{
    private readonly record struct Key(string Name, int Parts, long Level);

    private readonly record struct Part(Key Chain, int Number, long? FactionId);

    private readonly Dictionary<long, Part> _parts = [];
    private readonly Dictionary<(Key Chain, int Number), List<long>> _missions = [];

    internal MissionChains(IEnumerable<MissionStatic> missions, Func<long, long?> levelOf, Func<long, bool> isEpicArcStep)
    {
        foreach (var mission in missions.OrderBy(mission => mission.MissionId))
        {
            var match = PartName().Match(mission.NameEn);
            if (!match.Success || isEpicArcStep(mission.MissionId) || levelOf(mission.MissionId) is not { } level) continue;
            var name = Dash().Split(match.Groups[1].Value, 2)[0].Trim().ToLowerInvariant();
            if (name.Length == 0 || !int.TryParse(match.Groups[2].Value, out var number) || !int.TryParse(match.Groups[3].Value, out var parts)) continue;
            var part = new Part(new Key(name, parts, level), number, mission.FactionId);
            _parts[mission.MissionId] = part;
            if (!_missions.TryGetValue((part.Chain, number), out var versions))
                _missions[(part.Chain, number)] = versions = [];
            versions.Add(mission.MissionId);
        }
    }

    /// <summary>The versions of the part after a mission, those with the closest ID first (the versions of one chain were made together); none after the last part.</summary>
    public IReadOnlyList<long> Next(long missionId) =>
        [.. Beside(missionId, 1).OrderBy(id => Math.Abs(id - missionId)).ThenBy(id => id)];

    /// <summary>Whether a mission that can be offered leads to this one, so an agent does not begin with it.</summary>
    public bool IsContinuation(long missionId, Func<long, bool> canBeOffered) => Beside(missionId, -1).Any(canBeOffered);

    private IEnumerable<long> Beside(long missionId, int step) =>
        _parts.TryGetValue(missionId, out var part) && _missions.TryGetValue((part.Chain, part.Number + step), out var versions)
            ? versions.Where(id => part.FactionId is null || _parts[id].FactionId is not { } faction || faction == part.FactionId)
            : [];

    [GeneratedRegex(@"^(.*?)\s*\((\d{1,3}) of (\d{1,3})\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex PartName();

    [GeneratedRegex(@"\s+[-\u2013]\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Dash();
}
