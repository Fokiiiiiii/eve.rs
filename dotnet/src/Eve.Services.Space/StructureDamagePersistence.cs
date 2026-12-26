using Npgsql;

namespace Eve.Services.Space;

public static class StructureDamagePersistence
{
    // The simulation has already stopped taking damage at this boundary and will not emit it again.
    public static async Task RetryShieldDepletionAsync(long itemId, Func<Task> persist, Action<string>? log)
    {
        var delay = 100;
        while (true)
        {
            try
            {
                await persist();
                return;
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                log?.Invoke($"the shield depletion of {itemId} could not be written; retrying in {delay} ms: {error.Message}");
                await Task.Delay(delay);
                delay = Math.Min(delay * 2, 10_000);
            }
        }
    }
}
