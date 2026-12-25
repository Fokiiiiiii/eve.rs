using Eve.Host.MercenaryDens;

namespace Eve.Host.PublicGateway;

/// <summary>
/// The mercenary den namespaces of the public gateway (eve_public.sovereignty.mercenaryden.api and .activity.api): a character's dens with their growth and infomorphs, and the
/// operations of the dens. The field numbers are the client's descriptors.
/// </summary>
internal static class MercenaryDenGateway
{
    private const string DenPrefix = "eve_public.sovereignty.mercenaryden.api.";
    private const string ActivityPrefix = "eve_public.sovereignty.mercenaryden.activity.api.";

    /// <summary>The name and the description of an operation in the client's texts, by its dungeon.</summary>
    private static readonly Dictionary<int, (int Name, int Description)> Texts = new()
    {
        [12367] = (872444, 872445), [12368] = (872446, 872447), [12369] = (872448, 872449),
    };

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(MercenaryDenService dens)
    {
        var handlers = new Dictionary<string, GatewayHandler>(StringComparer.Ordinal);

        Add(DenPrefix, "GetAsOwner", async (request, character, _) =>
        {
            if (dens.Of(character, IdOf(request)) is not { } den || dens.SkyhookOf(den) is not { } skyhook)
                return (404, []);
            var writer = new ProtoWriter();
            writer.Message(1, Attributes(den));
            writer.Bool(2, den.Active);
            var evolution = new ProtoWriter();
            evolution.Message(1, Definition(den));
            evolution.Message(2, Simulation(den));
            writer.Message(3, evolution.ToArray());
            var infomorphs = new ProtoWriter();
            infomorphs.Message(1, InfomorphDefinition());
            var contents = new ProtoWriter();
            contents.Uint(1, (ulong)den.Infomorphs);
            contents.Message(2, Timestamp(den.InfomorphTickMs));
            infomorphs.Message(2, contents.ToArray());
            writer.Message(4, infomorphs.ToArray());
            writer.Bool(5, await dens.CanExtractAsync(den));
            writer.Message(6, SkillPlanWire.EncodeTypeId(skyhook.CorporationId));
            return (200, writer.ToArray());
        });

        Add(DenPrefix, "GetAllOwned", (_, character, _) =>
        {
            var writer = new ProtoWriter();
            foreach (var den in dens.OwnedBy(character))
                writer.Message(1, SkillPlanWire.EncodeTypeId(den.ItemId));
            return Task.FromResult((200, writer.ToArray()));
        });

        Add(DenPrefix, "GetMaximumForCharacter", async (_, character, ct) =>
        {
            var writer = new ProtoWriter();
            writer.Uint(1, (ulong)await dens.MaximumOfAsync(character, ct));
            writer.Uint(2, MercenaryDenRules.MaximumDens);
            return (200, writer.ToArray());
        });

        Add(ActivityPrefix, "GetAll", (_, character, _) =>
        {
            var writer = new ProtoWriter();
            foreach (var den in dens.OwnedBy(character))
                WriteActivities(writer, dens, den);
            return Task.FromResult((200, writer.ToArray()));
        });

        Add(ActivityPrefix, "GetForMercenaryDen", (request, character, _) =>
        {
            if (dens.Of(character, IdOf(request)) is not { } den)
                return Task.FromResult((404, Array.Empty<byte>()));
            var writer = new ProtoWriter();
            WriteActivities(writer, dens, den);
            writer.Message(2, Timestamp(den.NextActivitiesMs));
            return Task.FromResult((200, writer.ToArray()));
        });

        Add(ActivityPrefix, "GetCapacity", (_, _, _) =>
        {
            var writer = new ProtoWriter();
            writer.Uint(1, MercenaryDenRules.ActivityCapacity);
            return Task.FromResult((200, writer.ToArray()));
        });

        Add(ActivityPrefix, "Start", async (request, character, ct) =>
        {
            var id = SkillPlanWire.IdentifierOf(SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty);
            var (answer, den, activity) = await dens.StartActivityAsync(character, id, ct);
            if (answer != DenAnswer.Done)
                return (answer == DenAnswer.AlreadyStarted ? 409 : 404, []);
            var writer = new ProtoWriter();
            writer.Message(1, ActivityAttributes(dens, den!, activity!));
            return (200, writer.ToArray());
        });
        return handlers;

        void Add(string prefix, string method, Func<GatewayRequest, long, CancellationToken, Task<(int Status, byte[] Payload)>> body)
        {
            var response = prefix + method + "Response";
            handlers.Add(prefix + method + "Request", async (request, ct) =>
            {
                if (request.CharacterId is not { } character)
                    return new GatewayAnswer(400, "no active character", response, []);
                var (status, payload) = await body(request, character, ct);
                return new GatewayAnswer((uint)status, status == 200 ? "" : "the mercenary den cannot do that", response, payload);
            });
        }
    }

    /// <summary>Tells the owner's client of a change of an operation.</summary>
    public static void Publish(
        NoticeHub notices, MercenaryDenService dens, MercenaryDen den, DenActivityChange change, DenActivity activity, long previousExpiryMs, DenOperation? applied)
    {
        var writer = new ProtoWriter();
        var id = SkillPlanWire.EncodeIdentifier(activity.Id);
        if (change is DenActivityChange.Completed or DenActivityChange.Removed)
        {
            writer.Message(1, SkillPlanWire.EncodeTypeId(den.ItemId));
            writer.Message(2, id);
            if (applied is not null)
            {
                writer.Uint(3, unchecked((ulong)applied.DevelopmentImpact));
                writer.Uint(4, unchecked((ulong)applied.AnarchyImpact));
                writer.Uint(5, (ulong)applied.InfomorphBonus);
            }
        }
        else
        {
            writer.Message(1, id);
            writer.Message(2, ActivityAttributes(dens, den, activity));
            if (change == DenActivityChange.Added)
                writer.Message(3, SkillPlanWire.EncodeTypeId(den.SolarSystemId));
            else if (change == DenActivityChange.ExpiryChanged)
                writer.Message(3, Timestamp(previousExpiryMs));
        }
        notices.Publish($"{ActivityPrefix}{change}Notice", writer.ToArray(), den.CharacterId);
    }

