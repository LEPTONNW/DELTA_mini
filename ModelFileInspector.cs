using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using ZstdSharp;

namespace DELTA_mini;

[Flags]
internal enum ModelFeatures
{
    None = 0,
    Mtp = 1,
    DFlash2 = 2,
    Vision = 4
}

internal enum ModelFormat { Gguf, Strata, Safetensors, DFlash2Pack }

internal sealed record ModelFileInfo(
    ModelFormat Format, string Architecture, ModelFeatures Features, bool IsPrimary = true,
    bool NeedsUnifiedLoader = false, bool ManifestUnavailable = false)
{
    internal bool IsInkling => Architecture is "inkling2" or "inkling2_loop";
    internal bool Has(ModelFeatures feature) => (Features & feature) != 0;
}

internal static class ModelFileInspector
{
    private const int MaxManifestBytes = 64 * 1024 * 1024;
    private const int MaxGgufHeaderBytes = 128 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static ModelFileInfo Read(string path, CancellationToken token = default)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Utf8);
        Span<byte> signature = stackalloc byte[8];
        stream.ReadExactly(signature);
        if (signature[..4].SequenceEqual("GGUF"u8))
            return ReadGguf(reader, BinaryPrimitives.ReadUInt32LittleEndian(signature[4..]), token);
        if (signature.SequenceEqual("STRATA\0\u0001"u8))
            return ReadStrata(reader);
        if (signature[..4].SequenceEqual("DF2P"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(signature[4..]) == 1 && stream.Length >= 12)
            return new(ModelFormat.DFlash2Pack, "", ModelFeatures.DFlash2, IsPrimary: false);
        if (Path.GetExtension(path).Equals(".safetensors", StringComparison.OrdinalIgnoreCase))
            return ReadSafetensors(reader, BinaryPrimitives.ReadUInt64LittleEndian(signature));
        throw new InvalidDataException("지원되는 모델 파일 헤더를 찾을 수 없습니다.");
    }

    private static ModelFileInfo ReadGguf(BinaryReader reader, uint version, CancellationToken token)
    {
        if (version is not (2 or 3))
            throw new InvalidDataException($"지원하지 않는 GGUF 헤더 버전입니다 ({version}).");

        Stream stream = reader.BaseStream;
        ulong tensorCount = reader.ReadUInt64();
        ulong metadataCount = reader.ReadUInt64();
        if (tensorCount == 0 || tensorCount > 1_000_000 || metadataCount > 100_000)
            throw new InvalidDataException("GGUF의 텐서 또는 메타데이터 개수가 올바르지 않습니다.");

        string arch = "";
        string kind = "";
        bool isSplit = false;
        bool nextn = false;
        for (ulong i = 0; i < metadataCount; i++)
        {
            token.ThrowIfCancellationRequested();
            string key = ReadGgufString(reader);
            uint type = reader.ReadUInt32();
            if (type == 8 && key is ("general.architecture" or "general.type"))
            {
                string value = ReadGgufString(reader).ToLowerInvariant();
                if (key == "general.architecture")
                    arch = value;
                else
                    kind = value;
            }
            else if (key == "split.count" && type == 2)
                isSplit = reader.ReadUInt16() > 1;
            else if (key.EndsWith(".nextn_predict_layers", StringComparison.Ordinal) && type == 4)
                nextn = reader.ReadUInt32() > 0;
            else if (type == 9)
            {
                uint itemType = reader.ReadUInt32();
                ulong count = reader.ReadUInt64();
                if (itemType == 8)
                {
                    if (count > 2_000_000)
                        throw new InvalidDataException("GGUF 문자열 배열이 너무 큽니다.");
                    for (ulong j = 0; j < count; j++)
                    {
                        if (j % 4096 == 0)
                            token.ThrowIfCancellationRequested();
                        Skip(reader, reader.ReadUInt64());
                    }
                }
                else
                {
                    uint width = GgufValueSize(itemType);
                    if (count > MaxGgufHeaderBytes / width)
                        throw new InvalidDataException("GGUF 메타데이터 배열이 너무 큽니다.");
                    Skip(reader, width * count);
                }
            }
            else
                Skip(reader, type == 8 ? reader.ReadUInt64() : GgufValueSize(type));
        }

        ModelFeatures features = isSplit && nextn ? ModelFeatures.Mtp : ModelFeatures.None;
        for (ulong i = 0; i < tensorCount; i++)
        {
            token.ThrowIfCancellationRequested();
            string name = ReadGgufString(reader);
            uint dimensions = reader.ReadUInt32();
            if (dimensions is 0 or > 4)
                throw new InvalidDataException("GGUF 텐서 차원이 올바르지 않습니다.");
            Skip(reader, dimensions * 8 + 12); // Shape, tensor type, and relative weight offset.
            features |= TensorFeatures(name);
        }

        bool visionShard = arch is "clip" or "mmproj" || kind is "mmproj" or "projector";
        bool mtpShard = arch is "dspark" or "mtp" or "inkling2_dspark" ||
                        arch.EndsWith("_mtp", StringComparison.Ordinal) || arch.EndsWith("-mtp", StringComparison.Ordinal) ||
                        kind == "mtp";
        bool dflashShard = arch is "dflash" or "dflash2" || kind is "dflash" or "dflash2";
        if (visionShard)
            features |= ModelFeatures.Vision;
        if (mtpShard)
            features |= ModelFeatures.Mtp;
        if (dflashShard)
            features |= ModelFeatures.DFlash2;
        if (string.IsNullOrEmpty(arch) || stream.Position >= stream.Length)
            throw new InvalidDataException("GGUF 모델 정보 또는 가중치가 없습니다.");
        return new(ModelFormat.Gguf, arch, features,
            IsPrimary: !(visionShard || mtpShard || dflashShard || kind == "adapter"));
    }

    private static ModelFileInfo ReadStrata(BinaryReader reader)
    {
        uint flags = reader.ReadUInt32();
        ushort profile = reader.ReadUInt16();
        ushort sectionCount = reader.ReadUInt16();
        if (sectionCount != 6 || reader.BaseStream.Length < 4096)
            throw new InvalidDataException("Strata 섹션 헤더가 올바르지 않습니다.");

        reader.BaseStream.Position = 0;
        byte[] frame = reader.ReadBytes(4096);
        var sections = ReadSectionTable(frame, 16, 4096, reader.BaseStream.Length, out var manifestOutside) ??
                       ReadSectionTable(frame, 32, 16384, reader.BaseStream.Length, out manifestOutside);
        if (sections is null)
            throw new InvalidDataException("Strata 섹션 범위가 올바르지 않습니다.");

        bool isVision = profile == 3;
        bool rawExperts = false;
        var directory = sections[3];
        if (!isVision && (flags & 0xff) == 1 && directory.Length >= 32)
        {
            // Expert entries put the gate/up and down codec IDs at bytes 2 and 3.
            reader.BaseStream.Position = directory.Offset;
            Span<byte> entry = stackalloc byte[4];
            reader.BaseStream.ReadExactly(entry);
            rawExperts = entry[2] == 20 || entry[3] == 20;
        }

        var manifest = sections[0];
        if (manifest.Length == 0 || manifestOutside)
        {
            // A few older Inkling packs omit their manifest and rely on the engine fallback.
            return new(ModelFormat.Strata, "", isVision ? ModelFeatures.Vision : ModelFeatures.None,
                !isVision && profile != 2, rawExperts, ManifestUnavailable: true);
        }
        if (manifest.Length > MaxManifestBytes)
            throw new InvalidDataException("Strata 매니페스트가 너무 큽니다.");

        reader.BaseStream.Position = manifest.Offset;
        byte[] compressed = reader.ReadBytes((int)manifest.Length);
        using var decompressor = new Decompressor();
        using var json = JsonDocument.Parse(decompressor.Unwrap(compressed, MaxManifestBytes).ToArray());
        JsonElement root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Strata 매니페스트의 형식이 올바르지 않습니다.");
        string arch = GetString(root, "arch") ?? GetString(root, "model_type") ?? "";
        arch = arch.ToLowerInvariant();
        isVision |= arch.EndsWith("_vision", StringComparison.Ordinal);
        bool isMtp = arch.EndsWith("_mtp", StringComparison.Ordinal) || arch.EndsWith("_dspark", StringComparison.Ordinal);
        bool isDFlash = arch is "dflash2" or "dflash";
        ModelFeatures features = isVision ? ModelFeatures.Vision : ModelFeatures.None;
        if (isMtp || HasEntries(root, "dspark_tensors") || HasEntries(root, "mtp_tensors"))
            features |= ModelFeatures.Mtp;
        if (isDFlash || HasEntries(root, "dflash2_tensors"))
            features |= ModelFeatures.DFlash2;
        if (HasEntries(root, "vision_tensors"))
            features |= ModelFeatures.Vision;
        return new(ModelFormat.Strata, arch, features, !(isVision || isMtp || isDFlash || profile == 2), rawExperts);
    }

    private static (long Offset, long Length)[]? ReadSectionTable(
        ReadOnlySpan<byte> frame, int start, int alignment, long fileSize, out bool manifestOutside)
    {
        manifestOutside = false;
        var sections = new (long Offset, long Length)[6];
        for (int i = 0; i < sections.Length; i++)
        {
            var entry = frame.Slice(start + 64 * i, 64);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(entry);
            long size = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry[48..]) != i ||
                size < 0 || (size > 0 && (offset < alignment || offset % alignment != 0 || offset > fileSize)))
                return null;
            if (size > 0 && size > fileSize - offset)
            {
                if (i != 0 || offset != fileSize)
                    return null;
                manifestOutside = true;
            }
            sections[i] = (offset, size);
        }
        long end = alignment;
        foreach (var section in sections.Where(s => s.Length > 0).OrderBy(s => s.Offset))
        {
            if (section.Offset < end)
                return null;
            end = section.Offset + section.Length;
        }
        return sections.Any(s => s.Length > 0) ? sections : null;
    }

    private static ModelFileInfo ReadSafetensors(BinaryReader reader, ulong jsonLength)
    {
        if (jsonLength == 0 || jsonLength > MaxManifestBytes || jsonLength >= (ulong)reader.BaseStream.Length - 8)
            throw new InvalidDataException("Safetensors 헤더 크기가 올바르지 않습니다.");
        using var json = JsonDocument.Parse(reader.ReadBytes((int)jsonLength));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Safetensors 헤더의 형식이 올바르지 않습니다.");
        var features = ModelFeatures.None;
        if (root.TryGetProperty("__metadata__", out var metadata) &&
            GetString(metadata, "format")?.StartsWith("strata-dflash2", StringComparison.Ordinal) == true)
            features |= ModelFeatures.DFlash2;
        foreach (var tensor in root.EnumerateObject())
            features |= TensorFeatures(tensor.Name);
        if (root.TryGetProperty("candidate_selector.hidden_projection.weight", out _) &&
            root.TryGetProperty("fc.weight", out _) && root.TryGetProperty("hidden_norm.weight", out _))
            features |= ModelFeatures.DFlash2;
        if (root.TryGetProperty("fuse_weight", out _) &&
            root.TryGetProperty("layers.0.dflare_norm.weight", out _) &&
            root.TryGetProperty("layers.0.self_attn.k_proj_ctx.weight", out _))
            features |= ModelFeatures.Mtp;
        return new(ModelFormat.Safetensors, "", features, IsPrimary: false);
    }

    private static ModelFeatures TensorFeatures(string name)
    {
        if (name.Contains(".nextn.", StringComparison.Ordinal) ||
            name.StartsWith("mtp.", StringComparison.Ordinal) || name.StartsWith("model.mtp.", StringComparison.Ordinal) ||
            name.StartsWith("dspark.", StringComparison.Ordinal))
            return ModelFeatures.Mtp;
        if (name.StartsWith("dflash2.", StringComparison.Ordinal) || name.StartsWith("model.dflash2.", StringComparison.Ordinal))
            return ModelFeatures.DFlash2;
        if (name.StartsWith("vision_tower.", StringComparison.Ordinal) ||
            name.StartsWith("vision_model.", StringComparison.Ordinal) ||
            name.StartsWith("visual.", StringComparison.Ordinal) ||
            name.StartsWith("model.visual.", StringComparison.Ordinal) ||
            name.StartsWith("v.patch_embd.", StringComparison.Ordinal))
            return ModelFeatures.Vision;
        return ModelFeatures.None;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasEntries(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0;

    private static string ReadGgufString(BinaryReader reader)
    {
        ulong length = reader.ReadUInt64();
        if (length > 64 * 1024 || length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position))
            throw new InvalidDataException("GGUF 문자열 길이가 올바르지 않습니다.");
        return Utf8.GetString(reader.ReadBytes((int)length));
    }

    private static void Skip(BinaryReader reader, ulong count)
    {
        long end = Math.Min(reader.BaseStream.Length, MaxGgufHeaderBytes);
        if (reader.BaseStream.Position > end || count > (ulong)(end - reader.BaseStream.Position))
            throw new InvalidDataException("GGUF 헤더가 잘렸거나 너무 큽니다.");
        reader.BaseStream.Position += (long)count;
    }

    private static uint GgufValueSize(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => throw new InvalidDataException($"알 수 없는 GGUF 메타데이터 형식입니다 ({type}).")
    };
}
