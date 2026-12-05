using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;

namespace DELTA_mini;

internal static class StrataRuntime
{
    private const string ReleaseTag = "v0.2.23";
    private const string EngineVersion = "0.1.70";
    internal const string InklingVersion = "0.1.71";
    private const ulong MinimumRamGiB = 16;
    internal const string BlackwellComputeCapability = "12.0";
    private const string DisplayName = "Strata " + ReleaseTag;
    internal static string BundleRoot => Path.Combine(AppContext.BaseDirectory, "Engine", "Strata", ReleaseTag);
    internal static string NativeDirectory => Path.Combine(BundleRoot, "native");
    internal static string InklingK4V4Executable => Path.Combine(NativeDirectory, "inkling", "strata-inkling-delta-cache-k4v4.exe");
    internal static string InklingRamCacheExecutable => Path.Combine(NativeDirectory, "inkling", "strata-inkling-delta-cache.exe");
    internal static string InklingExecutable => File.Exists(InklingK4V4Executable) ? InklingK4V4Executable :
        File.Exists(InklingRamCacheExecutable) ? InklingRamCacheExecutable : Path.Combine(NativeDirectory, "inkling", "strata-inkling.exe");
    internal static string StateRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DELTA_mini", "Strata");
    private static readonly (string Suffix, string ComputeCapability)[] SupportedGpus =
    [
        ("RTX 2060 SUPER", "7.5"),
        ("RTX 2080 Ti", "7.5"),
        ("RTX 3050", "8.6"),
        ("RTX 3050 6GB", "8.6"),
        ("RTX 3050 8GB", "8.6"),
        ("RTX 3050 OEM", "8.6"),
        ("RTX 3050 Laptop GPU", "8.6"),
        ("RTX 3050 4GB Laptop GPU", "8.6"),
        ("RTX 3050 6GB Laptop GPU", "8.6"),
        ("RTX 3060 Laptop GPU", "8.6"),
        ("RTX 3070", "8.6"),
        ("RTX 3070 Laptop GPU", "8.6"),
        ("RTX 3080", "8.6"),
        ("RTX 3090", "8.6"),
        ("RTX 4060", "8.9"),
        ("RTX 4060 Laptop GPU", "8.9")
    ];

    internal static async Task<StrataStatus> CheckAsync(CancellationToken cancellationToken)
    {
        string root = BundleRoot;
        string native = NativeDirectory;
        string control = Path.Combine(root, "control");
        string engine = Path.Combine(native, "strata.exe");
        string python = Path.Combine(control, "python", "python.exe");
        string manifestPath = Path.Combine(root, "bundle.json");
        if (!File.Exists(manifestPath) || !File.Exists(engine) || !File.Exists(InklingExecutable) || !File.Exists(python) ||
            !File.Exists(Path.Combine(native, "cublas64_13.dll")) ||
            !File.Exists(Path.Combine(native, "cublasLt64_13.dll")))
        {
            return new StrataStatus(DisplayName, "패키지 누락", "내장 런타임 파일을 확인할 수 없습니다. Prepare-Strata.ps1로 준비하세요.", false);
        }

        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !Avx2.IsSupported)
            return new StrataStatus(DisplayName, "CPU 확인", "Windows x64와 AVX2를 지원하는 CPU가 필요합니다.", false);

        try
        {
            var bundle = await ReadBundleAsync(cancellationToken).ConfigureAwait(false);
            if (bundle is not { Release: ReleaseTag, EngineVersion: EngineVersion, ControlVersion: EngineVersion, Variant: "cuda13" } ||
                !Version.TryParse(bundle.MinimumNvidiaDriver, out var minimumDriver))
            {
                return new StrataStatus(DisplayName, "버전 확인", "내장 패키지의 버전 정보가 일치하지 않습니다.", false);
            }

            Task<string?> nativeProbe = RunProbeAsync(engine, native, cancellationToken, "--version");
            Task<string?> inklingProbe = RunProbeAsync(InklingExecutable, native, cancellationToken, "--version");
            Task<string?> controlProbe = RunProbeAsync(python, control, cancellationToken, "-s", "-B", "-X", "utf8", "-c",
                "from strata_cli.cli import main; raise SystemExit(main())", "--version");
            Task<IReadOnlyList<ServingGpu>> gpuProbe = ReadSupportedGpusAsync(minimumDriver, cancellationToken);
            await Task.WhenAll(nativeProbe, inklingProbe, controlProbe, gpuProbe).ConfigureAwait(false);

            if (await nativeProbe.ConfigureAwait(false) != $"strata {EngineVersion}" ||
                (await inklingProbe.ConfigureAwait(false)) != $"strata-inkling {InklingVersion}" ||
                (await controlProbe.ConfigureAwait(false))?.StartsWith($"strata {ReleaseTag[1..]} (build {EngineVersion};",
                    StringComparison.Ordinal) != true)
            {
                return new StrataStatus(DisplayName, "런타임 확인",
                    $"Strata Inkling {InklingVersion}, 기본 엔진 또는 Control {EngineVersion}의 실행을 확인하지 못했습니다.", false);
            }

            string driverRequirement = $"NVIDIA 드라이버 {minimumDriver} 이상";
            var gpu = (await gpuProbe.ConfigureAwait(false)).FirstOrDefault();
            if (gpu is null)
                return new StrataStatus(DisplayName, "GPU 확인", $"지원 대상 GPU와 {driverRequirement}을 확인하세요.", false);

            if (!GetPhysicallyInstalledSystemMemory(out ulong ramKiB) || ramKiB < MinimumRamGiB * 1024 * 1024)
                return new StrataStatus(DisplayName, "RAM 확인", $"설치된 시스템 RAM {MinimumRamGiB} GB 이상이 필요합니다.", false);

            return new StrataStatus(DisplayName, "내장 준비 완료",
                $"Inkling {InklingVersion} · 기본 엔진·Control {EngineVersion} · CUDA 13 · {gpu.Name} · 드라이버 {gpu.Driver} · RAM {ramKiB / 1048576d:0.#} GiB",
                true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            return new StrataStatus(DisplayName, "런타임 확인", $"내장 Strata 확인 실패: {ex.Message}", false);
        }
    }

