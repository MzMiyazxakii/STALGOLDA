using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace STALGOLDA.Services;

public sealed class NetworkOptimizer
{
    private const string AddressListUrl = "https://backend.stalcraftx.ru/address_list?login=User";
    private const string FirewallRuleName = "STALGOLDA - Block other STALCRAFT RU nodes";
    private const string GameUdpPorts = "29450-29460";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private sealed record Node(string Name, IPAddress Ip, int Port);
    private sealed record Probe(Node Node, double? Ms, double LossPercent, double JitterMs) { public double Score => Ms.HasValue ? Ms.Value + JitterMs * 1.5 + LossPercent * 2.0 : double.PositiveInfinity; }

    public async Task<NetworkReport> RunAsync(Action<string> log)
    {
        log("Получаю актуальный список RU-серверов STALCRAFT...");
        var nodes = await FetchNodesAsync();
        if (nodes.Count == 0) throw new InvalidOperationException("Список серверов пуст. Блокировка не применялась.");
        log($"Получено узлов: {nodes.Count}. Проверяю задержку до каждого...");
        var probes = await ProbeAllAsync(nodes);
        foreach (var p in probes.OrderBy(x => x.Score)) log(Format(p));
        var best = probes.Where(x => x.Ms.HasValue).OrderBy(x => x.Score).FirstOrDefault();
        if (best is null)
        {
            log("Ни один узел не ответил на ICMP. Выбрать лучший сервер безопасно нельзя.");
            return new NetworkReport { ServerResults = probes.Select(Format).ToList() };
        }

        var game = FindGameProcess();
        if (game.Path is null) log("STALZONE не найдена или путь к EXE недоступен. Сначала запусти игру; блокировка без привязки к EXE запрещена.");
        log($"Лучший узел по совокупности задержки, джиттера и потерь: {best.Node.Name} ({best.Node.Ip}) — {best.Ms:0.0} мс, джиттер {best.JitterMs:0.0} мс, потери {best.LossPercent:0}%.");
        log("ICMP — предварительный рейтинг. Фактический игровой RTT может отличаться.");
        return new NetworkReport
        {
            BestServerName = best.Node.Name, BestServerIp = best.Node.Ip.ToString(),
            BestServerLatencyMs = best.Ms, ServerResults = probes.OrderBy(x => x.Score).Select(Format).ToList(),
            GameExecutablePath = game.Path, BlockedServerCount = nodes.Select(x => x.Ip).Distinct().Count() - 1
        };
    }

    public async Task<bool> ApplyBestServerAsync(NetworkReport report, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(report.BestServerIp) || string.IsNullOrWhiteSpace(report.GameExecutablePath))
        {
            log("Нельзя применить блокировку: нет выбранного узла или пути к EXE игры. Запусти STALCRAFT и повтори поиск.");
            return false;
        }
        var nodes = await FetchNodesAsync();
        var selected = IPAddress.Parse(report.BestServerIp);
        var otherIps = nodes.Select(n => n.Ip).Where(ip => !ip.Equals(selected)).Distinct().ToList();
        if (otherIps.Count == 0) { log("Нет других адресов для блокировки."); return false; }

