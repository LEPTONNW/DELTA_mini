using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;

namespace DELTA_mini;

public partial class ModelDownloadWindow : Window
{
    private readonly string _directory;
    private readonly ModelAsset[] _assets;
    private readonly Dictionary<ModelAsset, DownloadRow> _rows;
    private readonly CancellationToken _ownerToken;
    private CancellationTokenSource? _download;

    internal ModelDownloadWindow(Window owner, string modelName, ModelAsset[] assets, CancellationToken ownerToken)
    {
        InitializeComponent();
        Owner = owner;
        _ownerToken = ownerToken;
        _directory = BuiltInModels.Directory;
        _assets = assets;
        _rows = _assets.ToDictionary(asset => asset, asset => new DownloadRow(asset, _directory));
        ModelTitle.Text = modelName;
        DirectoryText.Text = _directory;
        Files.ItemsSource = _rows.Values;
        long bytesNeeded = _assets.Where(asset => !asset.IsInstalled(_directory)).Sum(asset => asset.Size - asset.PartialBytes(_directory));
        DownloadStatus.Text = $"받아야 할 용량 {bytesNeeded / 1e9:0.00} GB · 완료되면 서버를 시작합니다.";
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_download is not null)
            return;

        using var download = _download = CancellationTokenSource.CreateLinkedTokenSource(_ownerToken);
        DownloadButton.IsEnabled = false;
        DownloadStatus.Foreground = new SolidColorBrush(Color.FromRgb(154, 168, 179));
        DownloadStatus.Text = "다운로드를 준비합니다.";
        var progress = new Progress<ModelDownloadProgress>(update =>
        {
            if (!ReferenceEquals(_download, download) || download.IsCancellationRequested)
                return;
            _rows[update.Asset].Update(update);
            DownloadStatus.Text = update.State switch
            {
                ModelDownloadState.Verifying => $"{update.Asset.Label}의 SHA-256을 확인합니다.",
                ModelDownloadState.Downloading when update.BytesPerSecond > 0 =>
                    $"{update.Asset.Label} 다운로드 중 · {update.BytesPerSecond / 1e6:0.0} MB/s",
                ModelDownloadState.Downloading => $"{update.Asset.Label} 다운로드 중",
                _ => $"{update.Asset.Label} 다운로드 완료"
            };
        });

        bool? result = null;
        try
        {
            await ModelDownloader.InstallAsync(_directory, _assets, progress, download.Token);
            result = !download.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            result = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException)
        {
            if (download.IsCancellationRequested)
            {
                result = false;
            }
            else
            {
                foreach (var (asset, row) in _rows)
                    row.Refresh(asset, _directory);
                DownloadStatus.Foreground = new SolidColorBrush(Color.FromRgb(255, 124, 147));
                DownloadStatus.Text = ex.Message;
                DownloadButton.Content = "다시 시도";
            }
        }
        finally
        {
            _download = null;
        }

        if (result is bool finished)
            DialogResult = finished;
        else
            DownloadButton.IsEnabled = CancelButton.IsEnabled = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_download is null)
            DialogResult = false;
        else
            CancelDownload();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_download is not null)
        {
            e.Cancel = true;
            CancelDownload();
        }
        base.OnClosing(e);
    }

    private void CancelDownload()
    {
        _download?.Cancel();
        DownloadStatus.Text = "다운로드를 중단하는 중입니다.";
        CancelButton.IsEnabled = false;
    }

    private sealed class DownloadRow : INotifyPropertyChanged
    {
        public string Title { get; }
        public double Percent { get; private set; }
        public string Status { get; private set; } = string.Empty;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal DownloadRow(ModelAsset asset, string directory)
        {
            Title = asset.Label;
            Refresh(asset, directory);
        }

        internal void Refresh(ModelAsset asset, string directory)
        {
            bool installed = asset.IsInstalled(directory);
            long bytes = installed ? asset.Size : asset.PartialBytes(directory);
            Percent = bytes * 100d / asset.Size;
            Status = installed ? "준비됨" : FormatBytes(bytes, asset.Size);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }

        internal void Update(ModelDownloadProgress progress)
        {
            Percent = progress.Bytes * 100d / progress.Asset.Size;
            Status = progress.State switch
            {
                ModelDownloadState.Installed => "완료",
                ModelDownloadState.Verifying => "파일 검사 중",
                _ => FormatBytes(progress.Bytes, progress.Asset.Size)
            };
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }

        private static string FormatBytes(long bytes, long total) => $"{bytes / 1e9:0.00} / {total / 1e9:0.00} GB";
    }
}
