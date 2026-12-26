using System.Buffers.Binary;
using System.Text;

namespace Eve.Host.PublicGateway;

internal enum AchievementRewardKind : byte
{
    Unsupported = 0,
    Isk = 1,
    SkillPoints = 2,
    Item = 3,
    Title = 4,
}

internal sealed record AchievementReward(Guid Id, Guid? TitleId, bool RequiresOmega,
    AchievementRewardKind Kind = AchievementRewardKind.Title, long Quantity = 0, int ItemTypeId = 0);
internal sealed record AchievementMilestone(Guid Id, ulong Target, uint Points, AchievementReward[] Rewards);
internal sealed record AchievementDefinition(Guid Id, Guid CategoryId, long ReleasedMs, long ExpiresMs, AchievementMilestone[] Milestones);
internal sealed record AchievementCategory(Guid Id, Guid? ParentId, bool ContributesToTotal, AchievementMilestone[] Milestones);

/// <summary>The server-side fields of the client achievement FlatBuffer. The original asset is served separately.</summary>
internal sealed class AchievementCatalog(IEnumerable<AchievementDefinition> achievements, IEnumerable<AchievementCategory> categories)
{
    public IReadOnlyDictionary<Guid, AchievementDefinition> Achievements { get; } = achievements.ToDictionary(a => a.Id);
    public IReadOnlyDictionary<Guid, AchievementCategory> Categories { get; } = categories.ToDictionary(c => c.Id);

    public static AchievementCatalog Read(byte[] content)
    {
        var buffer = new Table(content, Root(content, "ACHV"u8));
        var achievements = new List<AchievementDefinition>();
        var categories = new List<AchievementCategory>();
        foreach (var slot in new[] { 0, 1, 2, 4 })
            if (buffer.Child(slot) is { } category)
                ReadCategory(category, null);
        if (categories.Count == 0 || achievements.Count == 0 || !buffer.Vector(3).Any())
            throw new InvalidDataException("The achievement asset has no categories, achievements or contribution methods.");
        return new AchievementCatalog(achievements, categories);

        void ReadCategory(Table category, Guid? parent)
        {
            var id = category.Id(0);
            categories.Add(new(id, parent, category.Byte(11, 1) != 0, ReadMilestones(category, 4, false)));
            foreach (var achievement in category.Vector(6))
                achievements.Add(new(achievement.Id(0), id, achievement.Long(8), achievement.Long(9), ReadMilestones(achievement, 7, true)));
            foreach (var child in category.Vector(5))
                ReadCategory(child, id);
        }
    }

    public static IReadOnlySet<Guid> ReadTitleIds(byte[] content)
    {
        var root = new Table(content, Root(content, "TITL"u8));
        var ids = root.Vector(0).Select(title => title.Id(0)).ToHashSet();
        if (ids.Count == 0)
            throw new InvalidDataException("The title asset has no definitions.");
        return ids;
    }

    private static AchievementMilestone[] ReadMilestones(Table parent, int slot, bool achievement) =>
        parent.Vector(slot).Select(milestone => new AchievementMilestone(milestone.Id(0),
            achievement ? (ulong)milestone.Long(1) : milestone.Uint(1), achievement ? milestone.Uint(2) : 0,
            milestone.Vector(achievement ? 3 : 2).Select(ReadReward).ToArray()))
            .OrderBy(milestone => milestone.Target).ThenBy(milestone => milestone.Id).ToArray();

    private static AchievementReward ReadReward(Table reward)
    {
        var id = reward.Id(0);
        var omega = reward.Byte(4) != 0;
        var kind = (AchievementRewardKind)reward.Byte(1);
        if (reward.Child(2) is not { } payload)
            return new(id, null, omega, AchievementRewardKind.Unsupported);

        return kind switch
        {
            AchievementRewardKind.Title => new(id, payload.Id(0), omega),
            AchievementRewardKind.Isk or AchievementRewardKind.SkillPoints => new(id, null, omega, kind, payload.Long(0)),
            AchievementRewardKind.Item when payload.Uint(0) <= int.MaxValue => new(id, null, omega, kind, payload.Long(1), (int)payload.Uint(0)),
            _ => new(id, null, omega, AchievementRewardKind.Unsupported),
        };
    }

    private static int Root(byte[] data, ReadOnlySpan<byte> fileId)
    {
        if (data.Length < 8 || !data.AsSpan(4, 4).SequenceEqual(fileId))
            throw new InvalidDataException("The definition asset has an unexpected FlatBuffer file identifier.");
        return BinaryPrimitives.ReadInt32LittleEndian(data);
    }

    private readonly struct Table(byte[] data, int offset)
    {
        private ReadOnlySpan<byte> At(int index, int length)
        {
            if (index < 0 || length < 0 || index > data.Length - length)
                throw new InvalidDataException("A definition field points outside the FlatBuffer.");
            return data.AsSpan(index, length);
        }

        private int Int(int index) => BinaryPrimitives.ReadInt32LittleEndian(At(index, 4));
        private int Short(int index) => BinaryPrimitives.ReadUInt16LittleEndian(At(index, 2));

        private int Field(int slot)
        {
            var table = checked(offset - Int(offset));
            var bytes = checked(4 + slot * 2);
            if (bytes + 2 > Short(table))
                return 0;
            var relative = Short(checked(table + bytes));
            return relative == 0 ? 0 : checked(offset + relative);
        }

        private int Target(int field)
        {
            var relative = Int(field);
            if (relative <= 0)
                throw new InvalidDataException("A definition field has an invalid forward offset.");
            return checked(field + relative);
        }

        public byte Byte(int slot, byte fallback = 0) => Field(slot) is > 0 and var field ? At(field, 1)[0] : fallback;
        public uint Uint(int slot) => Field(slot) is > 0 and var field ? BinaryPrimitives.ReadUInt32LittleEndian(At(field, 4)) : 0;
        public long Long(int slot) => Field(slot) is > 0 and var field ? BinaryPrimitives.ReadInt64LittleEndian(At(field, 8)) : 0;
        public Table? Child(int slot) => Field(slot) is > 0 and var field ? new Table(data, Target(field)) : null;

        public Guid Id(int slot)
        {
            if (Field(slot) is > 0 and var field)
            {
                var text = Target(field);
                if (Guid.TryParse(Encoding.ASCII.GetString(At(checked(text + 4), Int(text))), out var id) && id != Guid.Empty)
                    return id;
            }
            throw new InvalidDataException("A definition has no valid UUID.");
        }

        public IEnumerable<Table> Vector(int slot)
        {
            if (Field(slot) is not (> 0 and var field))
                yield break;
            var vector = Target(field);
            var size = Int(vector);
            var start = checked(vector + 4);
            if (size < 0 || size > (data.Length - start) / 4)
                throw new InvalidDataException("A definition vector points outside the FlatBuffer.");
            for (var index = 0; index < size; index++)
                yield return new Table(data, Target(start + 4 * index));
        }
    }
}
