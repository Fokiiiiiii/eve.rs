namespace Eve.Dogma;

/// <summary>Applies a system beacon's static effects to a ship, its fittings and its pilot's applicable items.</summary>
public static class SystemEnvironment
{
    public static EffectDef? EffectOf(DogmaStatic statics, int beaconTypeId)
    {
        if (statics.Type(beaconTypeId) is not { } beacon)
            return null;

        var modifiers = new List<Modifier>();
        foreach (var effectId in beacon.EffectIds)
        {
            if (statics.Effect(effectId) is not { } effect)
                continue;
            foreach (var modifier in effect.Modifiers)
            {
                if (beacon.Attributes.TryGetValue(modifier.ModifyingAttributeId, out var value))
                    modifiers.Add(modifier with { Literal = value });
            }
        }
        return modifiers.Count == 0 ? null : new EffectDef(beaconTypeId, beacon.Name, EffectDef.System, modifiers);
    }
}