    private static async Task<Bundle?> ReadBundleAsync(CancellationToken token)
    {
        string json = await File.ReadAllTextAsync(Path.Combine(BundleRoot, "bundle.json"), token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Bundle>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    internal static async Task<IReadOnlyList<ServingGpu>> ReadServingGpusAsync(CancellationToken token)
    {
        var bundle = await ReadBundleAsync(token).ConfigureAwait(false);
        if (!Version.TryParse(bundle?.MinimumNvidiaDriver, out var minimumDriver))
            throw new InvalidOperationException("Strata의 NVIDIA 드라이버 요구 사항을 읽을 수 없습니다.");
        return await ReadSupportedGpusAsync(minimumDriver, token).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ServingGpu>> ReadSupportedGpusAsync(Version minimumDriver, CancellationToken token)
    {
        string tool = NvidiaToolPath();
        string? output = File.Exists(tool) ? await RunProbeAsync(tool, Path.GetDirectoryName(tool)!, token,
            "--query-gpu=index,uuid,name,compute_cap,memory.total,memory.free,driver_version",
            "--format=csv,noheader,nounits").ConfigureAwait(false) : null;

        return ParseSupportedGpus(output, minimumDriver);
    }

    private static IReadOnlyList<ServingGpu> ParseSupportedGpus(string? output, Version minimumDriver)
    {
        var gpus = new List<ServingGpu>();
        foreach (string line in (output ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length == 7 && int.TryParse(fields[0], out int index) && index >= 0 &&
                fields[1].StartsWith("GPU-", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(fields[4], out int total) && total > 0 &&
                int.TryParse(fields[5], out int free) && free >= 0 && free <= total &&
                Version.TryParse(fields[6], out var driver) && driver >= minimumDriver &&
                IsSupportedGpu(fields[2], fields[3]))
                gpus.Add(new ServingGpu(index, fields[1], fields[2], total, free, driver, fields[3]));
        }
        return gpus.OrderBy(gpu => gpu.Index).ToArray();
    }

    private static bool IsSupportedGpu(string name, string computeCapability) =>
        (computeCapability == BlackwellComputeCapability && name.Contains("GeForce RTX 50", StringComparison.OrdinalIgnoreCase)) ||
        SupportedGpus.Any(gpu => name.EndsWith(gpu.Suffix, StringComparison.OrdinalIgnoreCase) &&
                                 computeCapability == gpu.ComputeCapability);

    internal static ServingGpu? SelectAutomaticGpu(IReadOnlyList<ServingGpu> gpus) =>
        gpus.MaxBy(gpu => gpu.FreeMiB);

    internal static async Task<ServingGpu> ResolveServingGpuAsync(string? selectedUuid, CancellationToken token)
    {
        var gpus = await ReadServingGpusAsync(token).ConfigureAwait(false);
        if (selectedUuid is null)
            return SelectAutomaticGpu(gpus) ??
                   throw new InvalidOperationException("서빙에 사용할 지원 NVIDIA GPU를 찾을 수 없습니다.");

        return gpus.FirstOrDefault(gpu => gpu.Uuid.Equals(selectedUuid, StringComparison.OrdinalIgnoreCase)) ??
               throw new InvalidOperationException("선택한 GPU를 사용할 수 없습니다. VRAM의 GPU 메뉴에서 다시 선택하세요.");
    }

    private static string NvidiaToolPath()
    {
        string tool = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        return File.Exists(tool) ? tool : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
    }

    private static async Task<string?> RunProbeAsync(string executable, string workingDirectory,
        CancellationToken cancellationToken, params string[] arguments)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = CreateProcessInfo(executable, workingDirectory, arguments);
        using var process = Process.Start(info);
        if (process is null)
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? (await output.ConfigureAwait(false)).Trim() : null;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // The probe process may already have exited.
            }
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static ProcessStartInfo CreateProcessInfo(string executable, string workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);

        info.Environment["PATH"] = $"{Environment.SystemDirectory};{Environment.GetFolderPath(Environment.SpecialFolder.Windows)}";
        foreach (string name in info.Environment.Keys.Where(name => name.StartsWith("CUDA_PATH", StringComparison.OrdinalIgnoreCase)
                      || name.Equals("PYTHONPATH", StringComparison.OrdinalIgnoreCase)
                      || name.Equals("PYTHONHOME", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);
        info.Environment["STRATA_NO_ACQUIRE"] = "1";
        info.Environment["STRATA_DATA_DIR"] = StateRoot;
        return info;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    private sealed record Bundle(string Release, string EngineVersion, string ControlVersion, string Variant, string MinimumNvidiaDriver);
}

internal sealed record ServingGpu(int Index, string Uuid, string Name, int TotalMiB, int FreeMiB, Version Driver,
    string ComputeCapability)
{
    internal bool IsBlackwell => ComputeCapability == StrataRuntime.BlackwellComputeCapability;
}
internal sealed record StrataStatus(string Name, string Status, string Detail, bool Ready);
