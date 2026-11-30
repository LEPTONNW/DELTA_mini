using System.IO;
using System.Windows.Media.Imaging;

namespace DELTA_mini;

public sealed record ChatMessage(
    string Content, string SentAt, bool IsAssistant, IReadOnlyList<ChatImage> Images)
{
    public string Author => IsAssistant ? "모델 응답" : "내 메시지";
    public string? Reasoning { get; init; }
}

public sealed class ChatImage
{
    private const int MaxFileBytes = 32 * 1024 * 1024;
    private const long MaxPixels = 64_000_000;
    private const int PreviewEdge = 1600;

    private ChatImage(BitmapSource preview, string description)
    {
        Preview = preview;
        Description = description;
    }

    public BitmapSource Preview { get; }
    public string Description { get; }

    // Accepts the image bytes already retrieved by a producer such as ComfyUI.
    public static async Task<ChatImage> LoadAsync(Stream image, string description = "생성 이미지",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int count;
        while ((count = await image.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + count > MaxFileBytes)
                throw new InvalidDataException("채팅에 표시할 이미지 파일은 32 MiB 이하여야 합니다.");
            buffer.Write(chunk, 0, count);
        }

        cancellationToken.ThrowIfCancellationRequested();
        buffer.Position = 0;
        var decoder = BitmapDecoder.Create(buffer, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        if ((long)width * height > MaxPixels)
            throw new InvalidDataException("채팅에 표시할 이미지의 해상도가 너무 큽니다.");

        buffer.Position = 0;
        var preview = new BitmapImage();
        preview.BeginInit();
        preview.StreamSource = buffer;
        preview.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > PreviewEdge)
        {
            if (width >= height)
                preview.DecodePixelWidth = PreviewEdge;
            else
                preview.DecodePixelHeight = PreviewEdge;
        }
        preview.EndInit();
        preview.Freeze();
        return new ChatImage(preview, string.IsNullOrWhiteSpace(description) ? "생성 이미지" : description);
    }
}
