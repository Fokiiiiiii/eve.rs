using Eve.Content;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Space;
using static Eve.Host.VoidSpaceCatalog;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async ValueTask<HackableTarget?> FindVoidRelicAsync(ClientSession session, long itemId, CancellationToken ct)
    {
        var binding = await FindAbyssalRpcParticipantAsync(session, ct);
        if (binding is null || binding.Participant.Status != AbyssalParticipantStatus.Active ||
            binding.Run.Data.Plan.VoidSpace is null || binding.Run.Data.ExitMode != AbyssalExitMode.None)
            return null;
        var run = binding.Run;
        var entity = run.Data.Rooms.Single().Entities.SingleOrDefault(e => e.EntityId == itemId);
        if (entity is null || run.Data.Plan.Rooms.Single().EnvironmentObjects
                .SingleOrDefault(o => o.Key == entity.PlanKey)?.RelicDifficulty is not { } difficulty)
            return null;
        var item = await items.GetAsync(itemId, ct);
        if (item is null || item.TypeId != entity.TypeId || item.LocationId != run.Data.SpaceLocationId ||
            !string.IsNullOrEmpty(item.CustomInfo)) return null;
        return new HackableTarget(itemId, run.Data.SpaceLocationId, difficulty, true, entity.TypeId)
            { VoidInstanceId = run.InstanceId };
    }

    private async ValueTask<IReadOnlyList<HackingLootItem>> SettleVoidRelicAsync(
        ClientSession session, HackableTarget target, bool won, CancellationToken ct)
    {
        if (!won || await FindVoidRelicAsync(session, target.ItemId, ct) != target) return [];
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var instance = await foundations.Content.GetForUpdateAsync(connection, tx, target.VoidInstanceId, ct);
        var data = instance?.Data<AbyssalRunData>();
        if (instance is not { State: "active" } || data?.Plan.VoidSpace is null ||
            data.ExitMode != AbyssalExitMode.None || data.RunExpiresAtMs <= foundations.Scheduler.Now ||
            !data.Participants.Any(p => p.CharacterId == session.CharacterId && p.Status == AbyssalParticipantStatus.Active))
            return [];
        var item = await items.LockAndGetAsync(connection, tx, target.ItemId, ct);
        if (item is null || item.LocationId != data.SpaceLocationId || item.TypeId != target.TypeId ||
            !string.IsNullOrEmpty(item.CustomInfo)) return [];
        await items.SetCustomInfoAsync(connection, tx, item.Id, "void-relic-opened", ct);
        await tx.CommitAsync(ct);
        // The client room has no drop table. Do not roll ordinary exploration-site loot.
        return [];
    }

    private async Task<AbyssalRunPlan> PlanVoidSpaceAsync(Encounter encounter,
        IReadOnlyList<AbyssalParticipantAdmission> crew, CancellationToken ct)
    {
        var systems = solarSystems.Systems.Where(s => s.Id is >= 34_000_000 and <= 34_999_999 &&
            s.RegionId is >= 14_000_001 and <= 14_000_005).ToArray();
        if (systems.Length == 0) throw Unavailable();
        var objects = encounter.Room.Objects;
        var types = await itemTypes.GetAsync(objects.Select(o => o.TypeId).Distinct(), ct);
        if (objects.Any(o => !types.ContainsKey(o.TypeId))) throw Unavailable();
        var weather = abyssalCatalog.WeatherStages.Where(stage => types.ContainsKey(stage.TypeId)).ToArray();
        if (weather.Length != 1 || weather[0].Effects.Any(effect => !dogma.BuffCollections.ContainsKey(effect.CollectionId)))
            throw Unavailable();

        var names = types.ToDictionary(pair => pair.Key, pair => pair.Value.Name);
        var bosses = objects.Where(o => names[o.TypeId].Contains("Boss Spawner", StringComparison.Ordinal)).ToArray();
        var command = bosses.Length == 0 ? null : bosses[Random.Shared.Next(bosses.Length)];
        var drifter = command is not null && names[command.TypeId].Contains("Drifter", StringComparison.Ordinal);
        var npcTypes = new Dictionary<string, int>();
        if (command is not null)
        {
            // The client supplies alternative spawners, not their server-side wave tables.
            // Match the numbered variants to the SDE's damaged battleship families.
            var hulls = await sde.ReadByFieldAsync("types", "groupID", [1982], ct);
            int Hull(string name) => (int)(hulls.SingleOrDefault(t => SdeReader.English(t.Doc.GetProperty("name")) == name)
                ?? throw Unavailable()).Key;
            var rank = names[command.TypeId].Split(' ')[^1];
            var condition = rank switch
            {
                "1" => "Ruptured",
                "2" => "Battered",
                "3" => "Impaired",
                "4" => "Dievas",
                _ => throw Unavailable(),
            };
            npcTypes.Add(command.Key, Hull(drifter
                ? rank == "4" ? "Tyrannos Typhon" : $"{condition} Drifter Battleship"
                : $"{condition} Shackling Leshak"));
            foreach (var obj in objects.Where(o => o.Triggered))
            {
                var name = names[obj.TypeId];
                if (name.Contains(drifter ? "Sleeper Drone Spawner" : "Minion Spawner", StringComparison.Ordinal))
                    npcTypes[obj.Key] = Hull(drifter ? "Awoken Preserver" : "Impaired Blitzing Kikimora");
                else if (types[obj.TypeId].GroupId == 383 && name.Contains(drifter ? "Restless" : "Werpost", StringComparison.Ordinal))
                    npcTypes[obj.Key] = obj.TypeId;
            }
        }

        await dogma.EnsureTypesAsync(types.Keys.Concat(npcTypes.Values).Distinct().ToArray(), ct);
        var planned = new List<AbyssalEnvironmentObjectPlan>();
        foreach (var obj in objects)
        {
            var npc = npcTypes.TryGetValue(obj.Key, out var hull);
            if (!npc && (obj.Triggered || types[obj.TypeId].GroupId == 227)) continue;
            var type = npc ? hull : obj.TypeId;
            var definition = dogma.Type(type) ?? throw Unavailable();
            if (npc && !Eve.Npc.NpcHull.HasHitPoints(definition)) throw Unavailable();
            var role = npc ? "npc" : type == ExitGate ? "gate" : type == weather[0].TypeId ? "weather_object" : "prop";
            var relic = definition.Attributes.GetValueOrDefault(1927) > 0 && definition.Attributes.GetValueOrDefault(182) == 13278;
            planned.Add(new(obj.Key, type, obj.Offset, obj.Rotation, role, "client-dungeon")
            {
                PresentationRadiusMeters = obj.Radius,
                AggressionRange = obj.AggressionRange,
                RelicDifficulty = relic ? (int)definition.Attributes[1919] : null,
            });
        }

        var spawns = planned.Where(o => o.Role == "npc").GroupBy(o => o.TypeId)
            .Select(group => new AbyssalNpcSpawnPlan(group.Key, group.Count())).ToArray();
        var room = new AbyssalRoomPlan(1, spawns, [], [], $"void:{encounter.Dungeon}:{encounter.Room.Id}")
        {
            NebulaGraphicId = encounter.Nebula,
            EnvironmentObjects = planned,
        };
        return new AbyssalRunPlan(weather[0].Stage, weather[0].WeatherType, encounter.Nebula, encounter.Maximum, [room])
        {
            SpaceLocationId = systems[Random.Shared.Next(systems.Length)].Id,
            VoidSpace = new(encounter.Dungeon, encounter.Room.Id, command?.Key, [.. crew.Select(p => p.ShipTypeId).Distinct()]),
        };
    }
}
