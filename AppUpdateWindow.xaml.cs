using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;

namespace DELTA_mini;

public partial class AppUpdateWindow : Window
{
    private readonly AppRelease _release;
    private readonly CancellationToken _ownerToken;
    private CancellationTokenSource? _work;

    internal AppUpdateWindow(Window owner, AppRelease release, CancellationToken ownerToken)
    {
        InitializeComponent();
        Owner = owner;
        _release = release;
        _ownerToken = ownerToken;
        VersionText.Text = $"v{AppUpdater.CurrentVersion.ToString(3)} → v{release.Version} · {release.Archive.Size / 1e9:0.00} GB";
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_work is not null)
            return;
        using var work = _work = CancellationTokenSource.CreateLinkedTokenSource(_ownerToken);
        InstallButton.IsEnabled = false;
        LaterButton.Content = "취소";
        DownloadProgress.Value = 0;
        DownloadProgress.IsIndeterminate = false;
        DownloadProgress.Visibility = Visibility.Visible;
        StatusText.Text = "업데이트 다운로드 준비 중…";

        bool? result = null;
        try
        {
            var progress = new Progress<ModelDownloadProgress>(update =>
            {
                if (!ReferenceEquals(_work, work) || work.IsCancellationRequested)
                    return;
                DownloadProgress.Value = update.Bytes * 100d / update.Asset.Size;
                DownloadProgress.IsIndeterminate = update.State != ModelDownloadState.Downloading;
                StatusText.Text = update.State switch
                {
                    ModelDownloadState.Downloading => $"다운로드 중 · {update.Bytes / 1e6:N0} / {update.Asset.Size / 1e6:N0} MB",
                    ModelDownloadState.Verifying => "업데이트 파일의 SHA-256을 확인하는 중…",
                    _ => "업데이트 파일을 푸는 중…"
                };
            });
            string job = await AppUpdater.StageAsync(_release, progress, work.Token);
            work.Token.ThrowIfCancellationRequested();
            AppUpdater.LaunchInstaller(job);
            result = true;
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            result = false;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or
                                   InvalidDataException or BadImageFormatException or Win32Exception)
        {
            if (work.IsCancellationRequested)
                result = false;
            else
                StatusText.Text = $"업데이트 준비 실패 · {ex.Message}";
        }
        finally
        {
            _work = null;
        }

        if (result is bool completed)
            DialogResult = completed;
        else
        {
            DownloadProgress.IsIndeterminate = false;
            InstallButton.IsEnabled = LaterButton.IsEnabled = true;
            InstallButton.Content = "다시 시도";
            LaterButton.Content = "닫기";
        }
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_work is null)
            DialogResult = false;
        else
            CancelDownload();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_work is not null)
        {
            e.Cancel = true;
            CancelDownload();
        }
        base.OnClosing(e);
    }

    private void CancelDownload()
    {
        _work?.Cancel();
        LaterButton.IsEnabled = false;
        StatusText.Text = "업데이트를 취소하는 중…";
    }
}
