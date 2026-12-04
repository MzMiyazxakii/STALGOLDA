# STALGOLDA

Windows 10/11 x64 utility for selecting a lower-latency RU STALCRAFT game tunnel and restricting the game to that endpoint.

## Current implementation

- .NET 10 / WPF.
- Retrieves the current RU server/tunnel address list from `backend.stalcraftx.ru/address_list?login=User`.
- Parses pools such as `MSK2` and individual tunnel nodes such as `MSK2-1` through `MSK2-16`.
- Probes each published IPv4 endpoint with 10 ICMP samples.
- Ranks reachable endpoints using median RTT, inter-sample jitter, and packet-loss percentage.
- Detects the running STALCRAFT/STALZONE executable.
- Installs a Windows Firewall outbound UDP block rule for the other listed RU node IPs, scoped to the game's executable and UDP ports 29450-29460. The selected endpoint is excluded from the block list.
- Provides a restore action that removes the STALGOLDA firewall rule.
- The application itself runs asInvoker. Administrator elevation is requested only when installing or removing firewall rules.

## Important limitations

The endpoint list is retrieved from a documented but unofficially described game backend interface. The server address list can change. If the endpoint is unavailable or no node answers ICMP, the application refuses to apply a block rule.

ICMP ranking is a preliminary route-quality estimate, not the actual in-game UDP RTT. Some nodes may block or rate-limit ICMP. The score uses median latency, jitter between successful probes, and packet loss; a final choice should be verified in the live game.

The firewall rule only restricts the game executable's outbound UDP traffic to the listed server IPs and port range. It does not create a GearUP-style relay network or change the ISP route. It selects among the game's published tunnel endpoints and prevents the client from using the other listed endpoints. Reconnect to the game world after applying the rule. Use the restore button to remove the rule.

## Build

```powershell
dotnet publish src/STALGOLDA/STALGOLDA.csproj -c Release -r win-x64 --self-contained true
```
