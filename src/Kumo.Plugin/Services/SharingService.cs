using System.Collections;
using Kumo.Plugin.Protocol;
using Kumo.Plugin.Runtime;
using Photon.Hive.Plugin;

namespace Kumo.Plugin.Services;

/// <summary>
/// Shared objects (event 74): portals, stickers, props and prints share the outer event code,
/// but each object type has its own action and property layout.
/// <para>
/// The sender leaves out what only the server can vouch for. A receiving 2026 client refuses a
/// sticker Create without keys 9, 11 and 128 ("Required Properties: 1,0,2,11,4,5,9,128,129,130"),
/// none of which the sender includes; VRChat's server adds them after reading the spawn token
/// (131). Kumo adds them here, as worked out from the receiving client's own complaints ("the
/// property type map requires type ...", "from a player that doesn't exist"): 9 a boolean (true),
/// 11 the placing actor number, 128 an int (0). With these, stickers show for everyone (2026-10-19).
/// The token is not checked yet.
/// </para>
/// </summary>
public sealed class SharingService
{
    private const byte KeyAction = 1;
    private const byte KeyType = 0;
    private const byte KeyObjectId = 2;
    private const byte KeyPosition = 4;
    private const byte KeyRotation = 5;
    private const byte KeyRequestedDuration = 6;
    /// <summary>A boolean (the client's type map says so); most likely "the server checked the token".</summary>
    private const byte KeyVerified = 9;
    /// <summary>An Int32: the placing player's actor number. With anything else the receiver says "Received a StickerEvent from a player that doesn't exist".</summary>
    private const byte KeyOwnerActor = 11;

    /// <summary>An Int32 (type map); meaning unknown, 0 works.</summary>
    private const byte KeyStickerInt = 128;

    /// <summary>A portal's instance short name (from GET /instances/{location}/shortName); only portals carry it.</summary>
    private const byte KeyPortalShortName = 132;
    private const byte KeyPortalMarker = 128;
    private const byte KeyPortalStatic = 129;
    private const byte KeyPortalByte130 = 130;
    private const byte KeyPortalDuration = 131;
    private const byte KeyPortalSpawnId = 135;
    private const byte PropType = 11;
    /// <summary>Prop Create keys: 128 the prop id and 132 the inventory id (from the placer); 131 and 133 the records (from the server).</summary>
    private const byte KeyPropId = 128;
    private const byte KeyPropRecord = 131;
    private const byte KeyPropInventoryId = 132;
    private const byte KeyPropItemRecord = 133;
    private const byte KeyPropAttributes = 136;
    private const byte KeyPropDestroyFlag = 10;
    private const byte CreateStaticPortal = 129;
    /// <summary>A print's placing action (its "Unique"): the print id in 128, no object id from the placer.</summary>
    private const byte PrintPlace = 128;
    /// <summary>Object type 4 (key 0): a print.</summary>
    private const byte PrintType = 4;
    /// <summary>A print's position update after it is moved: {2, 0: 4, 1: 2, 4, 5}.</summary>
    private const byte Update = 2;
    /// <summary>Object type 7 (key 0): a pedestal shared from a group or event. Key 6 its lifetime in seconds, 0 until its owner leaves.</summary>
    private const byte PedestalType = 7;
    /// <summary>Object type 8 (key 0): a sticker.</summary>
    private const byte StickerType = 8;
    /// <summary>
    /// How many stickers each player keeps placed; placing one more takes down their oldest. VRChat's
    /// server does this (no client removes its own); with nothing doing it here, they piled up.
    /// </summary>
    public const int DefaultMaxStickersPerPlayer = 5;

    /// <summary>Stickers each player may have placed; staff can change it per room (0: stickers off).</summary>
    public int MaxStickersPerPlayer { get; private set; } = DefaultMaxStickersPerPlayer;
    private const byte Destroy = 1;

