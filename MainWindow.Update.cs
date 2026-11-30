using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;

namespace DELTA_mini;

public partial class MainWindow
{
    private async Task OfferAppUpdateAsync()
    {
        if (!AppUpdater.IsPortableInstall)
            return;

        var token = _monitorLifetime.Token;
        try
        {
            var update = await AppUpdater.CheckAsync(token);
            if (update is null || token.IsCancellationRequested)
                return;

            while (_preparingModel || OwnedWindows.OfType<Window>().Any(window => window.IsVisible))
                await Task.Delay(250, token);

            var dialog = new AppUpdateWindow(this, update, token);
            if (dialog.ShowDialog() == true)
                Close();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or
                                   InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            AppendLog($"앱 업데이트 확인 실패 · {ex.Message}");
        }
    }
}
