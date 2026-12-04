using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace STALGOLDA.Services;

public sealed class NetworkOptimizer
{
    private static readonly string[] GameProcessHints = ["stalzone", "stalcraft"];
    private static readonly string[] TunnelHints = ["radmin", "vpn", "wireguard", "openvpn", "wintun", "tap-", "tailscale", "zerotier", "hamachi", "tunnel"];

    public async Task<NetworkReport> RunAsync(Action<string> log)
    {
        log("Поиск доступных сетевых маршрутов и активных туннельных интерфейсов...");
        var adapters = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(a.Address) &&
                            !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .Select(a => new
                {
                    Adapter = n,
                    LocalAddress = a.Address,
                    IsTunnel = TunnelHints.Any(h => (n.Name + " " + n.Description).Contains(h, StringComparison.OrdinalIgnoreCase))
                }))
            .ToList();

        if (adapters.Count == 0)
        {
            log("Нет активных IPv4-интерфейсов.");
            return new NetworkReport();
        }

        var tunnelResults = new List<(double Score, string Label)>();
        foreach (var item in adapters)
        {
            var label = $"{item.Adapter.Name} [{item.LocalAddress}]";
            log($"Проверка {(item.IsTunnel ? "туннеля" : "маршрута")}: {label}");
            var samples = new List<double>();
            foreach (var target in new[] { "1.1.1.1", "8.8.8.8" })
            {
                var values = await PingFromAddressAsync(item.LocalAddress, target, 4);
                if (values.Count == 0)
                {
                    log($"  {target}: нет ICMP-ответа через этот интерфейс.");
                    continue;
                }
                values.Sort();
                var median = values.Count % 2 == 0 ? (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2.0 : values[values.Count / 2];
                samples.Add(median);
                log($"  {target}: медиана {median:0.0} мс.");
            }
            if (samples.Count > 0)
            {
                samples.Sort();
                var score = samples[samples.Count / 2];
                tunnelResults.Add((score, $"{(item.IsTunnel ? "ТУННЕЛЬ" : "ОБЫЧНЫЙ МАРШРУТ")} — {label}: {score:0.0} мс до публичных узлов"));
            }
            else tunnelResults.Add((double.PositiveInfinity, $"{(item.IsTunnel ? "ТУННЕЛЬ" : "МАРШРУТ")} — {label}: недоступен для ICMP-проверки"));
        }

        var ordered = tunnelResults.OrderBy(x => x.Score).Select(x => x.Label).ToList();
        var best = tunnelResults.Where(x => double.IsFinite(x.Score)).OrderBy(x => x.Score).FirstOrDefault();
        if (best.Label is not null)
            log("Лучший измеренный общий маршрут: " + best.Label);
        else
            log("Не удалось измерить маршруты ICMP. Лучший игровой маршрут не определён.");

        var processes = FindGameProcesses(log);
        var udpSockets = await FindGameUdpSocketsAsync(processes, log);
        var tcpEndpoints = await FindGameTcpEndpointsAsync(processes);
        var endpointLabels = new List<string>();
        foreach (var endpoint in tcpEndpoints.Take(8))
        {
            var values = await PingHostAsync(endpoint.Address, 4);
            endpointLabels.Add(values.Count == 0
                ? $"{endpoint.Address}:{endpoint.Port} — ICMP недоступен (TCP endpoint)"
                : $"{endpoint.Address}:{endpoint.Port} — медиана {Median(values):0.0} мс ICMP; это не RTT игрового UDP");
        }

        log("Важно: тесты публичных узлов сравнивают интерфейсы, но не доказывают, что выбран лучший путь именно к серверу STALZONE.");
        log("Для точного выбора игрового туннеля нужен удалённый UDP endpoint игры и доступный relay-узел. STALGOLDA пока не имеет собственной сети relay-серверов.");
        return new NetworkReport
        {
            AdapterName = adapters.FirstOrDefault(x => !x.IsTunnel)?.Adapter.Name ?? adapters[0].Adapter.Name,
            Gateway = adapters.FirstOrDefault(x => !x.IsTunnel)?.Adapter.GetIPProperties().GatewayAddresses.FirstOrDefault()?.Address.ToString(),
            TunnelCandidates = ordered,
            GameEndpoints = endpointLabels,
            GameUdpSockets = udpSockets
        };
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        return values.Count % 2 == 0 ? (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2.0 : values[values.Count / 2];
    }

    private static async Task<List<double>> PingFromAddressAsync(IPAddress source, string target, int count)
    {
        var args = $"-4 -S {source} -n {count} -w 900 {target}";
        return await RunPingProcessAsync(args);
    }

    private static async Task<List<double>> PingHostAsync(string target, int count) =>
        await RunPingProcessAsync($"-4 -n {count} -w 900 {target}");

    private static async Task<List<double>> RunPingProcessAsync(string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "ping.exe", Arguments = arguments, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            }
        };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            var output = await stdout;
            return Regex.Matches(output, @"time[=<]([0-9.]+)\s*ms", RegexOptions.IgnoreCase)
                .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        }
        catch { return []; }
    }

    private static Process[] FindGameProcesses(Action<string> log)
    {
        var found = Process.GetProcesses().Where(p =>
        {
            try { return GameProcessHints.Any(h => p.ProcessName.Contains(h, StringComparison.OrdinalIgnoreCase)); }
            catch { return false; }
        }).ToArray();
        if (found.Length == 0) log("STALZONE не найдена. Запусти игру, чтобы обнаружить её соединения.");
        else log($"Игровой процесс: {string.Join(", ", found.Select(p => $"{p.ProcessName} (PID {p.Id})"))}");
        return found;
    }

    private static async Task<List<string>> FindGameUdpSocketsAsync(Process[] processes, Action<string> log)
    {
        if (processes.Length == 0) return [];
        var ids = string.Join(",", processes.Select(p => p.Id));
        var script = $"$ids=@({ids}); Get-NetUDPEndpoint -ErrorAction SilentlyContinue | Where-Object {{$ids -contains $_.OwningProcess}} | Select-Object LocalAddress,LocalPort,OwningProcess | ConvertTo-Json -Compress";
        var output = await RunPowerShellAsync(script);
        if (string.IsNullOrWhiteSpace(output)) return [];
        try
        {
            using var doc = JsonDocument.Parse(output);
            var rows = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : new[] { doc.RootElement };
            var sockets = rows.Select(e => $"{e.GetProperty("LocalAddress").GetString()}:{e.GetProperty("LocalPort").GetInt32()}").Distinct().ToList();
            log(sockets.Count == 0 ? "UDP-сокеты игры не найдены." : $"Локальные UDP-порты игры: {string.Join(", ", sockets)}");
            return sockets;
        }
        catch { log("Не удалось прочитать локальные UDP-сокеты."); return []; }
    }

    private static async Task<List<(string Address, int Port)>> FindGameTcpEndpointsAsync(Process[] processes)
    {
        if (processes.Length == 0) return [];
        var ids = string.Join(",", processes.Select(p => p.Id));
        var script = $"$ids=@({ids}); Get-NetTCPConnection -ErrorAction SilentlyContinue | Where-Object {{$ids -contains $_.OwningProcess -and $_.State -eq 'Established' -and $_.RemoteAddress -notin @('127.0.0.1','::1')}} | Select-Object -Unique RemoteAddress,RemotePort | ConvertTo-Json -Compress";
        var output = await RunPowerShellAsync(script);
        if (string.IsNullOrWhiteSpace(output)) return [];
        try
        {
            using var doc = JsonDocument.Parse(output);
            var rows = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : new[] { doc.RootElement };
            return rows.Select(e => (e.GetProperty("RemoteAddress").GetString() ?? "", e.GetProperty("RemotePort").GetInt32())).Where(x => IPAddress.TryParse(x.Item1, out _)).Distinct().ToList();
        }
        catch { return []; }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = "powershell.exe", Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var output = await stdout;
            return process.ExitCode == 0 ? output.Trim() : "";
        }
        catch { return ""; }
    }
}