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
        if (command.Action is not ("kick" or "logout") || string.IsNullOrEmpty(command.UserId) || Closing) return false;
        var actors = _state.Actors.Values.Where(a => a.UserId == command.UserId).ToList();
        if (actors.Count == 0) return false;
        var message = command.Action == "logout" ? "An administrator signed you out." : "You were kicked from this instance.";
        foreach (var actor in actors) Remove(actor.ActorNumber, message);
        _log.Info($"Kumo: staff {command.Action} for {command.UserId} in {_state.GameId}.");
        return true;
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