    public static void PublishEvolution(NoticeHub notices, MercenaryDen den)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeTypeId(den.ItemId));
        writer.Message(2, Simulation(den));
        notices.Publish(DenPrefix + "EvolutionStateChangedNotice", writer.ToArray(), den.CharacterId);
    }

    private static long IdOf(GatewayRequest request) => SkillPlanWire.VarintOf(SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty, 1);

    private static byte[] Attributes(MercenaryDen den)
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeTypeId(den.CharacterId));
        writer.Message(2, SkillPlanWire.EncodeTypeId(den.SkyhookId));
        writer.Message(3, SkillPlanWire.EncodeTypeId(den.SolarSystemId));
        writer.Message(4, SkillPlanWire.EncodeTypeId(den.PlanetId));
        writer.Message(5, SkillPlanWire.EncodeTypeId(den.TypeId));
        return writer.ToArray();
    }

    private static byte[] Definition(MercenaryDen den)
    {
        var definition = new ProtoWriter();
        for (var track = 1; track <= 2; track++)
        {
            var writer = new ProtoWriter();
            writer.Uint(1, MercenaryDenRules.LevelSeconds);
            foreach (var stage in MercenaryDenRules.Stages)
            {
                var row = Stage(stage.Stage, stage.Lower, stage.Upper);
                if (track == 2)
                    row.Uint(4, (ulong)MercenaryDenRules.WorkforceTaken(den.PlanetWorkforce, stage.Stage));
                writer.Message(2, row.ToArray());
            }
            definition.Message(track, writer.ToArray());
        }
        return definition.ToArray();
    }

    private static ProtoWriter Stage(int stage, int lower, int upper)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)stage);
        writer.Uint(2, (ulong)lower);
        writer.Uint(3, (ulong)upper);
        return writer;
    }

    private static byte[] Simulation(MercenaryDen den)
    {
        var writer = new ProtoWriter();
        writer.Bool(1, den.Paused);
        writer.Bool(2, den.Active);
        writer.Message(3, Track(den.Development, den.DevelopmentAtMs));
        writer.Message(4, Track(den.Anarchy, den.AnarchyAtMs));
        return writer.ToArray();

        byte[] Track(int level, long atMs)
        {
            var track = new ProtoWriter();
            track.Uint(1, (ulong)level);
            track.Uint(2, (ulong)MercenaryDenRules.StageOf(level));
            if (den.Paused)
                track.Message(3, Timestamp(den.PausedAtMs));
            track.Message(4, Timestamp(atMs));
            return track.ToArray();
        }
    }

    private static byte[] InfomorphDefinition()
    {
        var writer = new ProtoWriter();
        writer.Message(1, SkillPlanWire.EncodeTypeId(MercenaryDenRules.InfomorphTypeId));
        writer.Uint(2, MercenaryDenRules.InfomorphTickSeconds);
        foreach (var stage in MercenaryDenRules.Stages)
        {
            var (lower, upper) = MercenaryDenRules.InfomorphBand(stage.Stage);
            writer.Message(3, Stage(stage.Stage, lower, upper).ToArray());
        }
        writer.Uint(4, MercenaryDenRules.InfomorphCapacity);
        return writer.ToArray();
    }

    private static void WriteActivities(ProtoWriter writer, MercenaryDenService dens, MercenaryDen den)
    {
        foreach (var activity in den.Activities)
        {
            var row = new ProtoWriter();
            row.Message(1, SkillPlanWire.EncodeIdentifier(activity.Id));
            row.Message(2, ActivityAttributes(dens, den, activity));
            writer.Message(1, row.ToArray());
        }
    }

    private static byte[] ActivityAttributes(MercenaryDenService dens, MercenaryDen den, DenActivity activity)
    {
        var operation = dens.Operations.First(operation => operation.DungeonId == activity.DungeonId);
        var (name, description) = Texts.GetValueOrDefault(activity.DungeonId);
        var template = new ProtoWriter();
        template.Message(1, SkillPlanWire.EncodeTypeId(name));
        template.Message(2, SkillPlanWire.EncodeTypeId(description));
        template.Message(3, SkillPlanWire.EncodeTypeId(activity.DungeonId));
        template.Uint(4, unchecked((ulong)operation.DevelopmentImpact));
        template.Uint(5, unchecked((ulong)operation.AnarchyImpact)); // int32: a negative one is ten bytes
        template.Uint(6, (ulong)operation.InfomorphBonus);
        var writer = new ProtoWriter();
        writer.Message(1, template.ToArray());
        writer.Message(2, SkillPlanWire.EncodeTypeId(den.ItemId));
        writer.Bool(3, activity.Started);
        writer.Message(4, Timestamp(activity.ExpiresMs));
        writer.Message(5, SkillPlanWire.EncodeTypeId(den.SolarSystemId));
        return writer.ToArray();
    }

    private static byte[] Timestamp(long ms)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)(ms / 1000));
        return writer.ToArray();
    }
}
