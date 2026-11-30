using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DELTA_mini;

internal static class LocalChatClient
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    })
    {
        BaseAddress = LocalModelServer.Address,
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static async Task<int> CountTokensAsync(string modelId, IReadOnlyList<ChatApiMessage> messages,
        string effort, CancellationToken token)
    {
        if (messages.Count == 0)
            return 0;
        using var response = await SendAsync("v1/messages/count_tokens", new
        {
            model = modelId,
            messages,
            output_config = new { effort }
        }, token).ConfigureAwait(false);
        using var reply = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token).ConfigureAwait(false);
        if (reply is null || reply.RootElement.ValueKind != JsonValueKind.Object ||
            !reply.RootElement.TryGetProperty("input_tokens", out var count) || count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt32(out int tokens) || tokens < 0)
            throw new InvalidDataException("Strata가 올바른 문맥 토큰 수를 반환하지 않았습니다.");
        return tokens;
    }

    internal static async IAsyncEnumerable<ChatDelta> StreamAsync(string modelId, IReadOnlyList<ChatApiMessage> messages,
        string effort, [EnumeratorCancellation] CancellationToken token, int? maxTokens = null)
    {
        var body = new Dictionary<string, object>
        {
            ["model"] = modelId,
            ["messages"] = messages,
            ["reasoning_effort"] = effort,
            ["stream"] = true
        };
        if (maxTokens is int cap)
            body.Add("max_tokens", cap);

        using var response = await SendAsync("v1/chat/completions", body, token).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            string payload = line[5..].Trim();
            if (payload == "[DONE]")
                yield break;
            if (payload.Length == 0)
                continue;

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Strata가 올바르지 않은 스트리밍 응답을 반환했습니다.");
            if (root.TryGetProperty("error", out var error))
                throw new InvalidDataException(ErrorMessage(error) ?? "Strata가 응답 생성 중 오류를 반환했습니다.");
            if (root.TryGetProperty("timings", out var timings) &&
                ReadCount(timings, "prompt_n") is int read && ReadCount(timings, "cache_n") is int reused &&
                read <= int.MaxValue - reused)
                yield return new ChatDelta(null, null, new ChatPrefill(read, reused, ReadMilliseconds(timings, "prompt_ms")));
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 && choices[0].ValueKind == JsonValueKind.Object &&
                choices[0].TryGetProperty("delta", out var delta))
            {
                string? answer = ReadString(delta, "content");
                string? reasoning = ReadString(delta, "reasoning_content");
                if (!string.IsNullOrEmpty(answer) || !string.IsNullOrEmpty(reasoning))
                    yield return new ChatDelta(answer, reasoning);
            }
        }
        throw new EndOfStreamException("모델 응답이 완료되기 전에 연결이 끊겼습니다.");
    }

    private static async Task<HttpResponseMessage> SendAsync(string path, object payload, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            string message = $"채팅 요청이 실패했습니다 (HTTP {(int)response.StatusCode}).";
            try
            {
                using var error = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token).ConfigureAwait(false);
                if (error is not null && error.RootElement.ValueKind == JsonValueKind.Object &&
                    error.RootElement.TryGetProperty("error", out var detail))
                    message = ErrorMessage(detail) ?? message;
            }
            catch (JsonException) { }
            throw new HttpRequestException(message, null, response.StatusCode);
        }
    }

    private static string? ErrorMessage(JsonElement error) =>
        error.ValueKind == JsonValueKind.String ? error.GetString() : ReadString(error, "message");

    private static int? ReadCount(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count >= 0 ? count : null;

    private static double ReadMilliseconds(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double milliseconds) && double.IsFinite(milliseconds) && milliseconds > 0 ? milliseconds : 0;

    private static string? ReadString(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed record ChatPrefill(int Read, int Cached, double Milliseconds)
{
    internal string FormatLog(string label)
    {
        string time = Milliseconds > 0 ? $" · {Milliseconds / 1000:N2}초" : "";
        string rate = Milliseconds > 0 && Read > 0 ? $" · {Read * 1000d / Milliseconds:N1} tok/s" : "";
        return $"{label} 프리필 완료 · {Read + Cached:N0}토큰 (신규 {Read:N0}, 캐시 {Cached:N0}){time}{rate}";
    }
}

internal sealed record ChatDelta(string? Content, string? Reasoning, ChatPrefill? Prefill = null);
internal sealed record ChatApiMessage(string Role, string Content);
