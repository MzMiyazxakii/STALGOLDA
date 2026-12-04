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
    private static readonly string BackupDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "STALGOLDA");
    private static readonly string BackupPath = Path.Combine(BackupDirectory, "network-backup.json");

    public async Task<NetworkReport> RunAsync(Action<string> log)
    {
        log("Поиск активного сетевого адаптера...");
        var adapter = FindPrimaryAdapter();
        if (adapter is null)
        {
            log("Не удалось определить активный Ethernet/Wi-Fi адаптер.");
            return new NetworkReport();
        }

        var props = adapter.GetIPProperties();
        var gateway = props.GatewayAddresses
            .Select(x => x.Address)
            .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork && !x.Equals(IPAddress.Any));
        log($"Адаптер: {adapter.Name} ({adapter.NetworkInterfaceType})");
        log($"Скорость интерфейса: {(adapter.Speed > 0 ? $"{adapter.Speed / 1_000_000} Мбит/с" : "неизвестна")}");

        double? gatewayLatency = null;
        if (gateway is not null)
        {
            log($"Проверка шлюза {gateway} (12 измерений)...");
            gatewayLatency = await MeasureMedianAsync(gateway.ToString(), 12);
            log(gatewayLatency is null ? "Шлюз не отвечает на ICMP. Это не обязательно означает потерю игрового трафика." : $"Медианный RTT до шлюза: {gatewayLatency:0.0} мс");
        }
        else log("IPv4-шлюз не найден.");

        var endpoints = await FindGameTcpEndpointsAsync(log);
        if (endpoints.Count == 0)
            log("Активные TCP-соединения STALZONE не обнаружены. UDP remote endpoints штатными .NET API не раскрываются; не подменяем их адресами шлюза.");

        var measured = new List<string>();
        foreach (var endpoint in endpoints.Take(8))
        {
            var latency = await MeasureMedianAsync(endpoint.Address, 5);
            measured.Add(latency is null
                ? $"{endpoint.Address}:{endpoint.Port} — ICMP недоступен"
                : $"{endpoint.Address}:{endpoint.Port} — {latency:0.0} мс (ICMP)");
        }

        var changed = await TryDisableNicSleepAsync(adapter.Name, log);
        return new NetworkReport
        {
            AdapterName = adapter.Name,
            Gateway = gateway?.ToString(),
            GatewayLatencyMs = gatewayLatency,
            GameEndpoints = measured,
            ChangesApplied = changed
        };
    }


    public async Task<bool> RestoreAsync(Action<string> log)
    {
        if (!File.Exists(BackupPath))
        {
            log("Сохранённая копия настроек адаптера не найдена.");
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(BackupPath));
            var adapter = doc.RootElement.GetProperty("Adapter").GetString() ?? throw new InvalidDataException("Adapter name missing");
            var original = doc.RootElement.GetProperty("AllowComputerToTurnOffDevice").GetString() ?? "Enabled";
            if (original is not ("Enabled" or "Disabled")) throw new InvalidDataException("Invalid saved adapter power state");
            var safeName = adapter.Replace("'", "''");
            var script = $"$ErrorActionPreference='Stop'; Set-NetAdapterPowerManagement -Name '{safeName}' -AllowComputerToTurnOffDevice {original} -NoRestart";
            var result = await RunPowerShellAsync(script);
            if (result.StartsWith("ERROR:", StringComparison.Ordinal))
            {
                log("Не удалось восстановить настройку: " + result);
                return false;
            }
            File.Delete(BackupPath);
            log($"Исходная настройка энергосбережения адаптера «{adapter}» восстановлена ({original}).");
            return true;
        }
        catch (Exception ex)
        {
            log("Ошибка восстановления: " + ex.Message);
            return false;
        }
    }

    private static NetworkInterface? FindPrimaryAdapter()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211)
            .Select(n => new { Adapter = n, Gateway = n.GetIPProperties().GatewayAddresses
                .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) })
            .Where(x => x.Gateway)
            .OrderBy(x => x.Adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0)
            .Select(x => x.Adapter)
            .FirstOrDefault();
    }

    private static async Task<double?> MeasureMedianAsync(string host, int count)
    {
        var samples = new List<long>();
        using var ping = new Ping();
        for (var i = 0; i < count; i++)
        {
            try
            {
                var reply = await ping.SendPingAsync(host, 900);
                if (reply.Status == IPStatus.Success) samples.Add(reply.RoundtripTime);
            }
            catch { }
            await Task.Delay(120);
        }
        if (samples.Count < Math.Max(2, count / 3)) return null;
        samples.Sort();
        return samples.Count % 2 == 0
            ? (samples[samples.Count / 2 - 1] + samples[samples.Count / 2]) / 2.0
            : samples[samples.Count / 2];
    }

    private static async Task<List<(string Address, int Port)>> FindGameTcpEndpointsAsync(Action<string> log)
    {
        var processes = Process.GetProcesses()
            .Where(p => GameProcessHints.Any(h => p.ProcessName.Contains(h, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (processes.Length == 0)
        {
            log("Процесс STALZONE/STALCRAFT не найден. Запусти игру перед оптимизацией, чтобы определить игровой endpoint.");
            return [];
        }

        var ids = processes.Select(p => p.Id).ToArray();
        log($"Найден игровой процесс: {string.Join(", ", processes.Select(p => $"{p.ProcessName} (PID {p.Id})"))}");
        var pidList = string.Join(",", ids);
        var script = $"$ids=@({pidList}); Get-NetTCPConnection -ErrorAction SilentlyContinue | Where-Object {{$ids -contains $_.OwningProcess -and $_.State -eq 'Established' -and $_.RemoteAddress -notin @('127.0.0.1','::1')}} | Select-Object -Unique RemoteAddress,RemotePort | ConvertTo-Json -Compress";
        var output = await RunPowerShellAsync(script);
        if (string.IsNullOrWhiteSpace(output)) return [];
        try
        {
            using var doc = JsonDocument.Parse(output);
            var rows = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToArray()
                : new[] { doc.RootElement };
            return rows.Select(e => (e.GetProperty("RemoteAddress").GetString() ?? "", e.GetProperty("RemotePort").GetInt32()))
                .Where(x => IPAddress.TryParse(x.Item1, out _)).Distinct().ToList();
        }
        catch
        {
            log("Не удалось разобрать список TCP endpoints. Продолжаем без него.");
            return [];
        }
    }

    private static async Task<bool> TryDisableNicSleepAsync(string adapterName, Action<string> log)
    {
        var safeName = adapterName.Replace("'", "''");
        var query = $"$ErrorActionPreference='Stop'; $p=Get-NetAdapterPowerManagement -Name '{safeName}'; if ($null -eq $p -or $null -eq $p.AllowComputerToTurnOffDevice) {{ 'UNSUPPORTED' }} else {{ $p.AllowComputerToTurnOffDevice.ToString() }}";
        var state = (await RunPowerShellAsync(query)).Trim();
        if (state.Equals("UNSUPPORTED", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(state))
        {
            log("Адаптер не предоставляет поддерживаемую настройку энергосбережения. Системные параметры не изменены.");
            return false;
        }
        if (state.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            log("Отключение питания адаптера системой уже настроено.");
            return false;
        }
        if (!state.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
        {
            log($"Неизвестное состояние энергосбережения ({state}); пропускаем изменение.");
            return false;
        }

        Directory.CreateDirectory(BackupDirectory);
        var backup = new { Adapter = adapterName, AllowComputerToTurnOffDevice = state, SavedAt = DateTimeOffset.UtcNow };
        await File.WriteAllTextAsync(BackupPath, JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true }));
        var apply = $"$ErrorActionPreference='Stop'; Set-NetAdapterPowerManagement -Name '{safeName}' -AllowComputerToTurnOffDevice Disabled -NoRestart";
        var result = await RunPowerShellAsync(apply);
        if (result.StartsWith("ERROR:", StringComparison.Ordinal))
        {
            log("Не удалось изменить энергосбережение сетевого адаптера: " + result);
            return false;
        }
        log("Отключено разрешение Windows выключать сетевой адаптер для экономии энергии. Исходное значение сохранено для отката.");
        return true;
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        try
        {
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var output = await stdout;
            var error = await stderr;
            return process.ExitCode == 0 ? output.Trim() : "ERROR: " + error.Trim();
        }
        catch (Exception ex) { return "ERROR: " + ex.Message; }
    }
}
