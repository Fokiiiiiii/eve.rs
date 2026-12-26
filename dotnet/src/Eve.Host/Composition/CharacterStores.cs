using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private StaticCatalogCache? catalogCache;

    private async Task OpenStorageAndCrimewatch()
    {
        miningLedgerReads = MiningLedgerQueries.Register(new Eve.ReadSide.ReadSide(source, new Dictionary<string, string>
        {
            [MiningLedgerQueries.SpaceSchema] = spaceSchema,
            [MiningLedgerQueries.StructuresSchema] = structureSchema,
        }));
        assetSafetySchema = Env("EVE_ASSET_SAFETY_SCHEMA", PersistenceStructureAssetSafetyReadModel.DefaultSchema);
        await PersistenceStructureAssetSafetyReadModel.MigrateAsync(source, assetSafetySchema);
        crimewatchSchema = Env("EVE_CRIMEWATCH_SCHEMA", Eve.Crimewatch.PgCrimewatchStore.DefaultSchema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(source, crimewatchSchema);
        crimewatchStore = new Eve.Crimewatch.PgCrimewatchStore(source, crimewatchSchema);

        agentMissionStore = new Eve.Agents.AgentMissionStore(
            source, Env("EVE_AGENTS_SCHEMA", Eve.Agents.AgentMissionStore.DefaultSchema), foundations.Scheduler, foundations.Events);
        storylineCounters = new Eve.Agents.StorylineCounters(source, Env("EVE_AGENTS_SCHEMA", Eve.Agents.AgentMissionStore.DefaultSchema));
        await Eve.Agents.AgentMissionStore.MigrateAsync(source, agentMissionStore.Schema);
        agentResearchProjects = new Eve.Agents.ResearchProjectStore(source, agentMissionStore.Schema);
        await Eve.Agents.ResearchProjectStore.MigrateAsync(source, agentMissionStore.Schema);
        agentLocates = new Eve.Agents.LocateStore(source, agentMissionStore.Schema);

        sde = catalogCache?.Reader(source) ?? new SdeReader(source);
    }

    private async Task LoadCatalogsAndStores()
    {
        startText = Env("EVE_START_STATION", "60015249");
        startStation = startText == "school" ? null : long.Parse(startText, System.Globalization.CultureInfo.InvariantCulture);
        var directory = Env(ClientStaticData.DirectoryVariable, "");
        var shared = catalogCache is not null && string.IsNullOrWhiteSpace(directory)
            ? await catalogCache.GetAsync(sde, build, startStation, useEmbeddedFlags: true)
            : null;
        catalog = shared?.Creation ?? await CreationCatalog.LoadAsync(sde, startStation);
        npcCharacterCorporations = (await sde.ReadAsync("npcCharacters"))
            .Where(row => row.Doc.TryGetProperty("corporationID", out var corporationId) &&
                corporationId.TryGetInt64(out var value) && value > 0)
            .ToDictionary(row => row.Key, row => row.Doc.GetProperty("corporationID").GetInt64());
        characters = new PgCharacterStore(source, characterSchema);
        items = new PgItemStore(source, inventorySchema);
        spaceItemStore = new PgSpaceItemStore(source, spaceSchema);
        itemTypes = new ItemTypeCatalog(sde);
        skills = new PgSkillStore(source, skillsSchema);
        skillCatalog = shared?.Skills ?? await SkillCatalog.LoadAsync(sde);
        wallets = new PgWalletStore(source, walletSchema);
        modules = new PgModuleStateStore(source, fittingSchema);
        savedFittings = new PgSavedFittingStore(source, fittingSchema);
        stations = shared?.Stations ?? await StationCatalog.LoadAsync(sde);
        // the client's disallowCyno and disallowScanning flags: the embedded client data, or the export named by EVE_CLIENT_SDE_DIR where it holds the file
        solarSystems = shared?.Systems ?? await SolarSystemCatalog.LoadAsync(sde, await ClientSystemFlags.LoadAsync(directory));
        dogma = shared?.CreateDogma(sde) ?? await DogmaStatic.LoadAsync(sde);
    }
}
