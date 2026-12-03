using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DELTA_mini;

internal sealed class LocalModelServer : IDisposable
{
    internal const int Port = 18090;
    internal const int ContextTokens = 256 * 1024;
    private const int MinPrefillChunkTokens = 1024;
    private const int DefaultPrefillChunkTokens = 1512;
    private const int MaxPrefillChunkTokens = 4096;
    private const int MinChunkReserveMiB = 2048;
    private const int DefaultChunkReserveMiB = 2560;
    private const int K4V4VramThresholdMiB = 11 * 1024;
    private const int OpenAiPort = 18080;
    internal static readonly Uri Address = new($"http://127.0.0.1:{Port}/");
    internal static readonly Uri OpenAiAddress = new($"http://127.0.0.1:{OpenAiPort}/v1");
    private readonly CancellationTokenSource _lifetime = new();
    private OwnedProcessJob? _job;
    private bool _disposed;

    internal Task<int>? Exit { get; private set; }
    internal string? LogPath { get; private set; }
    internal bool OpenAiAliasReady { get; private set; }
    internal Uri ApiAddress => OpenAiAliasReady ? OpenAiAddress : new Uri(Address, "v1");
    internal LocalModel Model { get; }
    internal ServingGpu? ResolvedGpu { get; private set; }
    internal string ModelId => Path.GetFileNameWithoutExtension(Model.FilePath);
    internal CancellationToken Token => _lifetime.Token;

    internal LocalModelServer(LocalModel model) => Model = model;

