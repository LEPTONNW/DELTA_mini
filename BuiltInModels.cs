using System.IO;

namespace DELTA_mini;

internal sealed record ModelAsset(string Label, string FileName, Uri Address, long Size, string Sha256)
{
    internal string PathIn(string directory) => Path.Combine(directory, FileName);

    internal bool IsInstalled(string directory) => new FileInfo(PathIn(directory)) is { Exists: true } file && file.Length == Size;

    internal long PartialBytes(string directory)
    {
        var file = new FileInfo(PathIn(directory) + ".part");
        return file.Exists && file.Length <= Size ? file.Length : 0;
    }
}

internal sealed record BuiltInModel(string Name, ModelAsset Checkpoint, bool HasEmbeddedDSpark)
{
    public string FilePath => Checkpoint.PathIn(BuiltInModels.Directory);
    public string Details => $"{FilePath}{Environment.NewLine}Strata · {Checkpoint.Size / 1e9:0.00} GB";
    internal IReadOnlyList<DraftOption> DraftOptions => HasEmbeddedDSpark
        ? [new(DraftMode.DFlash2), new(DraftMode.Mtp), DraftOption.Off]
        : [new(DraftMode.DFlash2), DraftOption.Off];

    internal ModelAsset[] AssetsFor(DraftMode draft) => draft == DraftMode.DFlash2
        ? [Checkpoint, BuiltInModels.DFlash2, BuiltInModels.Vision]
        : [Checkpoint, BuiltInModels.Vision];
}

internal static class BuiltInModels
{
    private const string IqRelease = "RoundRobin237/Inkling-2-Mini-GSQ-RCO-Heretic-ARA/resolve/acbbd9aa87f41d38cc9f867d1369684bba3ae3b0";
    private const string SqRelease = "RoundRobin237/Inkling-2-Mini-SQ-10-15-20-Heretic-ARA/resolve/e1a0d40941f7771bd788366b3c414076fe522fb9";

    internal static string Directory => Path.Combine(AppContext.BaseDirectory, "models");

    internal static readonly ModelAsset DFlash2 = new("DFlash2", "dflash2.safetensors",
        new Uri("https://huggingface.co/strata-engine/Inkling-2-Mini-DFlash2/resolve/04ecd36faef74e696f0a7b6b3c119264442a6234/Inkling-2-Mini-DFlash2-mix.safetensors"),
        551600700, "cf7dbb08560dfd99544af0cdbab2915406fc571f516b19aff0fe113b9458d387");

    internal static readonly ModelAsset Vision = new("비전 모델", "Inkling-2-Mini-Vision-v2.strata",
        new Uri("https://huggingface.co/strata-engine/Inkling-2-Mini-Strata/resolve/5623ceb47d7a01db827460ce1c23e7818a75661b/Inkling-2-Mini-Vision-v2.strata"),
        636551168, "34a176505276729b58744fc9ee40a5005bbff9a590d8e1f7dbe82baf33ef07d5");

    internal static readonly IReadOnlyList<BuiltInModel> All =
    [
        Create("IQ2", IqRelease, "Inkling-2-Mini-IQ2_S-Heretic-ARA.strata",
            10534789207, "b6e57e9be0c83830da2a901f7ca1798a53f23978ef5077d44c7b62f11575defa"),
        Create("IQ3", IqRelease, "Inkling-2-Mini-IQ3_S-Heretic-ARA.strata",
            12819070976, "460b7686b84e2fd5cd56db353c46e29c4664e0de7bb14990923d4366f3f460e5"),
        Create("SQ10", SqRelease, "Inkling-2-Mini-Local-SQ-10-ARA.strata",
            10475679744, "2a3e52bf1825707189073d20e11986cbcabed008f24ef44f3c47565c6de89948", hasEmbeddedDSpark: true),
        Create("SQ15", SqRelease, "Inkling-2-Mini-Local-SQ-15-ARA.strata",
            14352482304, "ee3d58232e99146375edb57dc9e18d205c3f39fa62c070d30b70170f820bb81a", hasEmbeddedDSpark: true),
        Create("SQ20", SqRelease, "Inkling-2-Mini-Local-SQ-20-ARA.strata",
            19350822912, "7a32a615b2d4f7983ec59456ab4ec842295c5aea6851f9c2adfd292bee3633f0", hasEmbeddedDSpark: true)
    ];

    private static BuiltInModel Create(string profile, string release, string fileName, long size, string sha256, bool hasEmbeddedDSpark = false) =>
        new($"Inkling-2-Mini-{profile}", new ModelAsset("본 모델", fileName,
            new Uri($"https://huggingface.co/{release}/{fileName}"), size, sha256), hasEmbeddedDSpark);
}
