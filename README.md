# STALGOLDA

Windows 10/11 x64 network diagnostics and safe optimization utility for STALZONE.

## Current implementation

- .NET 10 / WPF desktop application.
- Prefers a physical Ethernet/Wi-Fi adapter with an IPv4 gateway and excludes common VPN/tunnel interfaces (including Radmin VPN) from the physical-uplink selection. If no physical interface is available, the fallback is explicitly reported.
- Detects the active IPv4 gateway.
- Measures ICMP median RTT to the local gateway.
- Detects STALZONE/STALCRAFT processes, enumerates their established TCP remote endpoints, and lists UDP local sockets owned by the game process.
- Measures ICMP reachability/RTT for discovered TCP endpoints when the remote host permits ICMP.
- Can disable the Windows setting that allows the OS to power off a supported network adapter. The previous value is saved to `%ProgramData%\\STALGOLDA\\network-backup.json`.
- Requests administrator elevation because changing adapter power management requires it.

## Important networking limitations

A successful ping to a game server is not proof of good hit registration. ICMP may be blocked or rate-limited, and ICMP RTT is not the same as the game's UDP/TCP transport latency. The current build does not inspect encrypted game traffic, does not modify packets, and does not claim to repair server-side hit validation.

The application now enumerates the game's UDP local sockets through Windows networking APIs. This confirms which local ports the game owns, but does not identify the remote UDP server: Windows' UDP endpoint table does not provide a remote address. The app deliberately labels these as local sockets and does not report them as server endpoints. The next required layer is per-process packet capture/ETW correlation to map outbound UDP packets to remote IP:port, followed by sequence-aware or capture-based jitter/loss analysis. ICMP probes alone cannot establish UDP loss or game RTT.

A client cannot move an already established session to another server. Automatic best-server selection will only be enabled where STALZONE exposes a supported server-selection/reconnect mechanism. The application will not inject into the game, bypass anti-cheat, spoof packets, or change undocumented game files.

## Build

Open `STALGOLDA.sln` with Visual Studio 2026 / .NET 10 SDK, or run:

```powershell
dotnet publish src/STALGOLDA/STALGOLDA.csproj -c Release -r win-x64 --self-contained true
```

The application manifest requests administrator elevation. The adapter power-management change is conditional on the adapter exposing the setting and is recorded for rollback.
