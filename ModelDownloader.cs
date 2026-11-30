using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace DELTA_mini;

internal enum ModelDownloadState { Downloading, Verifying, Installed }

internal sealed record ModelDownloadProgress(ModelAsset Asset, long Bytes, ModelDownloadState State, double BytesPerSecond = 0);

internal static class ModelDownloader
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
    {
        Timeout = TimeSpan.FromSeconds(90)
    };
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    internal static async Task InstallAsync(string directory, IReadOnlyList<ModelAsset> assets,
        IProgress<ModelDownloadProgress> progress, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        using var downloadLock = OpenDownloadLock(directory);
        var missing = assets.Where(asset => !asset.IsInstalled(directory)).ToArray();
        long bytesNeeded = missing.Sum(asset => asset.Size - asset.PartialBytes(directory));
        var drive = new DriveInfo(Path.GetPathRoot(directory)!);
        if (bytesNeeded > drive.AvailableFreeSpace)
            throw new IOException($"모델 폴더에 {bytesNeeded / 1e9:0.00} GB의 여유 공간이 필요합니다.");

        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            if (!asset.IsInstalled(directory))
                await DownloadAsync(directory, asset, progress, token).ConfigureAwait(false);
            progress.Report(new(asset, asset.Size, ModelDownloadState.Installed));
        }
    }

    private static FileStream OpenDownloadLock(string directory)
    {
        try
        {
            return new FileStream(Path.Combine(directory, ".download.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("같은 models 폴더에 다른 다운로드가 진행 중입니다.", ex);
        }
    }

    private static async Task DownloadAsync(string directory, ModelAsset asset, IProgress<ModelDownloadProgress> progress,
        CancellationToken token)
    {
        string target = asset.PathIn(directory);
        string partial = target + ".part";
        await using (var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (file.Length > asset.Size)
                file.SetLength(0);
            if (file.Length < asset.Size)
            {
                try
                {
                    await ReceiveAsync(file, asset, progress, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
                {
                    throw new IOException($"{asset.Label} 다운로드 연결이 지연됐습니다.", ex);
                }
            }

            progress.Report(new(asset, asset.Size, ModelDownloadState.Verifying));
            await file.FlushAsync(token).ConfigureAwait(false);
            file.Position = 0;
            byte[] digest = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
            if (!Convert.ToHexString(digest).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                file.SetLength(0);
                throw new InvalidDataException($"{asset.Label}의 SHA-256이 배포본과 다릅니다. 파일을 처음부터 다시 받을 수 있습니다.");
            }
        }

        token.ThrowIfCancellationRequested();
        if (File.Exists(target))
            File.Replace(partial, target, target + $".invalid-{Guid.NewGuid():N}");
        else
            File.Move(partial, target);
    }

    private static async Task ReceiveAsync(FileStream file, ModelAsset asset, IProgress<ModelDownloadProgress> progress,
        CancellationToken token)
    {
        long received = file.Length;
        using var request = new HttpRequestMessage(HttpMethod.Get, asset.Address);
        if (received > 0)
            request.Headers.Range = new RangeHeaderValue(received, null);
        progress.Report(new(asset, received, ModelDownloadState.Downloading));

        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (range is null || range.From != received || range.To != asset.Size - 1 || range.Length != asset.Size)
                throw new InvalidDataException($"{asset.Label}의 다운로드 이어받기 범위가 올바르지 않습니다.");
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            if (received > 0)
                file.SetLength(0);
            received = 0;
        }
        else
            throw new InvalidDataException($"{asset.Label}에 알 수 없는 다운로드 응답이 돌아왔습니다.");

        if (response.Content.Headers.ContentLength is long length && length != asset.Size - received)
            throw new InvalidDataException($"{asset.Label}의 원격 파일 크기가 배포 기록과 다릅니다.");

        file.Position = received;
        long initialBytes = received;
        var elapsed = Stopwatch.StartNew();
        var lastUpdate = TimeSpan.Zero;
        byte[] buffer = new byte[1024 * 1024];
        await using var content = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            readTimeout.CancelAfter(ReadTimeout);
            int count = await content.ReadAsync(buffer.AsMemory(), readTimeout.Token).ConfigureAwait(false);
            readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (count == 0)
                break;
            if (count > asset.Size - received)
                throw new InvalidDataException($"{asset.Label}의 다운로드 데이터가 배포 크기를 초과했습니다.");

            await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            received += count;
            if (elapsed.Elapsed - lastUpdate >= TimeSpan.FromMilliseconds(150) || received == asset.Size)
            {
                lastUpdate = elapsed.Elapsed;
                double speed = (received - initialBytes) / Math.Max(lastUpdate.TotalSeconds, 0.001);
                progress.Report(new(asset, received, ModelDownloadState.Downloading, speed));
            }
        }

        if (received != asset.Size)
            throw new IOException($"{asset.Label} 다운로드가 중간에 끊겼습니다. 받은 부분부터 다시 받을 수 있습니다.");
    }
}
