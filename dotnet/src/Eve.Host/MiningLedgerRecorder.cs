using Eve.Events;
using Eve.Ships;

namespace Eve.Host;

/// <summary>
/// Replays pre-existing ore events by event id and forwards moon mining to the observer ledger.
/// New grants already wrote the pilot's entry in the cargo transaction.
/// </summary>
public sealed class MiningLedgerRecorder(string spaceSchema)
{
    public async Task RecordAsync(EventContext context, CancellationToken cancellationToken)
    {
        if (context.Event.Topic == MoonMiningObserverEvent.Topic)
        {
            var observer = context.Event.Payload<MoonMiningObserverEvent>()
                ?? throw new InvalidDataException($"mining observer event {context.Event.Id} has no payload");
            await MiningLedgerStore.RecordObserverAsync(context.Connection, context.Transaction, spaceSchema, context.Event.Id,
                observer.Ore, MiningLedgerStore.FileTimeOf(observer.MinedAtMs), cancellationToken);
            return;
        }

        var ore = context.Event.Payload<OreMinedEvent>()
            ?? throw new InvalidDataException($"mining.ore_mined event {context.Event.Id} has no payload");
        await MiningLedgerStore.RecordAsync(context.Connection, context.Transaction, spaceSchema, context.Event.Id, ore,
            MiningLedgerStore.FileTimeOf(context.Event.OccurredMs), cancellationToken);
        var hasMoonMetadata = ore.MoonExtractionId > 0 || ore.MoonStructureId > 0 || ore.MoonId > 0 || ore.MoonOwnerCorporationId > 0;
        if (!hasMoonMetadata)
        {
            return;
        }
        if (ore.MoonExtractionId <= 0 || ore.MoonStructureId <= 0 || ore.MoonId <= 0 || ore.MoonOwnerCorporationId <= 0)
        {
            throw new InvalidDataException($"mining.ore_mined event {context.Event.Id} has incomplete moon observer metadata");
        }
        await context.PublishAsync(MoonMiningObserverEvent.Topic, new MoonMiningObserverEvent(context.Event.OccurredMs, ore),
            $"observer:{ore.MoonStructureId}", cancellationToken);
    }
}
