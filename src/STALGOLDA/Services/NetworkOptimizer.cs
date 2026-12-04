using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace STALGOLDA.Services;

public sealed class NetworkOptimizer
{
    private static readonly string[] GameProcessHints = ["stalzone", "stalcraft"];
    private static readonly string[] VirtualHints = ["radmin", "vpn", "tap-", "wintun", "wireguard", "openvpn", "virtual", "hyper-v", "vmware", "virtualbox", "zerotier", "tailscale", "hamachi", "tunnel"];
    private static readonly string BackupDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "STALGOLDA");
    private static readonly string BackupPath = Path.Combine(BackupDirectory, "network-backup.json");

    public async Task<NetworkReport> RunAsync(Action<string> log)
    {
        log("Поиск физического сетевого интерфейса...");
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211)
            .Select(n => new { Adapter = n, HasGateway = n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)), IsVirtual = VirtualHints.Any(h => (n.Name + " " + n.Description).Contains(h, StringComparison.OrdinalIgnoreCase)) })
            .Where(x => x.HasGateway).ToList();

        var selected = candidates.Where(x => !x.IsVirtual)
            .OrderBy(x => x.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0).FirstOrDefault();
        if (selected is null)
        {
            selected = candidates.OrderBy(x => x.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0).FirstOrDefault();
            if (selected is not null) log("Физический интерфейс не найден: используется VPN/виртуальный интерфейс. Маршрут требует отдельной проверки.");
        }
        if (selected is null) { log("Активный интерфейс с IPv4-шлюзом не найден."); return new NetworkReport(); }

        var adapter = selected.Adapter;
        var gateway = adapter.GetIPProperties().GatewayAddresses.Select(g => g.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        log($"Адаптер: {adapter.Name} ({adapter.Description})");
        log(selected.IsVirtual ? "Выбран виртуальный/туннельный интерфейс." : "Выбран физический Ethernet/Wi-Fi; Radmin VPN и другие виртуальные адаптеры исключены.");
        log($"Скорость интерфейса: {(adapter.Speed > 0 ? $"{adapter.Speed / 1_000_000} Мбит/с" : "неизвестна")}");

        double? gatewayLatency = null;
        if (gateway is not null)
        {
            log($"Проверка локального шлюза {gateway} (12 ICMP-измерений)...");
            gatewayLatency = await MeasureMedianAsync(gateway.ToString(), 12);
            log(gatewayLatency is null ? "Шлюз не отвечает на ICMP; это не доказывает потерю игрового UDP." : $"Медианный ICMP RTT до шлюза: {gatewayLatency:0.0} мс (локальный участок, не игровой пинг).");
        }

        var processes = FindGameProcesses(log);
        var udpSockets = await FindGameUdpSocketsAsync(processes, log);
        var tcpEndpoints = await FindGameTcpEndpointsAsync(processes, log);
        var measured = new List<string>();
        foreach (var endpoint in tcpEndpoints.Take(8))
        {
            var latency = await MeasureMedianAsync(endpoint.Address, 5);
            measured.Add(latency is null ? $"{endpoint.Address}:{endpoint.Port} — ICMP недоступен/ограничен (TCP endpoint)" : $"{endpoint.Address}:{endpoint.Port} — {latency:0.0} мс ICMP (не игровой RTT)");
        }
        var changed = await TryDisableNicSleepAsync(adapter.Name, log);
        return new NetworkReport { AdapterName = adapter.Name, Gateway = gateway?.ToString(), GatewayLatencyMs = gatewayLatency, GameEndpoints = measured, GameUdpSockets = udpSockets, ChangesApplied = changed };
    }

    private static Process[] FindGameProcesses(Action<string> log)
    {
        var found = Process.GetProcesses().Where(p => { try { return GameProcessHints.Any(h => p.ProcessName.Contains(h, StringComparison.OrdinalIgnoreCase)); } catch { return false; } }).ToArray();
        if (found.Length == 0) log("Процесс STALZONE/STALCRAFT не найден. Запусти игру и повтори диагностику.");
        else log($"Найден игровой процесс: {string.Join(", ", found.Select(p => $"{p.ProcessName} (PID {p.Id})"))}");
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
            var sockets = rows.Select(e => $"{e.GetProperty("LocalAddress").GetString()}:{e.GetProperty("LocalPort").GetInt32()} (PID {e.GetProperty("OwningProcess").GetInt32()})").Distinct().ToList();
            log(sockets.Count == 0 ? "UDP-сокеты процесса не обнаружены." : $"Обнаружено UDP-сокетов: {sockets.Count}. Это локальные порты; они сами по себе не раскрывают IP сервера.");
            return sockets;
        }
        catch { log("Не удалось разобрать таблицу UDP-сокетов."); return []; }
    }

    private static async Task<List<(string Address, int Port)>> FindGameTcpEndpointsAsync(Process[] processes, Action<string> log)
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
        catch { log("Не удалось разобрать TCP endpoints."); return []; }
    }

    private static async Task<double?> MeasureMedianAsync(string host, int count)
    {
        var samples = new List<long>();
        using var ping = new Ping();
        for (var i = 0; i < count; i++) { try { var r = await ping.SendPingAsync(host, 900); if (r.Status == IPStatus.Success) samples.Add(r.RoundtripTime); } catch { } await Task.Delay(120); }
        if (samples.Count < Math.Max(2, count / 3)) return null;
        samples.Sort();
        return samples.Count % 2 == 0 ? (samples[samples.Count / 2 - 1] + samples[samples.Count / 2]) / 2.0 : samples[samples.Count / 2];
    }

    public async Task<bool> RestoreAsync(Action<string> log)
    {
        if (!File.Exists(BackupPath)) { log("Сохранённая копия настроек адаптера не найдена."); return false; }
        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(BackupPath));
            var adapter = doc.RootElement.GetProperty("Adapter").GetString() ?? throw new InvalidDataException("Adapter name missing");
            var original = doc.RootElement.GetProperty("AllowComputerToTurnOffDevice").GetString() ?? "Enabled";
            if (original is not ("Enabled" or "Disabled")) throw new InvalidDataException("Invalid saved adapter power state");
            var safeName = adapter.Replace("'", "''");
            var result = await RunPowerShellAsync($"$ErrorActionPreference='Stop'; Set-NetAdapterPowerManagement -Name '{safeName}' -AllowComputerToTurnOffDevice {original} -NoRestart");
            if (result.StartsWith("ERROR:", StringComparison.Ordinal)) { log("Не удалось восстановить настройку: " + result); return false; }
            File.Delete(BackupPath); log($"Исходная настройка адаптера «{adapter}» восстановлена ({original})."); return true;
        }
        catch (Exception ex) { log("Ошибка восстановления: " + ex.Message); return false; }
    }

    private static async Task<bool> TryDisableNicSleepAsync(string adapterName, Action<string> log)
    {
        var safeName = adapterName.Replace("'", "''");
        var state = (await RunPowerShellAsync($"$ErrorActionPreference='Stop'; $p=Get-NetAdapterPowerManagement -Name '{safeName}'; if ($null -eq $p -or $null -eq $p.AllowComputerToTurnOffDevice) {{ 'UNSUPPORTED' }} else {{ $p.AllowComputerToTurnOffDevice.ToString() }}")).Trim();
        if (state.Equals("UNSUPPORTED", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(state)) { log("Драйвер не поддерживает настройку энергосбережения; параметры не изменены."); return false; }
        if (state.Equals("Disabled", StringComparison.OrdinalIgnoreCase)) { log("Разрешение Windows выключать адаптер уже отключено."); return false; }
        if (!state.Equals("Enabled", StringComparison.OrdinalIgnoreCase)) { log($"Неизвестное состояние энергосбережения ({state}); изменение пропущено."); return false; }
        Directory.CreateDirectory(BackupDirectory);
        await File.WriteAllTextAsync(BackupPath, JsonSerializer.Serialize(new { Adapter = adapterName, AllowComputerToTurnOffDevice = state, SavedAt = DateTimeOffset.UtcNow }, new JsonSerializerOptions { WriteIndented = true }));
        var result = await RunPowerShellAsync($"$ErrorActionPreference='Stop'; Set-NetAdapterPowerManagement -Name '{safeName}' -AllowComputerToTurnOffDevice Disabled -NoRestart");
        if (result.StartsWith("ERROR:", StringComparison.Ordinal)) { log("Не удалось изменить энергосбережение: " + result); return false; }
        log("Отключено разрешение Windows выключать адаптер; исходное значение сохранено для отката."); return true;
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = "powershell.exe", Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        try { process.Start(); var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(); var output = await stdout; var error = await stderr; return process.ExitCode == 0 ? output.Trim() : "ERROR: " + error.Trim(); }
        catch (Exception ex) { return "ERROR: " + ex.Message; }
    }
}