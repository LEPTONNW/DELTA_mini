using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;

namespace DELTA_mini;

internal sealed record AppRelease(Version Version, ModelAsset Archive);

internal static class AppUpdater
{
    private const string Repository = "LEPTONNW/DELTA_mini";
    private const string ArchiveName = "DELTA-MINI-win-x64.zip";
    private const string Executable = "DELTA_mini.exe";
    private const string UpdateDirectory = ".delta-mini-update";
    private static readonly JsonSerializerOptions ReleaseJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static string InstallDirectory => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    internal static Version CurrentVersion { get; } = typeof(AppUpdater).Assembly.GetName().Version!;
    internal static string CurrentVersionLabel => CurrentVersion.ToString(CurrentVersion.Revision > 0 ? 4 : 3);

    internal static bool IsPortableInstall =>
        !Environment.GetCommandLineArgs().Contains("--skip-app-update", StringComparer.Ordinal) &&
        string.Equals(Environment.ProcessPath, Path.Combine(InstallDirectory, Executable), StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Path.Combine(InstallDirectory, "hostfxr.dll"));

    internal static async Task<AppRelease?> CheckAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("DELTA-MINI/" + CurrentVersionLabel);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        var latest = await response.Content.ReadFromJsonAsync<GitHubRelease>(ReleaseJson, token).ConfigureAwait(false);
        return SelectUpdate(latest, CurrentVersion);
    }

    internal static AppRelease? SelectUpdate(GitHubRelease? latest, Version installed)
    {
        if (latest is not { Draft: false, Prerelease: false, TagName: { } tag } ||
            !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) || version.Build < 0 ||
            tag != "v" + version || NormalizeVersion(version) <= NormalizeVersion(installed))
            return null;

        var asset = latest.Assets?.FirstOrDefault(candidate => candidate.Name == ArchiveName && candidate.State == "uploaded");
        string url = $"https://github.com/{Repository}/releases/download/{tag}/{ArchiveName}";
        if (asset is not { Size: > 0, Digest: { Length: 71 } digest } || asset.BrowserDownloadUrl != url ||
            !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest.AsSpan(7).ToString().All(Uri.IsHexDigit))
            return null;

        return new(version, new("DELTA MINI 업데이트", ArchiveName, new Uri(url), asset.Size, digest[7..]));
    }

    internal static async Task<string> StageAsync(AppRelease update, IProgress<ModelDownloadProgress> progress, CancellationToken token)
    {
        string updates = Path.Combine(InstallDirectory, UpdateDirectory);
        Directory.CreateDirectory(updates);
        if (File.GetAttributes(updates).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("앱 업데이트 폴더가 다른 경로에 연결되어 있습니다.");

        string job = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(updates, job);
        await ModelDownloader.InstallAsync(stage, [update.Archive], progress, token).ConfigureAwait(false);
        string zip = update.Archive.PathIn(stage);
        await Task.Run(() => Extract(zip, Path.Combine(stage, "payload"), update.Version, token), token).ConfigureAwait(false);
        File.Delete(zip);
        return job;
    }

    internal static void Extract(string zip, string payload, Version version, CancellationToken token)
    {
        const string prefix = "DELTA-mini/";
        Directory.CreateDirectory(payload);
        using var archive = ZipFile.OpenRead(zip);
        long required = archive.Entries.Sum(entry => entry.Length);
        if (required > new DriveInfo(Path.GetPathRoot(payload)!).AvailableFreeSpace)
            throw new IOException($"업데이트 압축을 풀려면 {required / 1e9:0.00} GB의 여유 공간이 필요합니다.");

        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.FullName == prefix)
                continue;
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("업데이트 ZIP의 최상위 폴더가 올바르지 않습니다.");

            bool directory = entry.FullName.EndsWith('/');
            string[] parts = entry.FullName[prefix.Length..].TrimEnd('/').Split('/');
            if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                                 part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                string.Equals(parts[0], UpdateDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("업데이트 ZIP에 올바르지 않은 파일 경로가 있습니다.");
            if (parts[0].Equals("models", StringComparison.OrdinalIgnoreCase))
            {
                if (directory && parts.Length == 1)
                    continue;
                throw new InvalidDataException("업데이트 ZIP의 models 폴더는 비어 있어야 합니다.");
            }

            string destination = Path.Combine(payload, Path.Combine(parts));
            if (directory)
                Directory.CreateDirectory(destination);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination);
            }
        }

        string assemblyPath = Path.Combine(payload, "DELTA_mini.dll");
        if (!File.Exists(Path.Combine(payload, Executable)) || !File.Exists(assemblyPath) ||
            !File.Exists(Path.Combine(payload, "hostfxr.dll")) || !Directory.Exists(Path.Combine(payload, "Engine")) ||
            AssemblyName.GetAssemblyName(assemblyPath).Version != NormalizeVersion(version))
            throw new InvalidDataException("업데이트 파일의 구성 또는 버전이 릴리스 정보와 일치하지 않습니다.");
    }

    private static Version NormalizeVersion(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    internal static void LaunchInstaller(string job)
    {
        string system = Environment.SystemDirectory;
        using var script = typeof(AppUpdater).Assembly.GetManifestResourceStream("DELTA_mini.ApplyAppUpdate")!;
        using var reader = new StreamReader(script);
        var start = new ProcessStartInfo(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            WorkingDirectory = InstallDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(reader.ReadToEnd());
        start.Environment["DELTA_MINI_UPDATE_ROOT"] = InstallDirectory;
        start.Environment["DELTA_MINI_UPDATE_JOB"] = job;
        start.Environment["DELTA_MINI_UPDATE_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var helper = Process.Start(start) ?? throw new IOException("업데이트 설치 프로그램을 실행하지 못했습니다.");
    }

    internal sealed record GitHubRelease(string? TagName, bool Draft, bool Prerelease, GitHubAsset[]? Assets);
    internal sealed record GitHubAsset(string? Name, string? State, long Size, string? Digest, string? BrowserDownloadUrl);
}