    private readonly IPluginHost _host;
    private readonly IPluginLogger _log;
    private readonly RoomState _state;
    private readonly Api.IKumoApiClient _api;
    private readonly Dictionary<string, object> _portalTimers = new(StringComparer.Ordinal);
    /// <summary>Prints placed in this room: print id -> the object id Kumo gave it and its placer.</summary>
    private readonly Dictionary<string, (string ObjectId, int Placer)> _prints = new(StringComparer.Ordinal);
    /// <summary>Print object ids already taken down: the deleter's client repeats its Destroy until one comes back.</summary>
    private readonly HashSet<string> _removedPrints = new(StringComparer.Ordinal);
    /// <summary>Each player's placed stickers, oldest first.</summary>
    private readonly Dictionary<int, LinkedList<string>> _stickers = new();
    /// <summary>Placed pedestals: object id -> owner and, for a timed one, its timer.</summary>
    private readonly Dictionary<string, (int Owner, object? Timer)> _pedestals = new(StringComparer.Ordinal);
    // Everything placed here that is still up, by object id: stickers, pedestals, props and prints,
    // with who placed it (the user stays known after they leave), for staff's "clear items".
    private readonly Dictionary<string, (byte Type, int Actor, string UserId)> _placed = new(StringComparer.Ordinal);
    private readonly object _portalTimersLock = new();
    private bool _stopped;

    public SharingService(IPluginHost host, IPluginLogger log, RoomState state, Api.IKumoApiClient api)
    {
        _host = host;
        _log = log;
        _state = state;
        _api = api;
    }

