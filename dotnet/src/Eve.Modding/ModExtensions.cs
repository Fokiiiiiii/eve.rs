using System.Text.Json;

namespace Eve.Modding;

public sealed record ModChatLine(string Channel, long CharacterId, string Text, long TimeMs);

public interface IModChat
{
    /// <summary>Observes player lines before moderation. The channel is the room name without its domain.</summary>
    void OnLine(Func<ModChatLine, CancellationToken, Task> handler);

    /// <summary>Returns the text to deliver, or null to refuse delivery. Filters run in load order.</summary>
    void Filter(Func<ModChatLine, CancellationToken, Task<string?>> handler);

    /// <summary>Returns the number of connected occupants addressed.</summary>
    int Send(string channel, string speaker, string text);
    bool Tell(string channel, long characterId, string speaker, string text);
}

public enum ModRule { Bounty, NpcLootQuantity }

public interface IModRules
{
    void Multiply(ModRule rule, decimal factor);
    void Multiply(ModRule rule, Func<long, int, decimal> factor);
}

public sealed record ModWebhook(Guid Id, long Timestamp, JsonElement Body);

public interface IModWebhooks
{
    /// <summary>Reads the URL and secret from webhooks[name] in config.json.</summary>
    void Target(string name);
    Task<long> EnqueueAsync(string name, object body, CancellationToken cancellationToken = default);
    Task<long> EnqueueAsync(ModWork work, string name, object body, CancellationToken cancellationToken = default);

    /// <summary>POST /mods/{modId}/{name}. Changes made with the work commit with the receipt.</summary>
    void Receive(string name, Func<ModWebhook, ModWork, CancellationToken, Task> handler);
}
