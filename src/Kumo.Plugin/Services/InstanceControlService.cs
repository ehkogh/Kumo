using Kumo.Plugin.Api;
using Kumo.Plugin.Models;
using Kumo.Plugin.Protocol;
using Kumo.Plugin.Runtime;
using Photon.Hive.Plugin;

namespace Kumo.Plugin.Services;

/// <summary>Applies staff commands on the room fiber.</summary>
public sealed class InstanceControlService
{
    private readonly RoomState _state;
    private readonly IKumoApiClient _api;
    private readonly IPluginHost _host;
    private readonly IPluginLogger _log;
    private readonly SharingService _sharing;
    private readonly Dictionary<string, bool> _processed = new(StringComparer.Ordinal);
    private object? _timer;
    private bool _polling;

    public bool Closing { get; private set; }

    public InstanceControlService(RoomState state, IKumoApiClient api, IPluginHost host, IPluginLogger log, SharingService sharing)
    {
        _sharing = sharing;
        _state = state;
        _api = api;
        _host = host;
        _log = log;
    }

    public void Start() => _timer ??= _host.CreateTimer(Poll, 3000, 3000);

    public void Stop()
    {
        if (_timer is null) return;
        _host.StopTimer(_timer);
        _timer = null;
    }

    private void Poll()
    {
        if (_state.InstanceRunId.Length == 0) return;
        if (_polling) return;

        var roomId = _state.GameId;
        var runId = _state.InstanceRunId;
        var capacity = _state.Capacity;
        var players = _state.Actors.Values
            .Select(a => (a.UserId, a.Identity.User.LastPlatform ?? string.Empty)).ToList();
        _polling = true;
        _ = Task.Run(() =>
        {
            try
            {
                var commands = _api.GetInstanceCommands(roomId, runId, capacity, players);
                _host.Enqueue(() =>
                {
                    _polling = false;
                    if (_timer is null || _state.InstanceRunId != runId) return;
                    foreach (var command in commands)
                    {
                        try
                        {
                            if (!_processed.TryGetValue(command.Id, out var applied))
                            {
                                applied = Apply(command);
                                _processed[command.Id] = applied;
                            }
                            _api.InstanceCommandDone(roomId, runId, command.Id, applied);
                        }
                        catch (Exception ex)
                        {
                            _log.Warn($"Kumo: command {command.Id} failed: {ex.Message}");
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                _host.Enqueue(() =>
                {
                    _polling = false;
                    if (_timer is not null) _log.Warn($"Kumo: instance control poll failed: {ex.Message}");
                });
            }
        });
    }

    private bool Apply(InstanceCommand command)
    {
        if (command.Action == "close")
        {
            if (!Closing)
            {
                _state.CloseReason = "staff";
                Close("This instance was closed by staff.");
            }
            return true;
        }
        // A deleted print placed here (VRCat PrintEndpoints.QueueRemovalFromRooms): the print id
        // travels in Reason.
        if (command.Action == "removePrint") return _sharing.RemovePrint(command.Reason);
        if (Closing) return false;

        // Admin panel room controls. Mute lasts for the room's life, rejoins included.
        switch (command.Action)
        {
            case "mute" or "unmute":
                if (string.IsNullOrEmpty(command.UserId)) return false;
                if (command.Action == "mute") _state.MutedUsers[command.UserId!] = true;
                else _state.MutedUsers.TryRemove(command.UserId!, out _);
                _log.Info($"Kumo: staff {command.Action}d {command.UserId} in {_state.GameId}.");
                return true;
            case "clearItems":
                _sharing.ClearItems(string.IsNullOrEmpty(command.UserId) ? null : command.UserId);
                return true;
            case "limits":
                return ApplyLimits(command.Data);
        }

        if (command.Action is not ("kick" or "logout") || string.IsNullOrEmpty(command.UserId) || Closing) return false;
        var actors = _state.Actors.Values.Where(a => a.UserId == command.UserId).ToList();
        if (actors.Count == 0) return false;
        var message = command.Action == "logout" ? "An administrator signed you out." : "You were kicked from this instance.";
        foreach (var actor in actors) Remove(actor.ActorNumber, message);
        _log.Info($"Kumo: staff {command.Action} for {command.UserId} in {_state.GameId}.");
        return true;
    }

    /// <summary>
    /// "limits" from the admin panel, <c>{capacity, maxStickers}</c> (either may be null: unchanged).
    /// The player cap is the room's own (joins past twice it are refused, as for the world's); the
    /// sticker cap takes effect at once.
    /// </summary>
    private bool ApplyLimits(string? data)
    {
        if (string.IsNullOrEmpty(data)) return false;
        RoomLimits? limits;
        try { limits = Newtonsoft.Json.JsonConvert.DeserializeObject<RoomLimits>(data!); }
        catch (Newtonsoft.Json.JsonException) { return false; }
        if (limits is null) return false;
        if (limits.Capacity is int capacity and > 0) _state.Capacity = capacity;
        if (limits.MaxStickers is int stickers and >= 0) _sharing.SetMaxStickers(stickers);
        _log.Info($"Kumo: staff limits for {_state.GameId}: capacity {_state.Capacity}, stickers {_sharing.MaxStickersPerPlayer}.");
        return true;
    }

    private sealed class RoomLimits
    {
        [Newtonsoft.Json.JsonProperty("capacity")] public int? Capacity { get; set; }
        [Newtonsoft.Json.JsonProperty("maxStickers")] public int? MaxStickers { get; set; }
    }

    private void Close(string message)
    {
        Closing = true;
        foreach (var actor in _state.Actors.Values.ToList()) Remove(actor.ActorNumber, message);
        _log.Info($"Kumo: closing {_state.GameId} ({_state.CloseReason}).");
    }

    private void Remove(int actorNumber, string message)
    {
        _host.BroadcastEvent(new List<int> { actorNumber }, 0, EventCodes.ExecutiveMessage,
            PhotonPayload.Wrap(actorNumber, message), 0);
        _host.RemoveActor(actorNumber, message);
    }
}