    /// <summary>Fills in what the server adds to a shared-object event. False: don't relay it.</summary>
    public bool Prepare(IRaiseEventCallInfo info)
    {
        if (info.Request.Data is not IDictionary data) return true;
        // Every shared-object event with its values (type in key 0, action in key 1), as the client
        // sent it: how stickers, pedestals and the rest are encoded is read from these.
        _log.Info($"Kumo: ev74 from actor {info.ActorNr} (type {data[KeyType]}, action {data[KeyAction]}): {Describe(data)}");
        // A print's position update is for the server: the print manager's receive table has no
        // entry for action 2, so every receiver logged "Required property for event type Update
        // was not present in the required properties map" (2026.4.2-1953: sent by the placed print
        // o98362c::o22e7ab 0x2764f50, rejected by the dispatcher 0x17af140). Not relayed.
        if (IsAction(data[KeyType], PrintType) && IsAction(data[KeyAction], Update)) return false;
        // Deleting a placed print, the client sends {0: 4, 1: 1, 2: object id} and repeats it (four
        // times in two seconds) until the server's Destroy comes back: no client takes a print down
        // on its own, the deleter included. Relayed as the client asks, it never reached the
        // deleter, so the print stayed for them (2026-11-30). The server's Destroy goes to all,
        // once per print.
        if (IsAction(data[KeyType], PrintType) && IsAction(data[KeyAction], Destroy))
        {
            if (data[KeyObjectId] is string { Length: > 0 } removedId && _removedPrints.Add(removedId))
            {
                foreach (var placed in _prints.Where(p => p.Value.ObjectId == removedId).Select(p => p.Key).ToList())
                    _prints.Remove(placed);
                Forget(removedId);
                SendPrintDestroy(removedId, info.ActorNr);
                _log.Info($"Kumo: print object {removedId} removed by actor {info.ActorNr}; sent Destroy to all.");
            }
            return false;
        }
        // Every shared-object event carries the sender's actor number in key 11, stamped by the
        // server; the client's dispatcher (2026.4.1p1 0x12e8ac0) reads it before the action and
        // silently drops the event without it. Kumo added it to Creates only, so a placed prop's
        // follow-up (action 129: its view ids) never reached its handler, and the prop, which
        // stays switched off until that arrives, never appeared (2026-11-14).
        if (!data.Contains(KeyOwnerActor)) data[KeyOwnerActor] = info.ActorNr;
        // A prop Destroy ({0: 11, 1: 1, 2: object id} from the client) also needs key 10, a Byte the
        // handler (0x12e97d0) passes to the destroy callback as a flag; without it every receiver
        // logged "ReceiveSharingEvent invoked with bad property list for event of type Destroy"
        // and Remove did nothing. 0 is taken as the ordinary case (2026-11-14).
        if (IsAction(data[KeyType], PropType) && IsAction(data[KeyAction], Destroy) && !data.Contains(KeyPropDestroyFlag))
            data[KeyPropDestroyFlag] = (byte)0;
        // A placed print is action 128 (the print manager's "Unique"), not 0, so the Create path
        // below never gave it the server's object id. The receiver requires 12 keys for it,
        // "1,0,2,11,4,5,128,129,130,131,132,133", and the placer sends all but 2 (11 being added
        // above); without it every receiver, the placer included, logged "ReceivePrintEvent invoked
        // with bad property list for event of type Unique" and no print appeared (2026-11-30). Key
        // 128 carries the print id; each receiver then fetches the print itself (ApiPrint.GetPrint).
        // (2026.4.2-1953: print manager o40e334, required-key table built in its .cctor 0x17b6180,
        // handler 0x17b3270 reads 2, 4, 5, 132, 133, 131, then 0x17b7120 reads 128.)
        if (IsAction(data[KeyAction], PrintPlace) && data[KeyObjectId] is null or "")
        {
            data[KeyObjectId] = Guid.NewGuid().ToString();
            _log.Info($"Kumo: print placed by actor {info.ActorNr} (print {data[(byte)128]}), object id {data[KeyObjectId]}.");
            if (data[(byte)128] is string { Length: > 0 } printId && data[KeyObjectId] is string objectId)
            {
                _prints[printId] = (objectId, info.ActorNr);
                Track(PrintType, objectId, info.ActorNr);
            }
        }
        if (IsAction(data[KeyType], 0) && IsAction(data[KeyAction], Destroy))
        {
            if (data[KeyPortalMarker] is string { Length: > 0 } destroyedId)
                CancelPortalTimer(destroyedId);
            return true;
        }
        if ((IsAction(data[KeyType], StickerType) || IsAction(data[KeyType], PedestalType)) && IsAction(data[KeyAction], Destroy)
            && data[KeyObjectId] is string { Length: > 0 } goneId)
            Forget(goneId);

        if (MaxStickersPerPlayer == 0 && IsAction(data[KeyType], StickerType) && IsAction(data[KeyAction], 0))
        {
            _log.Info($"Kumo: sticker from actor {info.ActorNr} not placed: stickers are off in this room.");
            return false;
        }
        // A prop taken down by its owner.
        if (IsAction(data[KeyType], PropType) && IsAction(data[KeyAction], Destroy) && data[KeyObjectId] is string { Length: > 0 } propGone)
            Forget(propGone);

        var staticPortalRequest = IsAction(data[KeyAction], CreateStaticPortal) && data.Contains(KeyPortalShortName);
        if (!staticPortalRequest && !IsAction(data[KeyAction], 0)) return true;

        if (staticPortalRequest)
        {
            // The client sends action 129 with only the marker and destination strings. Its
            // receive handler recognizes actions 0..3; action 0 with flag 129=1 selects the
            // registered static marker instead of decoding coordinates (2026.4 client RVAs
            // 0x178BFC0, 0x160B520, 0x160BAB0).
            if (data[KeyPortalMarker] is not string { Length: > 0 } marker) return true;
            data[KeyAction] = (byte)0;
            data[KeyPortalStatic] = (byte)1;
            if (!data.Contains(KeyPosition)) data[KeyPosition] = new byte[12];
            if (!data.Contains(KeyRotation)) data[KeyRotation] = new byte[12];
            if (!data.Contains(KeyPortalByte130)) data[KeyPortalByte130] = (byte)0;
            if (!data.Contains(KeyPortalDuration)) data[KeyPortalDuration] = GetPortalDuration(data);
            if (!data.Contains(KeyPortalSpawnId)) data[KeyPortalSpawnId] = marker;
        }

        if (data[KeyObjectId] is null or "") data[KeyObjectId] = Guid.NewGuid().ToString();
        if (!data.Contains(KeyOwnerActor)) data[KeyOwnerActor] = info.ActorNr;
        if (IsAction(data[KeyType], 0) && data.Contains(KeyPortalShortName))
        {
            // A dynamic Create supplies coordinates but omits key 128. The receiver requires
            // a nonempty string for its portal identity before it can create the object.
            // Static portal requests already supply their registered marker string there.
            if (!data.Contains(KeyPortalMarker) || data[KeyPortalMarker] is not string { Length: > 0 })
                data[KeyPortalMarker] = Guid.NewGuid().ToString("N");
            if (!data.Contains(KeyPortalStatic)) data[KeyPortalStatic] = (byte)0;
            if (!data.Contains(KeyPortalByte130)) data[KeyPortalByte130] = (byte)0;
            var duration = data[KeyPortalDuration] is byte { } suppliedDuration && suppliedDuration > 0
                ? suppliedDuration
                : GetPortalDuration(data);
            data[KeyPortalDuration] = duration;
            if (data[KeyPortalMarker] is string { Length: > 0 } portalId)
                SchedulePortalExpiry(portalId, duration, info.ActorNr);
        }
        else
        {
            if (!data.Contains(KeyVerified)) data[KeyVerified] = true;
            if (IsAction(data[KeyType], PropType))
                AddPropRecords(info, data);
            else if (!data.Contains(KeyStickerInt)) data[KeyStickerInt] = 0;

            if (data[KeyObjectId] is string { Length: > 0 } placedId)
            {
                if (IsAction(data[KeyType], StickerType))
                {
                    Track(StickerType, placedId, info.ActorNr);
                    KeepNewestStickers(info.ActorNr, placedId);
                }
                else if (IsAction(data[KeyType], PedestalType))
                {
                    Track(PedestalType, placedId, info.ActorNr);
                    TrackPedestal(info.ActorNr, placedId, data[KeyRequestedDuration]);
                }
                else if (IsAction(data[KeyType], PropType)) Track(PropType, placedId, info.ActorNr);
            }
        }

        // The placer gets the server's version back too, as the confirmation: a portal stays at
        // "Loading" until it arrives and removes itself after about three seconds without it
        // (2026-11-12). Relayed to others only, as Photon does by default, it never came.
        info.Request.ReceiverGroup = ReciverGroup.All;
        info.Request.Actors = null!;

        _log.Info($"Kumo: shared object create from actor {info.ActorNr} (object id {data[KeyObjectId]}, key 130 = {data[(byte)130]}), sent to all: " +
                  string.Join(", ", data.Keys.Cast<object>().Select(k => $"{k}={data[k]?.GetType().Name}")));
        return true;
    }

