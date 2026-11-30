using System.Collections.Concurrent;
using Kumo.Plugin.Models;

namespace Kumo.Plugin.Runtime;

public sealed class RoomState
{
    public ConcurrentDictionary<int, ActorState> Actors { get; } = new();

    public Dictionary<byte, int> RateLimits { get; } = new();

    public bool RateLimiterActive { get; set; }

    public int MaxAccountsPerIp { get; set; } = 5;

    public int Capacity { get; set; }

    /// <summary>Users staff muted in this room (admin panel): their voice is not relayed.</summary>
    public ConcurrentDictionary<string, bool> MutedUsers { get; } = new(StringComparer.Ordinal);

    public string GameId { get; set; } = string.Empty;

    public string InstanceRunId { get; set; } = string.Empty;

    public string CloseReason { get; set; } = "empty";

    public string WorldAuthor { get; set; } = string.Empty;

    public string InstanceCreator { get; set; } = string.Empty;
}
