namespace Eve.Skills.Tests;

public sealed class TrainingPointThresholdCacheTests
{
    private static readonly int[] RankBoundaries =
    [
        int.MinValue, int.MinValue + 1, -100, -1, 0,
        .. Enumerable.Range(1, 17),
        100, 1 << 24, int.MaxValue - 1, int.MaxValue
    ];

    private static readonly int[] LevelBoundaries =
    [
        int.MinValue, int.MinValue + 1, -1, 0, 1, 2, 3, 4, 5, 6, 9, int.MaxValue - 1, int.MaxValue
    ];

    private static long PreviousThreshold(int rank, int level)
    {
        var bounded = Math.Clamp(level, 0, SkillPoints.MaxLevel);
        return bounded == 0 ? 0 : (long)Math.Ceiling(rank * 250d * Math.Pow(2, 2.5 * (bounded - 1)));
    }

    private static int PreviousLevelAt(int rank, long points)
    {
        for (var level = SkillPoints.MaxLevel; level >= 1; level--)
        {
            if (points >= PreviousThreshold(rank, level))
            {
                return level;
            }
        }
        return 0;
    }

    [Fact]
    public void Cached_thresholds_keep_the_previous_formula_and_at_validation_at_signed_boundaries()
    {
        foreach (var rank in RankBoundaries)
        foreach (var level in LevelBoundaries)
        {
            var expected = PreviousThreshold(rank, level);
            Assert.Equal(expected, SkillPoints.ForTraining(rank, level));
            if (level is >= 0 and <= SkillPoints.MaxLevel)
            {
                Assert.Equal(expected, SkillPoints.At(rank, level));
            }
            else
            {
                var ex = Assert.Throws<ArgumentOutOfRangeException>(() => SkillPoints.At(rank, level));
                Assert.Equal("level", ex.ParamName);
                Assert.Equal(level, Assert.IsType<int>(ex.ActualValue));
            }
        }
    }

    [Fact]
    public void Cached_thresholds_preserve_level_detection_at_every_signed_rank_and_point_boundary()
    {
        foreach (var rank in RankBoundaries)
        {
            foreach (var points in new[] { long.MinValue, long.MinValue + 1, -1L, 0L, 1L, long.MaxValue - 1, long.MaxValue })
            {
                Assert.Equal(PreviousLevelAt(rank, points), SkillPoints.LevelAt(rank, points));
            }

            for (var level = 0; level <= SkillPoints.MaxLevel; level++)
            {
                var threshold = PreviousThreshold(rank, level);
                foreach (var points in new[] { threshold - 1, threshold, threshold + 1 })
                {
                    Assert.Equal(PreviousLevelAt(rank, points), SkillPoints.LevelAt(rank, points));
                }
            }
        }
    }

    [Fact]
    public void Cached_thresholds_and_level_detection_match_the_previous_formula_for_seeded_full_width_samples()
    {
        var random = new Random(468133);
        for (var i = 0; i < 10_000; i++)
        {
            var rank = (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1);
            var unrestrictedLevel = (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1);
            var boundedLevel = random.Next(SkillPoints.MaxLevel + 1);

            Assert.Equal(PreviousThreshold(rank, unrestrictedLevel), SkillPoints.ForTraining(rank, unrestrictedLevel));
            Assert.Equal(PreviousThreshold(rank, boundedLevel), SkillPoints.ForTraining(rank, boundedLevel));
            Assert.Equal(PreviousThreshold(rank, boundedLevel), SkillPoints.At(rank, boundedLevel));

            var points = random.NextInt64(long.MinValue, long.MaxValue);
            Assert.Equal(PreviousLevelAt(rank, points), SkillPoints.LevelAt(rank, points));

            var threshold = PreviousThreshold(rank, boundedLevel);
            foreach (var boundary in new[] { threshold - 1, threshold, threshold + 1 })
            {
                Assert.Equal(PreviousLevelAt(rank, boundary), SkillPoints.LevelAt(rank, boundary));
            }
        }
    }
}
