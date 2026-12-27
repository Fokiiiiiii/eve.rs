using System.Collections.Concurrent;
using System.Diagnostics;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;
using Xunit;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [RealAbyssalSimPgFact]
    public async Task Miner_I_delivers_a_full_and_a_manually_stopped_cycle_from_a_seeded_belt_to_cargo()
    {
        const int system = 30_001_408, veldspar = 1230, minerI = 483, rifter = 587;
        const string effect = "miningLaser";
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_BINARY")!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        start.Environment["EVE_SIM_LISTEN"] = "127.0.0.1:0";
        start.Environment["EVE_SDE_DIR"] = Environment.GetEnvironmentVariable("EVE_ABYSSAL_SIM_SDE")!;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Simulation failed to start.");
        Task<string>? remainingError = null;
        try
        {
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            const string listenPrefix = "eve-sim: listening on ";
            string? endpoint = null;
            while (await process.StandardError.ReadLineAsync(ready.Token) is { } line)
            {
                if (line.StartsWith(listenPrefix, StringComparison.Ordinal))
                {
                    endpoint = line[listenPrefix.Length..];
                    break;
                }
            }
            Assert.NotNull(endpoint);
            remainingError = process.StandardError.ReadToEndAsync();

            await using var rig = await CharacterHostRig.CreateAsync(simSocket: $"tcp:{endpoint}");
            await rig.WaitForSimulationConnectionAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var token = timeout.Token;
            var character = await rig.CreateCharacterAsync();
            await rig.SetSkillLevelAsync(character, 3386, 1); // Mining
            var ship = await GiveItemAsync(rig, character, rifter, rig.Station, ItemFlags.Hangar, singleton: true);
            await SetShipAsync(rig, character, ship);
            var laser = await GiveItemAsync(rig, character, minerI, ship, 27, singleton: true);
            await using (var connection = await rig.Source.OpenConnectionAsync(token))
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await new PgModuleStateStore(rig.Source, rig.FittingSchema).SetAsync(connection, transaction, laser, ItemState.Online, token);
                await transaction.CommitAsync(token);
            }

            var sink = new MiningPacketSink();
            var session = new ClientSession { SessionId = 71, CharacterId = character, UserId = 1, Sink = sink };
            session.Set("stationid", new PyLong(rig.Station));
            session.Set("shipid", new PyLong(ship));
            rig.Sessions.Enter(character, session);
            Assert.Null(await rig.Space.RelocateAsync(session, system, null, null, token));
            Assert.True(await rig.Space.BindAsync(session, token));
            var items = new PgItemStore(rig.Source, rig.InventorySchema);
            var rocks = await new PgSpaceItemStore(rig.Source, rig.SpaceSchema).InSystemAsync(system, token);
            var itemsById = (await items.GetManyAsync(rocks.Select(rock => rock.ItemId), token)).ToDictionary(item => item.Id);
            var beltRock = rocks.First(rock => rock.LauncherId > 0 && itemsById[rock.ItemId].TypeId == veldspar);
            var original = itemsById[beltRock.ItemId];
            Assert.Equal(150_000L, original.Quantity);
            Assert.Equal((system, CharacterShips.InSpaceFlag), ((int)original.LocationId, original.Flag));

            var position = beltRock.Position.ToArray();
            position[0] += beltRock.Radius + 1_444d;
            Assert.Null(await rig.Space.RelocateAsync(session, system, position, [1d, 0d, 0d], token));
            Assert.True(await rig.Space.BindAsync(session, token));
            var locking = await rig.Space.OrderAsync(session, TargetingOrder.Lock, [original.Id], token);
            Assert.NotNull(locking);
            Assert.True(locking.Ok, locking.Reason);
            while (!(await rig.Space.OrderAsync(session, TargetingOrder.Targets, [], token))!.Targets.Contains(original.Id))
                await Task.Delay(50, token);

            var dogma = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("dogmaIM"));
            Assert.Equal(new PyInt(1), await BoundAtAsync(dogma, session, system, "Activate",
                new PyLong(laser), new PyStr(effect), new PyLong(original.Id), new PyInt(3)));

            var ledger = new PgWorkCycleLedger(rig.Source, rig.SpaceSchema);
            var full = await ReadGrantAsync(0);
            Assert.True(full.DeliveredUnits > 0);
            await Task.Delay(TimeSpan.FromSeconds(4), token);
            Assert.Equal(new PyInt(1), await BoundAtAsync(dogma, session, system, "Deactivate", new PyLong(laser), new PyStr(effect)));
            var partial = await ReadGrantAsync(full.CycleId);
            Assert.InRange(partial.DeliveredUnits, 1L, full.DeliveredUnits - 1);
            while (rig.Space.IsModuleActive((ulong)session.SessionId, laser))
                await Task.Delay(50, token);

            var delivered = full.DeliveredUnits + partial.DeliveredUnits;
            var ore = (await items.InContainerAsync(ship, token)).Where(item => item.TypeId == veldspar).ToArray();
            Assert.All(ore, stack => Assert.Equal(CharacterShips.CargoFlag, stack.Flag));
            Assert.Equal(delivered, ore.Sum(stack => stack.Quantity));
            Assert.Equal(original.Quantity - full.DeliveredUnits, full.UnitsRemaining);
            Assert.Equal(original.Quantity - delivered, partial.UnitsRemaining);
            Assert.Equal(partial.UnitsRemaining, (await items.GetAsync(original.Id, token))!.Quantity);

            var notices = Notifications(sink.Packets).Where(notice => notice.Name is "OnItemChange" or "OnOreMined")
                .TakeLast(4).ToArray();
            Assert.Equal(["OnItemChange", "OnOreMined", "OnItemChange", "OnOreMined"], notices.Select(notice => notice.Name));
            Assert.Equal(new PyInt(veldspar), Field(notices[1].Args[0], "oreType"));
            Assert.Equal(InventoryWire.Id(original.Id), Field(notices[3].Args[0], "itemID"));
            Assert.Equal(new PyLong(full.DeliveredUnits), Field(notices[1].Args[0], "quantity_added"));
            Assert.Equal(new PyLong(partial.DeliveredUnits), Field(notices[3].Args[0], "quantity_added"));

            async Task<WorkCycleRecord> ReadGrantAsync(long previousCycleId)
            {
                while (true)
                {
                    if (await ledger.LastAsync(laser, token) is { } grant && grant.CycleId != previousCycleId)
                    {
                        Assert.True(grant.Accepted, grant.Reason);
                        return grant;
                    }
                    await Task.Delay(50, token);
                }
            }
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            if (remainingError is not null)
                await remainingError;
        }
    }

    private sealed class MiningPacketSink : IPacketSink
    {
        public ConcurrentQueue<PyValue> Packets { get; } = new();
        public void Send(PyValue packet) => Packets.Enqueue(packet);
    }
}