        var program = report.GameExecutablePath.Replace("'", "''");
        var ips = string.Join(",", otherIps.Select(ip => ip.ToString()));
        var rule = FirewallRuleName.Replace("'", "''");
        var script = "$ErrorActionPreference='Stop'; " +
            $"netsh advfirewall firewall delete rule name='{rule}' | Out-Null; " +
            $"netsh advfirewall firewall add rule name='{rule}' dir=out action=block program='{program}' protocol=UDP remoteip={ips} remoteport={GameUdpPorts} enable=yes profile=any; " +
            "if ($LASTEXITCODE -ne 0) { exit 1 }";
        log($"Оставляю доступ к {report.BestServerName}; блокирую {otherIps.Count} остальных IP только для EXE игры.");
        log("Запрашивается UAC один раз — только для установки правил Windows Firewall.");
        var code = await RunElevatedAsync(script);
        if (code == 1223) { log("UAC отменён. Правила не менялись."); return false; }
        if (code != 0) { log($"Windows Firewall не применил правило (код {code})."); return false; }
        log($"Правило применено: {report.BestServerName} ({selected}) оставлен доступным.");
        log("Переподключись к игровому миру, чтобы клиент заново выбрал доступный узел.");
        return true;
    }

    public async Task<bool> RestoreServerAccessAsync(Action<string> log)
    {
        var rule = FirewallRuleName.Replace("'", "''");
        var code = await RunElevatedAsync($"$ErrorActionPreference='Stop'; netsh advfirewall firewall delete rule name='{rule}'; if ($LASTEXITCODE -ne 0) {{ exit 1 }}");
        if (code == 1223) { log("UAC отменён. Правило не изменено."); return false; }
        if (code != 0) { log($"Не удалось удалить правило (код {code})."); return false; }
        log("Правило STALGOLDA удалено. Все узлы снова доступны.");
        return true;
    }

    private static async Task<List<Node>> FetchNodesAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AddressListUrl);
        request.Headers.UserAgent.ParseAdd("STALGOLDA/1.0");
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        if (!doc.RootElement.TryGetProperty("pools", out var pools) || pools.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Серверный API не вернул pools[].");
        var nodes = new List<Node>();
        foreach (var pool in pools.EnumerateArray())
        {
            var poolName = pool.TryGetProperty("name", out var pn) ? pn.GetString() ?? "" : "";
            if (Regex.IsMatch(poolName, @"(^|[-_])(EU|NA|SEA|NEA)([-_]|$)", RegexOptions.IgnoreCase)) continue;
            if (!pool.TryGetProperty("tunnels", out var tunnels) || tunnels.ValueKind != JsonValueKind.Array) continue;
            foreach (var t in tunnels.EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var n) ? n.GetString() ?? poolName : poolName;
                var address = t.TryGetProperty("address", out var a) ? a.GetString() : null;
                if (string.IsNullOrWhiteSpace(address)) continue;
                var i = address.LastIndexOf(':');
                if (i < 1 || !IPAddress.TryParse(address[..i], out var ip) || !int.TryParse(address[(i + 1)..], out var port)) continue;
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                    nodes.Add(new Node(name, ip, port));
            }
        }
        return nodes.GroupBy(x => x.Ip).Select(g => g.First()).ToList();
    }

    private static async Task<List<Probe>> ProbeAllAsync(List<Node> nodes)
    {
        using var limit = new SemaphoreSlim(12);
        var tasks = nodes.Select(async node =>
        {
            await limit.WaitAsync();
            try
            {
                var times = new List<long>();
                using var ping = new Ping();
                for (var i = 0; i < 10; i++)
                {
                    try { var r = await ping.SendPingAsync(node.Ip, 900); if (r.Status == IPStatus.Success) times.Add(r.RoundtripTime); }
                    catch { }
                    await Task.Delay(60);
                }
                var loss = (10 - times.Count) * 10.0;
                if (times.Count < 2) return new Probe(node, null, loss, 0);
                var ordered = times.OrderBy(x => x).ToList();
                var median = ordered.Count % 2 == 0 ? (ordered[ordered.Count/2-1] + ordered[ordered.Count/2])/2.0 : ordered[ordered.Count/2];
                var jitter = times.Zip(times.Skip(1), (a,b) => Math.Abs(b-a)).DefaultIfEmpty(0).Average();
                return new Probe(node, median, loss, jitter);
            }
            finally { limit.Release(); }
        });
        return (await Task.WhenAll(tasks)).ToList();
    }

    private static (Process? Process, string? Path) FindGameProcess()
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!p.ProcessName.Contains("stalcraft", StringComparison.OrdinalIgnoreCase) &&
                    !p.ProcessName.Contains("stalzone", StringComparison.OrdinalIgnoreCase)) continue;
                return (p, p.MainModule?.FileName);
            }
            catch { }
        }
        return (null, null);
    }

    private static string Format(Probe p) => p.Ms.HasValue
        ? $"{p.Node.Name} ({p.Node.Ip}) — {p.Ms.Value:0.0} мс | джиттер {p.JitterMs:0.0} мс | потери {p.LossPercent:0}%"
        : $"{p.Node.Name} ({p.Node.Ip}) — ICMP не отвечает";

    private static async Task<int> RunElevatedAsync(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            }
        };
        try { p.Start(); await p.WaitForExitAsync(); return p.ExitCode; }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { return 1223; }
    }
}