    internal async Task StartAsync(string? selectedGpuUuid, Action<string> report)
    {
        var token = Token;
        if (!Model.Info.IsInkling)
            throw new InvalidOperationException("현재 DELTA MINI의 직접 서빙은 Inkling-2-Mini GGUF·Strata 모델을 지원합니다.");
        foreach (string? path in new[] { Model.FilePath, Model.VisionPath, Model.DraftPath })
        {
            if (path is not null && !File.Exists(path))
                throw new FileNotFoundException("등록한 모델 또는 보조 파일을 찾을 수 없습니다.", path);
        }

        string native = StrataRuntime.NativeDirectory;
        string engine = StrataRuntime.InklingExecutable;
        string control = Path.Combine(StrataRuntime.BundleRoot, "control");
        string python = Path.Combine(control, "python", "python.exe");
        string launcher = Path.Combine(AppContext.BaseDirectory, "StrataServe.py");
        if (!File.Exists(engine) || !File.Exists(python) || !File.Exists(launcher))
            throw new InvalidOperationException("Strata Inkling 런타임이 없습니다. Prepare-Strata.ps1을 실행하고 다시 빌드하세요.");

        var servingGpu = await StrataRuntime.ResolveServingGpuAsync(selectedGpuUuid, token);
        token.ThrowIfCancellationRequested();
        ResolvedGpu = servingGpu;
        string kvFormat = GetKvFormat(servingGpu);
        bool k4v4Engine = engine.Equals(StrataRuntime.InklingK4V4Executable, StringComparison.OrdinalIgnoreCase);
        if (kvFormat == "k4v4" && !k4v4Engine)
            throw new InvalidOperationException("K4V4를 지원하는 내장 Strata가 없습니다. Build-InklingRamCache.ps1을 실행하고 다시 빌드하세요.");
        var (prefillChunk, workspaceReserve) = servingGpu.FreeMiB switch
        {
            >= 20 * 1024 => (MaxPrefillChunkTokens, 0),
            >= 9 * 1024 => (DefaultPrefillChunkTokens, DefaultChunkReserveMiB),
            _ => (MinPrefillChunkTokens, MinChunkReserveMiB)
        };
        var args = new List<string> { "--native", Model.FilePath, "--max-context", ContextTokens.ToString(),
            "--kv", kvFormat, "--kv-offload", "auto", "--chunk", prefillChunk.ToString() };
        if (workspaceReserve > 0)
            args.AddRange(["--vram-reserve-mib", workspaceReserve.ToString()]);
        if (Model.Info.NeedsUnifiedLoader)
            args.AddRange(["--layer-split", "off"]);

        var env = new Dictionary<string, string>();
        if (servingGpu.IsBlackwell)
        {
            env.Add("STRATA_INK_SM120", "1");
            env.Add("STRATA_INK_PDL", "1"); // Decode-graph launch optimization also works without a matching SM120 table row.
        }
        bool ramCache = k4v4Engine || engine.Equals(StrataRuntime.InklingRamCacheExecutable, StringComparison.OrdinalIgnoreCase);
        if (ramCache)
            env.Add("STRATA_INK_PARK_PROMPT", "1");
        if (Model.VisionEnabled)
        {
            if (Model.VisionPath is not { } vision ||
                !Path.GetExtension(vision).Equals(".strata", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Inkling의 이 엔진은 별도 Vision .strata 파일을 사용합니다. 수동 지정에서 선택하세요.");
            args.AddRange(["--vision", vision]);
        }

        switch (Model.Draft)
        {
            case DraftMode.DFlash2:
                if (Model.DraftPath is not { } dflash ||
                    !Path.GetExtension(dflash).Equals(".safetensors", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Inkling DFlash2에는 별도의 DFlash2 safetensors 파일이 필요합니다.");
                args.AddRange(["--draft", "auto"]);
                env.Add("STRATA_INK_DFLASH2", dflash);
                break;
            case DraftMode.Mtp:
                if (Model.DraftPath is { } mtp)
                {
                    if (Model.Info.Format != ModelFormat.Gguf ||
                        Path.GetExtension(mtp).ToLowerInvariant() is not (".safetensors" or ".gguf"))
                        throw new InvalidOperationException("Inkling에서 별도 D-Spark 파일은 GGUF 본 모델과 함께 사용할 수 있습니다.");
                    args.AddRange(["--dspark", mtp]);
                }
                args.AddRange(["--draft", "dspark"]);
                env.Add("STRATA_INK_DRAFTER", "dspark");
                report("Inkling D-Spark는 엔진이 정하는 초안 길이를 사용합니다.");
                break;
            default:
                args.AddRange(["--draft", "off"]);
                break;
        }

        string run = Path.Combine(StrataRuntime.StateRoot, "runs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        string profile = Path.Combine(run, "model.json");
        string ready = Path.Combine(run, "ready.json");
        string openAiReady = Path.Combine(run, "openai.ready");
        LogPath = Path.Combine(run, "engine.log");
        string companionTokenizer = Path.Combine(Path.GetDirectoryName(Model.FilePath)!, "tokenizer");
        string tokenizer = Model.Info.ManifestUnavailable && File.Exists(Path.Combine(companionTokenizer, "vocab.json"))
            ? companionTokenizer : Path.Combine(run, "tokenizer");
        var config = new
        {
            arch = "inkling2_loop", backend = "cuda", exe = engine, cwd = Path.GetDirectoryName(engine),
            tokenizer, model_name = ModelId, gpu = servingGpu.Index,
            parallel = 1, env, args, log = LogPath, lib_dirs = new[] { native },
            openai_alias = new { port = OpenAiPort, ready = openAiReady },
            prefill = new { minimum = MinPrefillChunkTokens, maximum = MaxPrefillChunkTokens, retry_reserve_mib = DefaultChunkReserveMiB }
        };
        await File.WriteAllTextAsync(profile, JsonSerializer.Serialize(config), token);
        token.ThrowIfCancellationRequested();
        var info = StrataRuntime.CreateProcessInfo(python, control,
            "-s", "-B", "-X", "utf8", "-u", launcher, profile, "--engine", "strata", "--config", profile,
            "--host", "127.0.0.1", "--port", Port.ToString(), "--ready-file", ready, "--offline");
        foreach (string key in info.Environment.Keys.Where(key => key.StartsWith("STRATA_", StringComparison.OrdinalIgnoreCase) &&
                      key is not ("STRATA_DATA_DIR" or "STRATA_NO_ACQUIRE")).ToArray())
            info.Environment.Remove(key);
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        report($"Inkling {StrataRuntime.InklingVersion} · GPU {servingGpu.Index} {servingGpu.Name} · 문맥 {ContextTokens:N0} · P1 · KV {kvFormat.ToUpperInvariant()}");
        if (servingGpu.IsBlackwell)
            report("Blackwell SM120 · Inkling 최적화 및 CUDA 그래프 PDL 요청");
        if (ramCache)
            report("P1 RAM 대화 캐시 활성화");
        report($"프리필 블록 요청 · {prefillChunk:N0}토큰" +
            (workspaceReserve > 0 ? $" · 작업 공간 {workspaceReserve:N0}MiB 예약" : ""));
        report($"엔진 로그 · {LogPath}");
        var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) report(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) report(e.Data); };
        _job = new OwnedProcessJob();
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Strata Control을 시작하지 못했습니다.");
            int pid = process.Id;
            _job.Add(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var exit = Exit = ObserveExitAsync(process);
            await WaitUntilReadyAsync(ready, pid, exit, token);
            OpenAiAliasReady = File.Exists(openAiReady);
        }
        catch when (Exit is null)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            process.Dispose();
            throw;
        }
    }

    private static string GetKvFormat(ServingGpu gpu) => gpu.TotalMiB <= K4V4VramThresholdMiB ? "k4v4" : "k8v4";

    private static async Task WaitUntilReadyAsync(string ready, int pid, Task<int> exit, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromMinutes(5))
        {
            token.ThrowIfCancellationRequested();
            if (exit.IsCompleted)
                throw new InvalidOperationException($"Strata가 서버 준비 전에 종료되었습니다 (코드 {await exit}). 로그를 확인하세요.");
            if (File.Exists(ready))
            {
                await using var stream = File.OpenRead(ready);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                var readyState = document.RootElement;
                if (readyState.GetProperty("pid").GetInt32() == pid &&
                    readyState.GetProperty("bound_port").GetInt32() == Port &&
                    readyState.GetProperty("bound_host").GetString() == "127.0.0.1" &&
                    readyState.GetProperty("api_state").GetString() == "ready" &&
                    readyState.GetProperty("model_state").GetString() == "ready")
                    return;
                throw new InvalidOperationException("Strata가 올바른 로컬 서버 준비 상태를 반환하지 않았습니다.");
            }
            await Task.WhenAny(exit, Task.Delay(250, token));
        }
        throw new TimeoutException("5분 안에 Strata 모델이 준비되지 않았습니다.");
    }

    private static async Task<int> ObserveExitAsync(Process process)
    {
        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _job?.Dispose();
        _lifetime.Dispose();
    }
}
