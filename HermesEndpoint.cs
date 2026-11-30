using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DELTA_mini;

internal static class HermesEndpoint
{
    internal const string Provider = "delta-mini";
    internal const string InstallPage = "https://hermes-agent.nousresearch.com/";
    private const string ConfigKey = "providers." + Provider;

    internal static string? FindLauncher()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? hermesHome = Environment.GetEnvironmentVariable("HERMES_HOME");
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).ToList();
        if (!string.IsNullOrWhiteSpace(hermesHome))
            directories.Add(Path.Combine(hermesHome, "bin"));
        directories.Add(Path.Combine(local, "hermes", "bin"));
        directories.Add(Path.Combine(user, ".hermes", "bin"));

        foreach (string entry in directories)
        {
            string directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;
            string path = Path.Combine(directory, "hermes.exe");
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    internal static async Task RegisterAsync(string launcher, string modelId, bool vision, CancellationToken token)
    {
        var model = new { context_length = LocalModelServer.ContextTokens, supports_vision = vision };
        string value = JsonSerializer.Serialize(new
        {
            name = "DELTA MINI",
            api = LocalModelServer.OpenAiAddress.AbsoluteUri,
            transport = "chat_completions",
            default_model = modelId,
            models = new Dictionary<string, object> { [modelId] = model }
        });
        await RunAsync(launcher, ["config", "set", ConfigKey, value], token);
        string saved = await RunAsync(launcher, ["config", "get", ConfigKey, "--json"], token);
        if (!JsonNode.DeepEquals(JsonNode.Parse(saved), JsonNode.Parse(value)))
            throw new InvalidDataException("Hermes에서 등록한 엔드포인트를 확인할 수 없습니다.");
    }

    private static async Task<string> RunAsync(string launcher, string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (string arg in args)
            start.ArgumentList.Add(arg);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Hermes CLI를 실행할 수 없습니다.");
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Hermes CLI가 2분 안에 응답하지 않았습니다.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Hermes 설정 명령이 실패했습니다 (코드 {process.ExitCode}).");
        return await output;
    }
}
