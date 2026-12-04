# STALGOLDA

Windows 10/11 x64 network diagnostics and safe optimization utility for STALZONE.

## Current implementation

- .NET 10 / WPF desktop application.
- Detects the active IPv4 default-route adapter and gateway.
- Measures ICMP median RTT to the local gateway.
- Detects STALZONE/STALCRAFT processes and enumerates their established TCP remote endpoints.
- Measures ICMP reachability/RTT for discovered TCP endpoints when the remote host permits ICMP.
- Can disable the Windows setting that allows the OS to power off a supported network adapter. The previous value is saved to `%ProgramData%\\STALGOLDA\\network-backup.json`.
- Requests administrator elevation because changing adapter power management requires it.

## Important networking limitations

A successful ping to a game server is not proof of good hit registration. ICMP may be blocked or rate-limited, and ICMP RTT is not the same as the game's UDP/TCP transport latency. The current build does not inspect encrypted game traffic, does not modify packets, and does not claim to repair server-side hit validation.

The current endpoint discovery uses Windows' established TCP connection table. Windows' standard managed APIs do not expose remote UDP endpoints per process; a local UDP port is not enough to identify a remote game server. UDP endpoint discovery and reliable loss/jitter measurement require a dedicated capture/ETW implementation and are not falsely represented as complete here.

A client cannot move an already established session to another server. Automatic best-server selection will only be enabled where STALZONE exposes a supported server-selection/reconnect mechanism. The application will not inject into the game, bypass anti-cheat, spoof packets, or change undocumented game files.

## Build

Open `STALGOLDA.sln` with Visual Studio 2026 / .NET 10 SDK, or run:

```powershell
dotnet publish src/STALGOLDA/STALGOLDA.csproj -c Release -r win-x64 --self-contained true
```

The application manifest requests administrator elevation. The adapter power-management change is conditional on the adapter exposing the setting and is recorded for rollback.
