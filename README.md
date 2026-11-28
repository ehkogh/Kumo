# Kumo

Kumo is a Photon plugin for a VR social game.

## Build

I currently use my own OpenPhoton implementation for Kumo, however a standard Photon plugin dll should work.

```sh
dotnet build Kumo.slnx
```

The plugin assembly is `Kumo.Plugin.dll` and the factory type is
`Kumo.Plugin.KumoPluginFactory`.

## Configuration

```xml
<Plugin Name="Kumo"
        AssemblyName="Kumo.Plugin.dll"
        Type="Kumo.Plugin.KumoPluginFactory"
        ApiUrl="http://127.0.0.1:8080"
        PhotonApiSecret="change-me"
        MaxRoomAgeHours="24"
        EmptyRoomCloseMinutes="30" />
```

Kumo checks for staff close and kick commands every three seconds. Rooms close automatically
after `MaxRoomAgeHours`, including occupied rooms. Set it to `0` to disable the age limit.
An empty room is also closed after `EmptyRoomCloseMinutes` (default 30); `0` disables that
fallback. OpenPhoton may close empty rooms sooner through its normal room lifecycle.

## World media sync

Kumo relays the 2026 client's Udon network calls (event 18) and unreliable Udon
serialization (event 17). World video players use Udon events to start, seek, and
share playback state. These events are handled in normal operation; `DiscoveryMode`
is not required. Kumo also preserves a relayed event's Photon cache instruction so
clients can replay state to late joiners when they request caching.

## License

Kumo is derived from AGPL-3.0 code and remains licensed under AGPL-3.0.
