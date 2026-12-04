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
            PingText.Text = report.GatewayLatencyMs is null ? "Недоступен" : $"{report.GatewayLatencyMs} мс";
            GameConnectionText.Text = report.GameEndpoints.Count == 0 ? "Активное подключение не найдено. Запусти STALZONE и повтори проверку." : string.Join("\n", report.GameEndpoints);
            StatusText.Text = report.ChangesApplied ? "Оптимизация применена" : "Диагностика завершена";
            Log("Готово. Серверные механизмы регистрации попаданий находятся вне контроля клиента.");
        }
        catch (Exception ex) { StatusText.Text = "Не удалось завершить"; Log("ОШИБКА: " + ex.Message); }
        finally { OptimizeButton.IsEnabled = true; OptimizeButton.Content = "ОПТИМИЗИРОВАТЬ"; }
    }
    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Восстановление настроек";
        await _optimizer.RestoreAsync(line => Dispatcher.Invoke(() => Log(line)));
        StatusText.Text = "Восстановление завершено";
    }
    private void Log(string message) { LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}"); LogBox.ScrollToEnd(); }
}