    /// <summary>
    /// Takes a placed print down for everyone: the print manager's Destroy (ev 74 {0: 4, 1: 1,
    /// 2: object id, 11: actor}), which only the server sends; no client raises one (2026.4.2-1953:
    /// Destroy handler 0x17ac8f0 finds the print by key 2). VRCat asks for it when the print is
    /// deleted (instance command "removePrint"). False when the print isn't placed here.
    /// </summary>
    public bool RemovePrint(string printId)
    {
        if (!_prints.TryGetValue(printId, out var placed)) return false;
        _prints.Remove(printId);
        Forget(placed.ObjectId);
        if (!_removedPrints.Add(placed.ObjectId)) return true;
        // Key 11 must name a player in the room: the placer if still here.
        var actor = _state.Actors.ContainsKey(placed.Placer) ? placed.Placer
            : _state.Actors.Keys.DefaultIfEmpty(0).Min();
        SendPrintDestroy(placed.ObjectId, actor);
        _log.Info($"Kumo: print {printId} removed (object id {placed.ObjectId}); sent Destroy to all.");
        return true;
    }

    /// <summary>
    /// The print Destroy, to everyone. Its four required keys are taken to be 0, 1, 2 and 11 (the
    /// table's contents aren't readable); 10 goes too, as a prop's Destroy needs it, since keys
    /// beyond the required ones are ignored (a placed print carries several).
    /// </summary>
    private void SendPrintDestroy(string objectId, int actor) =>
        _host.BroadcastEvent(
            ReciverGroup.All, actor, 0, EventCodes.ItemSpawn,
            PhotonPayload.Wrap(actor, new Dictionary<byte, object>
            {
                [KeyType] = PrintType,
                [KeyAction] = Destroy,
                [KeyObjectId] = objectId,
                [KeyOwnerActor] = actor,
                [KeyPropDestroyFlag] = (byte)0,
            }),
            CacheOperations.DoNotCache);

