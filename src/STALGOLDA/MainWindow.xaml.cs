using System.Windows;
using STALGOLDA.Services;

namespace STALGOLDA;

public partial class MainWindow : Window
{
    private readonly NetworkOptimizer _optimizer = new();
    public MainWindow() { InitializeComponent(); Log("STALGOLDA готова. Запусти STALCRAFT перед выбором сервера."); }

    private async void OptimizeButton_Click(object sender, RoutedEventArgs e)
    {
        OptimizeButton.IsEnabled = false;
        OptimizeButton.Content = "СКАНИРОВАНИЕ RU-СЕРВЕРОВ...";
        StatusText.Text = "Проверка серверов";
        try
        {
            var report = await _optimizer.RunAsync(line => Dispatcher.Invoke(() => Log(line)));
            AdapterText.Text = report.BestServerName ?? "Не выбран";
            GatewayText.Text = report.BestServerIp ?? "—";
            PingText.Text = report.BestServerLatencyMs.HasValue ? $"{report.BestServerLatencyMs:0.0} мс" : "—";
            GameConnectionText.Text = string.Join("\n", report.ServerResults);
            if (!string.IsNullOrWhiteSpace(report.BestServerIp) && !string.IsNullOrWhiteSpace(report.GameExecutablePath))
            {
                StatusText.Text = $"Выбран {report.BestServerName}";
                var applied = await _optimizer.ApplyBestServerAsync(report, line => Dispatcher.Invoke(() => Log(line)));
                StatusText.Text = applied ? $"Активен выбор: {report.BestServerName}" : "Сервер найден; блокировка не применена";
            }
            else
            {
                StatusText.Text = "Сервер найден; запусти игру";
                Log("Сервер выбран по задержке, но блокировка не применена: нужен запущенный EXE игры.");
            }
        }
        catch (Exception ex) { StatusText.Text = "Ошибка"; Log("ОШИБКА: " + ex.Message); }
        finally { OptimizeButton.IsEnabled = true; OptimizeButton.Content = "НАЙТИ И ВЫБРАТЬ ЛУЧШИЙ"; }
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _optimizer.RestoreServerAccessAsync(line => Dispatcher.Invoke(() => Log(line)));
            StatusText.Text = "Блокировка снята";
        }
        catch (Exception ex) { Log("ОШИБКА СНЯТИЯ БЛОКИРОВКИ: " + ex.Message); }
    }

    private void Log(string message)
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }
}