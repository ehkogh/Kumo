using System.Collections;
using Kumo.Plugin.Api;
using Kumo.Plugin.Models;
using Kumo.Plugin.Protocol;
using Kumo.Plugin.Runtime;
using Photon.Hive.Plugin;

namespace Kumo.Plugin.Services;

/// <summary>Applies staff commands on the room fiber and expires rooms that have lived too long.</summary>
public sealed class InstanceControlService
{
    private readonly RoomState _state;
    private readonly IKumoApiClient _api;
    private readonly IPluginHost _host;
    private readonly IPluginLogger _log;
    private readonly int _maxRoomAgeHours;
    private readonly int _emptyRoomCloseMinutes;
    private readonly Dictionary<string, bool> _processed = new(StringComparer.Ordinal);
    private object? _timer;
    private bool _polling;
    private DateTimeOffset? _emptySince;

    public bool Closing { get; private set; }

    public InstanceControlService(RoomState state, IKumoApiClient api, IPluginHost host, IPluginLogger log,
        int maxRoomAgeHours, int emptyRoomCloseMinutes)
    {
        _state = state;
        _api = api;
        _host = host;
        _log = log;
        _maxRoomAgeHours = maxRoomAgeHours;
        _emptyRoomCloseMinutes = emptyRoomCloseMinutes;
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
        if (!Closing && _maxRoomAgeHours > 0 && DateTimeOffset.UtcNow - _state.CreatedAt >= TimeSpan.FromHours(_maxRoomAgeHours))
        {
            _state.CloseReason = "maximum age";
            Close("This instance has reached its time limit.");
            return;
        }
        _emptySince = _state.Actors.IsEmpty ? _emptySince ?? DateTimeOffset.UtcNow : null;
        if (!Closing && _emptyRoomCloseMinutes > 0 && _emptySince is { } since &&
            DateTimeOffset.UtcNow - since >= TimeSpan.FromMinutes(_emptyRoomCloseMinutes))
        {
            _state.CloseReason = "idle";
            Close("This instance has been empty for too long.");
            return;
        }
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
        if (command.Action != "kick" || string.IsNullOrEmpty(command.UserId) || Closing) return false;
        var actors = _state.Actors.Values.Where(a => a.UserId == command.UserId).ToList();
        if (actors.Count == 0) return false;
        foreach (var actor in actors) Remove(actor.ActorNumber, "You were kicked from this instance.");
        _log.Info($"Kumo: staff kicked {command.UserId} from {_state.GameId}.");
        return true;
    }

    private void Close(string message)
    {
        Closing = true;
        // 253 is IsOpen and 245 is EmptyRoomTtl in Photon's game property table.
        // This also closes a room with no actors: OpenPhoton's sweep sees TTL zero.
        if (!_host.SetProperties(0, new Hashtable { [(byte)253] = false, [(byte)245] = 0 }, new Hashtable(), false))
            _log.Warn($"Kumo: could not mark {_state.GameId} closed.");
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
