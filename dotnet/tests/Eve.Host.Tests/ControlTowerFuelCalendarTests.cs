using Eve.Calendar;
using Eve.Data;
using Eve.Services;
using Eve.Services.Space;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class ControlTowerFuelCalendarTests
{
    [PgFact]
    public async Task Fuel_deadline_tracks_the_limiting_stock_in_one_corporation_event()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await CalendarStore.MigrateAsync(source);
        var calendar = new CalendarStore(source);
        var towerId = Random.Shared.NextInt64(1_000_000_000, long.MaxValue);
        const long owner = 98_000_001;
        const long pilot = 90_000_001;
        const long hour = 3_600_000;
        var periodEnd = new DateTimeOffset(2031, 5, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var forecast = SpaceContainers.FuelExhaustionMs(periodEnd, hour, 160, 40, 2, 1, true, false);
        Assert.Equal(periodEnd + 2 * hour, forecast);
        var refueled = SpaceContainers.FuelExhaustionMs(periodEnd, hour, 160, 40, 8, 1, true, false);
        Assert.Equal(periodEnd + 4 * hour, refueled);
        Assert.Equal(periodEnd, SpaceContainers.FuelExhaustionMs(periodEnd, hour, 39, 40, 8, 1, true, false));

        try
        {
            var created = Assert.IsType<ControlTowerFuelEventChange>(await Save(forecast));
            var updated = Assert.IsType<ControlTowerFuelEventChange>(await Save(refueled));
            Assert.Equal(created.EventId, updated.EventId);
            Assert.Equal(created.NewDateTime, updated.OldDateTime);
            Assert.Null(await Save(refueled));

            var visible = (await calendar.ListMonthAsync(pilot, owner, 0, 5, 2031))
                .Where(row => row.EventId == created.EventId);
            var row = Assert.Single(visible);
            Assert.Equal(CalendarStore.PosFuelAutoEventType, row.AutoEventType);
            Assert.Equal(Py.FileTimeFromUnixMs(refueled!.Value), row.EventDateTime);
            var reopened = new CalendarStore(source);
            Assert.DoesNotContain(await reopened.ListMonthAsync(pilot + 1, owner + 1, 0, 5, 2031),
                entry => entry.EventId == created.EventId);
            Assert.Contains(await reopened.ListMonthAsync(pilot, owner, 0, 5, 2031),
                entry => entry.EventId == created.EventId);

            Assert.NotNull(await Save(null)); // Calendar disabled, or the tower went offline.
            Assert.Null(await calendar.GetEventByIdAsync(created.EventId));
        }
        finally
        {
            await Save(null);
        }

        async Task<ControlTowerFuelEventChange?> Save(long? deadline)
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var change = await calendar.SetControlTowerFuelEventAsync(connection, transaction, towerId, owner, "Tower",
                deadline is { } value ? Py.FileTimeFromUnixMs(value) : null, Py.FileTimeFromUnixMs(periodEnd - hour));
            await transaction.CommitAsync();
            return change;
        }
    }
}
