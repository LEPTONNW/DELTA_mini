using System.IO;

namespace DELTA_mini;

internal enum DraftChoice { Auto, MtpFile, DFlash2File, Off }
internal enum DraftMode { Off, Mtp, DFlash2 }
internal enum DFlashPolicy { Off, GpuAutomatic }

internal sealed record LocalModel(
    string FilePath, ModelFileInfo Info, DraftChoice Choice,
    string? ManualDraftPath, string? ManualVisionPath,
    DraftMode Draft, string? DraftPath, bool VisionEnabled, string? VisionPath)
{
    public string Name => Path.GetFileName(FilePath);
    public string Summary => $"{FormatLabel} · {DraftLabel} · {VisionLabel}";
    public string Details => $"{FilePath}{Environment.NewLine}{Summary}" +
                             (DraftPath is null ? "" : $"{Environment.NewLine}{DraftPath}") +
                             (VisionPath is null ? "" : $"{Environment.NewLine}{VisionPath}") +
                             (InklingLaunchOptions.Length == 0 ? "" : $"{Environment.NewLine}{InklingLaunchOptions}");
    internal string FormatLabel => Info.Format == ModelFormat.Gguf ? "GGUF" : "Strata";
    internal int DraftTokens => Draft == DraftMode.Mtp ? 4 : 0;
    internal DFlashPolicy DFlashPlacement => Draft == DraftMode.DFlash2 ? DFlashPolicy.GpuAutomatic : DFlashPolicy.Off;
    internal string InklingLaunchOptions => Info.IsInkling
        ? string.Join(" ", new[]
        {
            Info.NeedsUnifiedLoader ? "--layer-split off" : "",
            DFlashPlacement == DFlashPolicy.GpuAutomatic ? "--draft auto" : ""
        }.Where(option => option.Length > 0))
        : "";
    internal string DraftLabel => Draft switch
    {
        DraftMode.Mtp => $"MTP {DraftTokens}토큰 · {(DraftPath is null ? "내장" : "별도 파일")}",
        DraftMode.DFlash2 => $"DFlash2 · GPU 자동 · {(DraftPath is null ? "내장" : "별도 파일")}",
        _ => "초안 끔"
    };
    internal string VisionLabel => VisionEnabled ? (VisionPath is null ? "비전 내장" : "비전 별도 파일") : "비전 없음";
}

internal sealed record ModelInspection(string Path, ModelFileInfo Info, string? MtpSidecar, string? DFlashSidecar, string? VisionSidecar)
{
    internal static ModelInspection Open(string path, CancellationToken token)
    {
        path = System.IO.Path.GetFullPath(path);
        var info = ModelFileInspector.Read(path, token);
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (!info.IsPrimary || (info.Format, ext) is not ((ModelFormat.Gguf, ".gguf") or (ModelFormat.Strata, ".strata")))
            throw new InvalidDataException("본 모델에 해당하는 GGUF 또는 Strata 파일을 선택하세요.");

        string directory = System.IO.Path.GetDirectoryName(path)!;
        string stem = System.IO.Path.GetFileNameWithoutExtension(path);
        string? mtp = info.IsInkling && info.Format == ModelFormat.Gguf && !info.Has(ModelFeatures.Mtp)
            ? FindSidecar(directory, ModelFeatures.Mtp, token, "mtp.safetensors")
            : null;
        string? dflash = info.IsInkling && !info.Has(ModelFeatures.DFlash2)
            ? FindSidecar(directory, ModelFeatures.DFlash2, token, "dflash2.safetensors", "Inkling-2-Mini-DFlash2.safetensors")
            : null;
        string? vision = info.Has(ModelFeatures.Vision)
            ? null
            : FindSidecar(directory, ModelFeatures.Vision, token,
                info.IsInkling ? "Inkling-2-Mini-Vision-v2.strata" : $"mmproj-{stem}.gguf",
                $"{stem}.mmproj.gguf", $"mmproj-{stem}.gguf");
        return new(path, info, mtp, dflash, vision);
    }

    internal LocalModel Select(DraftChoice choice, string? manualDraft, string? manualVision)
    {
        var (draft, path) = choice switch
        {
            DraftChoice.Off => (DraftMode.Off, null),
            DraftChoice.MtpFile => (DraftMode.Mtp, manualDraft),
            DraftChoice.DFlash2File => (DraftMode.DFlash2, manualDraft),
            _ when Info.Has(ModelFeatures.DFlash2) => (DraftMode.DFlash2, null),
            _ when DFlashSidecar is not null => (DraftMode.DFlash2, DFlashSidecar),
            _ when Info.Has(ModelFeatures.Mtp) => (DraftMode.Mtp, null),
            _ when MtpSidecar is not null => (DraftMode.Mtp, MtpSidecar),
            _ => (DraftMode.Off, null)
        };
        string? vision = manualVision ?? VisionSidecar;
        return new(Path, Info, choice, manualDraft, manualVision, draft, path,
            Info.Has(ModelFeatures.Vision) || vision is not null, vision);
    }

    internal static void ValidateSidecar(string path, string modelPath, ModelFeatures role, CancellationToken token)
    {
        if (string.Equals(path, modelPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("본 모델과 별도로 저장된 파일을 선택하세요.");
        var file = ModelFileInspector.Read(path, token);
        if (file.IsPrimary || !file.Has(role))
            throw new InvalidDataException(role switch
            {
                ModelFeatures.Mtp => "MTP 또는 D-Spark 가중치가 들어 있는 보조 파일을 선택하세요.",
                ModelFeatures.DFlash2 => "DFlash2 가중치가 들어 있는 보조 파일을 선택하세요.",
                _ => "비전 프로젝터가 들어 있는 GGUF 또는 Strata 보조 파일을 선택하세요."
            });
    }

    private static string? FindSidecar(string directory, ModelFeatures role, CancellationToken token, params string[] names)
    {
        foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = System.IO.Path.Combine(directory, name);
            if (!File.Exists(path))
                continue;
            try
            {
                var info = ModelFileInspector.Read(path, token);
                if (!info.IsPrimary && info.Has(role))
                    return path;
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                // Ignore an invalid auto-detected candidate. A manually selected file shows its error.
            }
        }
        return null;
    }

    internal static bool IsReadError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or
              System.Text.Json.JsonException or System.Text.DecoderFallbackException or
              ZstdSharp.ZstdException;
}
