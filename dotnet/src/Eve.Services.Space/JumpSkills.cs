using Eve.Dogma;
using Eve.Skills;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>What the jump drive, the bridge and the conduit read of a pilot's skills.</summary>
internal static class JumpSkills
{
    /// <summary>A character's skill level, 0 when the character lacks it.</summary>
    public static async Task<int> LevelAsync(this PgSkillStore skills, NpgsqlDataSource source, int skillTypeId, long characterId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await skills.LevelAsync(connection, null!, characterId, skillTypeId, cancellationToken);
    }

    /// <summary>The share one level of a skill changes, from the SDE's percent.</summary>
    public static async Task<double> PerLevelAsync(this DogmaStatic statics, int skillTypeId, int attribute, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync([skillTypeId], cancellationToken);
        return statics.Type(skillTypeId) is { } skill && skill.Attributes.TryGetValue(attribute, out var percent)
            ? percent / 100
            : throw new InvalidOperationException($"skill {skillTypeId} has no attribute {attribute} in the SDE");
    }
}
