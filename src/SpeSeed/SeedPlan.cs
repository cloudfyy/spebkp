using System.Globalization;
using SpeBackup;

namespace SpeSeed;

internal sealed record SeedFolder(string Name, string? ParentPath)
{
    public string Path => ParentPath is null ? Name : $"{ParentPath}/{Name}";
}

internal sealed record SeedFile(string Name, string ParentPath, long Bytes)
{
    public string Path => $"{ParentPath}/{Name}";
}

internal sealed record SeedPlan(string RunId, IReadOnlyList<SeedFolder> Folders, IReadOnlyList<SeedFile> Files)
{
    private const int KiB = 1024;
    internal const int MiB = KiB * KiB;
    internal const long GiB = 1024L * MiB;
    internal const long MaximumTotalBytes = 180L * 256 * KiB + 15L * 8 * MiB + 4L * 128 * MiB + GiB;

    public long TotalBytes => Files.Sum(file => file.Bytes);

    public static SeedPlan Create(Random random)
    {
        var runId = Format.NewId();
        var root = new SeedFolder($"spe-seed-{runId}", null);
        var folders = new List<SeedFolder> { root };
        for (var index = 0; index < 12; index++)
        {
            var name = FormattableString.Invariant($"dir-{index:D2}-{random.Next(0x1000000):x6}");
            var parent = index < 6 ? root : folders[random.Next(1, 7)];
            folders.Add(new SeedFolder(name, parent.Path));
        }

        var files = new List<SeedFile>(200);
        for (var index = 0; index < 200; index++)
        {
            long bytes = index switch
            {
                0 => 32 * KiB,
                < 180 => random.Next(32 * KiB, 256 * KiB + 1),
                < 195 => random.Next(MiB, 8 * MiB + 1),
                < 199 => random.Next(32 * MiB, 128 * MiB + 1),
                _ => GiB
            };
            var parent = folders[index < 12 ? index + 1 : random.Next(1, folders.Count)];
            files.Add(new SeedFile(FormattableString.Invariant($"sample-{index + 1:D3}.bin"), parent.Path, bytes));
        }
        return new SeedPlan(runId, folders, files);
    }

    public string Tag(ItemKind kind, int index) => FormatTag(RunId, kind, index);

    public static string ColumnProbeTag(string runId) => FormatTag(runId, ItemKind.Folder, 999);

    private static string FormatTag(string runId, ItemKind kind, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"seed-{runId}-{kind.ToString().ToLowerInvariant()}-{index:D3}");
}