    /// <summary>Keys with short values, for the print diagnostics.</summary>
    private static string Describe(IDictionary data) => string.Join(", ", data.Keys.Cast<object>().Select(k => k + "=" + (data[k] switch
    {
        byte[] bytes => BitConverter.ToString(bytes, 0, Math.Min(bytes.Length, 16)) + (bytes.Length > 16 ? "..." : ""),
        // View ids (a prop's action 129, key 136) and the like: the values, not the type name.
        int[] ints => "[" + string.Join(",", ints.Take(32)) + (ints.Length > 32 ? ",..." : "") + "]",
        object[] items => "[" + string.Join(",", items.Take(32).Select(i => i?.ToString() ?? "null")) + (items.Length > 32 ? ",..." : "") + "]",
        string text => "\"" + (text.Length > 48 ? text.Substring(0, 48) + "..." : text) + "\"",
        null => "null",
        var value => $"{value} ({value.GetType().Name})",
    })));

    /// <summary>
    /// A prop Create carries the records to build it from, which VRChat's server adds after reading
    /// the spawn token: key 131 the prop (ApiProp, as /props/{id}) and key 133 the placer's
    /// inventory item (ApiInventoryItem, for the id in 132). The receiver reads both as
    /// <c>Dictionary&lt;string, object&gt;</c> and parses them with the models'
    /// SetApiFieldsFromJson; it never fetches the prop itself. Without 131 every receiver, the
    /// placer included, logged "[VRCItems] Did not receive a prop model for prop_…" and the prop
    /// stayed a placement ghost; without 133, "Did not receive an inventory item for …".
    /// (2026.4.1p1 receive handler 0x12e67c0: keys 0x83 and 0x85 read with the typed getter, then
    /// SetApiFieldsFromJson; error literals of 33 and 38 characters. 2026-11-14.)
    /// </summary>
    private void AddPropRecords(IRaiseEventCallInfo info, IDictionary data)
    {
        // Key 136: the prop's custom attribute values (Int32[], written in order into the
        // VRCPropDescriptor's attributes, e.g. a trim colour). The handler reads it with the plain
        // indexer, so without it the whole Create threw KeyNotFoundException '136'; null or empty
        // keeps the prefab's defaults (instance 0x131bd80 skips the loop). TODO: the item's
        // userAttributes.
        if (!data.Contains(KeyPropAttributes)) data[KeyPropAttributes] = Array.Empty<int>();

        var propId = data[KeyPropId] as string;
        var inventoryId = data[KeyPropInventoryId] as string ?? "";
        if (propId is not { Length: > 0 } || !_state.Actors.TryGetValue(info.ActorNr, out var actor))
        {
            _log.Warn($"Kumo: prop create from actor {info.ActorNr} without a prop id or player; sent as is.");
            return;
        }

        try
        {
            var (prop, item) = _api.GetPropSpawn(actor.UserId, propId, inventoryId);
            if (prop is not null) data[KeyPropRecord] = prop;
            if (item is not null) data[KeyPropItemRecord] = item;
            if (prop is null || item is null)
                _log.Warn($"Kumo: prop {propId} / item {inventoryId} for {actor.UserId}: " +
                          $"prop record {(prop is null ? "missing" : "ok")}, item record {(item is null ? "missing" : "ok")}.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Kumo: prop records for {propId} unavailable: {ex.Message}");
        }
    }

    public void Stop()
    {
        lock (_portalTimersLock)
        {
            _stopped = true;
            foreach (var timer in _portalTimers.Values)
                _host.StopTimer(timer);
            _portalTimers.Clear();
            foreach (var placed in _pedestals.Values)
                if (placed.Timer is not null) _host.StopTimer(placed.Timer);
            _pedestals.Clear();
        }
    }

    /// <summary>
    /// A player left: their "until I leave" pedestals go (VRChat's option says so), and their
    /// timed ones with them; their stickers stay but are no longer counted against anyone.
    /// </summary>
    public void OnLeave(int actor)
    {
        List<string> owned;
        lock (_portalTimersLock)
        {
            _stickers.Remove(actor);
            owned = _pedestals.Where(p => p.Value.Owner == actor).Select(p => p.Key).ToList();
        }
        foreach (var id in owned)
        {
            Forget(id);
            SendObjectDestroy(PedestalType, id, actor);
            _log.Info($"Kumo: pedestal {id} removed, its owner (actor {actor}) left.");
        }
    }

