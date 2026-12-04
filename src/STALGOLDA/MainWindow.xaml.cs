using System.Windows;
using STALGOLDA.Services;
namespace STALGOLDA;
public partial class MainWindow : Window
{
    private readonly NetworkOptimizer _optimizer = new();
    public MainWindow() { InitializeComponent(); Log("STALGOLDA запущена. Ожидание команды."); }
    private async void OptimizeButton_Click(object sender, RoutedEventArgs e)
    {
        OptimizeButton.IsEnabled = false; OptimizeButton.Content = "ПРОВЕРКА..."; StatusText.Text = "Выполняется диагностика";
        try
        {
            var report = await _optimizer.RunAsync(line => Dispatcher.Invoke(() => Log(line)));
            AdapterText.Text = report.AdapterName ?? "Не определён";
            GatewayText.Text = report.Gateway ?? "Не обнаружен";
            PingText.Text = report.TunnelCandidates.FirstOrDefault(x => x.Contains("мс")) ?? "Маршруты не измерены";
            GameConnectionText.Text = string.Join("\n", new[] { "МАРШРУТЫ И ТУННЕЛИ:", report.TunnelCandidates.Count == 0 ? "Не найдены." : string.Join("\n", report.TunnelCandidates), "ИГРОВОЕ СОЕДИНЕНИЕ:", report.GameEndpoints.Count == 0 ? "TCP endpoint не найден." : string.Join("\n", report.GameEndpoints), report.GameUdpSockets.Count == 0 ? "Локальные UDP-сокеты не найдены." : "UDP-порты: " + string.Join(", ", report.GameUdpSockets) });
            StatusText.Text = "Маршруты проверены";
            Log("Проверены доступные интерфейсы. Для GearUP-подобного туннеля нужна собственная relay-сеть; публичные ICMP-пробы не равны игровому пингу.");
        }
        catch (Exception ex) { StatusText.Text = "Не удалось завершить"; Log("ОШИБКА: " + ex.Message); }
        finally { OptimizeButton.IsEnabled = true; OptimizeButton.Content = "ОПТИМИЗИРОВАТЬ"; }
    }
    private void Log(string message) { LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}"); LogBox.ScrollToEnd(); }
}
