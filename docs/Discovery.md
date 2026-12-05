# ArcPanel LAN discovery

ArcServer is the first consumer of the metalTools DNS-SD wrapper. It binds the panel TCP listener and advertises `_arcpanel._tcp.local.` with its actual bound port. The panel joins Wi-Fi, browses in a background task, then opens the existing TCP/JSON connection. A failed connection triggers another browse on the next retry. This path does not require DiscoveryHost.

## Installation

| Machine | Requirement |
| --- | --- |
| Windows ArcServer | A matching-architecture Bonjour runtime with its service running and `dnssd.dll` visible to ArcServer |
| Linux ArcServer | Running Avahi daemon and `avahi-utils` on PATH |
| ArcPanel | Arduino ESP32 core 3.x and the existing sketch dependencies |

Run the server and panel on the same multicast-capable LAN. A successful local browse on ArcServer confirms what the server can see. Check from a second LAN machine or the panel to verify announcements reach other devices.

- `ARC_MDNS_INSTANCE` selects a human-readable service instance name. The default is `ArcServer on <machine>`. Use a unique name on a shared LAN.
- `ARC_PANEL_PORT` configures the TCP listener and defaults to `5000`. Set it to `0` for an OS-selected port when your firewall policy permits it.
- `ARC_MDNS_ENABLED=0` disables announcement. The TCP listener and management API remain available.
- In firmware `ARC_SERVER_INSTANCE` selects an instance when several are advertised. The panel reports ambiguity and does not choose arbitrarily.
- Existing `SERVER_IP` entries serve as fallbacks if discovery has no usable match or the provider fails. `ARC_SERVER_FALLBACK_PORT` defaults to `5000`. Leave both out if you want discovery alone.

## Losing and recovering the ArcServer connection

The ESP32 sends a heartbeat every two seconds. It treats the session as
offline on Wi-Fi or TCP loss, a send failure, or 12 seconds without a
heartbeat ACK. The first ACK must arrive within 12 seconds of opening the
session. Only an ACK for a heartbeat from this panel refreshes the timer.

When the session drops, the panel clears queued setpoint changes and shows
the optional `ARC_OFFLINE_SETPOINT_F` from `Secrets.h` as **Fallback**. Choose
a value from 50 to 85 °F for the installation. With the setting omitted,
the display shows `--`. The panel does not send this value to Home Assistant
or drive a relay. Configure any equipment-side fallback in Home Assistant
or the controller responsible for the equipment.

As soon as Wi-Fi is available, the panel begins another DNS-SD browse and
logs discovered instance names and endpoints to serial. Failed attempts
retry after five seconds. Use `ARC_SERVER_INSTANCE` on LANs shared by
multiple installations. Configure any legacy `SERVER_IP` fallback for that
same installation. Recovery requires a new heartbeat ACK and a setpoint
snapshot for the assigned room before controls are enabled. If HA provides
no setpoint for the room, the panel remains read-only.

## Management API for an Arc diagnostics tab

The existing ArcServer management base URL defaults to `http://127.0.0.1:5081`. Arc can call these through `ArcApiClient`.

| Client method | Endpoint | What the result means |
| --- | --- | --- |
| `GetDiscoveryStatusAsync()` | `GET /api/diagnostics/discovery` | Requested instance, service type, actual bound TCP port, announcement startup state, and any provider error |
| `BrowseDiscoveryAsync()` | `GET /api/diagnostics/discovery/browse` | ArcServer's view of discovered Arc endpoints, including instance, host, address, and port. Outcomes are `Found`, `NoMatches`, and `ProviderError`. |
| `BrowseDiscoveryAsync(allTypes: true)` | `GET /api/diagnostics/discovery/browse?allTypes=true` | Service types advertised on the link or a provider error |
| `GetDevicesAsync()` | `GET /api/devices` | Last known IP and last contact from panels that have communicated with ArcServer |

An `Established` status means the provider confirmed the announcement at server startup. The browse call checks what is visible now. Neither confirms the panel received the record. The panel shows `ArcServer not found`, `Multiple ArcServers found`, `mDNS browse failed`, or `ArcServer TCP failed`. Its serial log at 115200 shows provider error names and attempted endpoints. If discovery succeeds but TCP fails, compare the reported port with the ArcServer listener and verify the Windows firewall rule for that listener.

## Test on the LAN

1. Start ArcServer, verify `Established` and its actual listener port, and verify the record from another machine using DNS-SD browsing tools.
2. Upload the sketch with Wi-Fi credentials only. The panel should report `ArcServer online` and receive forecast and news data.
3. Restart ArcServer on another permitted TCP port or IP address. Confirm the panel rediscovers it without reflashing.
4. Suspend ArcServer with an established TCP connection. After the heartbeat timeout, verify the panel shows its fallback, disables setpoint edits, and starts discovery. Resume ArcServer and confirm that the panel loads the server's setpoint without replaying a queued edit.
5. Test with the advertiser unavailable, with two advertised instances, and with a firewall blocking TCP while mDNS remains visible. Compare the panel status with Arc's diagnostics.

The shared .NET and Arduino wrapper sources are mirrored from [metalTools at d1f0de8](https://github.com/batpox/metalTools/tree/d1f0de8c9e9748f339b695958d3bce18bd40a96a) so a normal ArcPanel checkout builds without waiting for an optional package release or installing a separate sketch library. Update the mirrored files from the same upstream revision together. The wrapper is MIT-licensed. See [the upstream license](https://github.com/batpox/metalTools/blob/d1f0de8c9e9748f339b695958d3bce18bd40a96a/LICENSE.txt).