    /// <summary>Counts a new sticker; past the cap, takes down that player's oldest.</summary>
    private void KeepNewestStickers(int actor, string objectId)
    {
        string? oldest = null;
        lock (_portalTimersLock)
        {
            if (!_stickers.TryGetValue(actor, out var mine)) _stickers[actor] = mine = new LinkedList<string>();
            mine.AddLast(objectId);
            if (mine.Count > MaxStickersPerPlayer)
            {
                oldest = mine.First!.Value;
                mine.RemoveFirst();
            }
        }
        if (oldest is null) return;
        Forget(oldest);
        SendObjectDestroy(StickerType, oldest, actor);
        _log.Info($"Kumo: actor {actor} has more than {MaxStickersPerPlayer} stickers; removed their oldest ({oldest}).");
    }

    /// <summary>
    /// A pedestal: key 6 is its lifetime in seconds (90 for the 90-second option, seen live
    /// 2026-11-30), 0 for one that stays until its owner leaves. Clients only count down; the
    /// server takes it down, as with portals.
    /// </summary>
    private void TrackPedestal(int owner, string objectId, object? requested)
    {
        var seconds = requested switch { int i => i, short s => s, byte b => b, long l => (int)Math.Min(l, int.MaxValue), _ => 0 };
        lock (_portalTimersLock)
        {
            if (_stopped) return;
            object? timer = null;
            if (seconds > 0)
            {
                timer = _host.CreateOneTimeTimer(() =>
                {
                    lock (_portalTimersLock)
                    {
                        if (_stopped || !_pedestals.TryGetValue(objectId, out var placed) || !ReferenceEquals(placed.Timer, timer)) return;
                        _pedestals.Remove(objectId);
                        _placed.Remove(objectId);
                    }
                    SendObjectDestroy(PedestalType, objectId, owner);
                    _log.Info($"Kumo: pedestal {objectId} expired after {seconds} s.");
                }, seconds * 1000);
            }
            _pedestals[objectId] = (owner, timer);
        }
        _log.Info($"Kumo: pedestal {objectId} placed by actor {owner}, " + (seconds > 0 ? $"{seconds} s" : "until they leave") + ".");
    }

    /// <summary>Stops tracking an object that is gone (taken down by its owner, or by us).</summary>
    private void Forget(string objectId)
    {
        lock (_portalTimersLock)
        {
            if (_pedestals.TryGetValue(objectId, out var placed))
            {
                _pedestals.Remove(objectId);
                if (placed.Timer is not null) _host.StopTimer(placed.Timer);
            }
            foreach (var list in _stickers.Values) list.Remove(objectId);
            _placed.Remove(objectId);
        }
    }

    private void Track(byte type, string objectId, int actor)
    {
        var userId = _state.Actors.TryGetValue(actor, out var placer) ? placer.UserId : string.Empty;
        lock (_portalTimersLock) _placed[objectId] = (type, actor, userId);
    }

    /// <summary>
    /// Staff changed the room's sticker cap: from now on a player keeps at most this many, and any
    /// over it lose their oldest now. 0 takes every sticker down and stops new ones.
    /// </summary>
    public void SetMaxStickers(int max)
    {
        MaxStickersPerPlayer = Math.Max(0, max);
        var excess = new List<(string ObjectId, int Actor)>();
        lock (_portalTimersLock)
        {
            foreach (var pair in _stickers)
                while (pair.Value.Count > MaxStickersPerPlayer)
                {
                    excess.Add((pair.Value.First!.Value, pair.Key));
                    pair.Value.RemoveFirst();
                }
            // Stickers whose placer left are no longer in _stickers; with stickers off they go too.
            if (MaxStickersPerPlayer == 0)
                foreach (var placed in _placed.Where(p => p.Value.Type == StickerType && excess.All(e => e.ObjectId != p.Key)))
                    excess.Add((placed.Key, placed.Value.Actor));
        }
        foreach (var (objectId, actor) in excess)
        {
            Forget(objectId);
            SendObjectDestroy(StickerType, objectId, actor);
        }
        _log.Info($"Kumo: sticker cap set to {MaxStickersPerPlayer}; took down {excess.Count}.");
    }

