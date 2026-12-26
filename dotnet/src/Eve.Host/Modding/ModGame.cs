using Eve.Characters;
using Eve.Ships;
using Eve.Services.Skills;
using Eve.Skills;

namespace Eve.Host.Modding;

/// <summary>The parts of the character services the mods act through; the composition that makes them hands them over.</summary>
internal sealed record ModGame(
    PgCharacterStore Characters, CharacterShips Ships, PersistenceMailSendHostAdapter Mail, PersistenceNewEdenStoreRuntime Redeeming,
    SkillCatalog SkillCatalog, PgSkillStore Skills, CharacterTraining Training, TrainingAnnouncer TrainingAnnouncer,
    Eve.Services.Space.Sites.CosmicSiteDirector? Sites = null, Func<int, Task>? RefreshSites = null);