    /// <summary>
    /// Staff's "clear items": takes down every sticker, pedestal, prop and print placed here, or
    /// with <paramref name="userId"/> only that player's (who may have left). How many went.
    /// </summary>
    public int ClearItems(string? userId)
    {
        List<KeyValuePair<string, (byte Type, int Actor, string UserId)>> gone;
        lock (_portalTimersLock)
            gone = _placed.Where(p => userId is null || p.Value.UserId == userId).ToList();
        foreach (var item in gone)
        {
            var (type, actor, _) = item.Value;
            Forget(item.Key);
            if (type == PrintType)
            {
                foreach (var print in _prints.Where(p => p.Value.ObjectId == item.Key).Select(p => p.Key).ToList())
                    _prints.Remove(print);
                if (_removedPrints.Add(item.Key)) SendPrintDestroy(item.Key, actor);
            }
            else SendObjectDestroy(type, item.Key, actor);
        }
        _log.Info($"Kumo: cleared {gone.Count} placed item(s)" + (userId is null ? "" : $" of {userId}") + ".");
        return gone.Count;
    }

    /// <summary>
    /// Takes a sticker or pedestal down for everyone: ev 74 {0: type, 1: 1 (Destroy), 2: object id,
    /// 11: actor}, the layout that works for prints. Key 11 must name a player still in the room.
    /// </summary>
    private void SendObjectDestroy(byte type, string objectId, int actor)
    {
        if (!_state.Actors.ContainsKey(actor)) actor = _state.Actors.Keys.DefaultIfEmpty(0).Min();
        var destroy = new Dictionary<byte, object>
        {
            [KeyType] = type,
            [KeyAction] = Destroy,
            [KeyObjectId] = objectId,
            [KeyOwnerActor] = actor,
        };
        if (type == PropType) destroy[KeyPropDestroyFlag] = (byte)0;
        _host.BroadcastEvent(ReciverGroup.All, actor, 0, EventCodes.ItemSpawn, PhotonPayload.Wrap(actor, destroy),
            CacheOperations.DoNotCache);
    }

    private void CancelPortalTimer(string portalId)
    {
        lock (_portalTimersLock)
        {
            if (_portalTimers.TryGetValue(portalId, out var timer))
            {
                _portalTimers.Remove(portalId);
                _host.StopTimer(timer);
            }
        }
    }

    private void SchedulePortalExpiry(string portalId, byte durationSeconds, int ownerActor)
    {
        lock (_portalTimersLock)
        {
            if (_stopped) return;
            if (_portalTimers.TryGetValue(portalId, out var oldTimer))
            {
                _portalTimers.Remove(portalId);
                _host.StopTimer(oldTimer);
            }

            object? timer = null;
            timer = _host.CreateOneTimeTimer(() =>
            {
                lock (_portalTimersLock)
                {
                    if (_stopped || !_portalTimers.TryGetValue(portalId, out var current) ||
                        !ReferenceEquals(current, timer)) return;
                    _portalTimers.Remove(portalId);
                    _host.StopTimer(current);
                }

                // The client's countdown only updates its text. It waits for this event 74
                // Destroy action to remove the portal identified by key 128.
                _host.BroadcastEvent(
                    ReciverGroup.All, ownerActor, 0, EventCodes.ItemSpawn,
                    PhotonPayload.Wrap(ownerActor, new Dictionary<byte, object>
                    {
                        [KeyType] = (byte)0,
                        [KeyAction] = Destroy,
                        [KeyPortalMarker] = portalId,
                    }),
                    CacheOperations.DoNotCache);
                _log.Info($"Kumo: portal expired after {durationSeconds}s; sent Destroy to all.");
            }, durationSeconds * 1000);
            _portalTimers[portalId] = timer;
        }
    }

    private static bool IsAction(object? action, byte expected) => action switch
    {
        byte b => b == expected,
        int i => i == expected,
        short s => s == expected,
        _ => false,
    };

    private static byte GetPortalDuration(IDictionary data)
    {
        var requested = data.Contains(KeyRequestedDuration) ? data[KeyRequestedDuration] : null;
        var seconds = requested switch
        {
            byte b => b,
            short s => s,
            int i => i,
            _ => 30,
        };
        return (byte)Math.Min(255, Math.Max(1, seconds));
    }
}
