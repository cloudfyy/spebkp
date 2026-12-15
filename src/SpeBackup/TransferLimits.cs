using System.Globalization;

namespace SpeBackup;

internal sealed record TransferLimits(int Concurrency, long MaxScratchBytes)
{
    public static readonly TransferLimits Serial = new(1, long.MaxValue);

    public static TransferLimits FromEnvironment(ScratchDisk disk)
    {
        var concurrency = Read("SPE_TRANSFER_CONCURRENCY", 1, 8);
        var capacity = disk.Capacity;
        var budget = Read("SPE_TRANSFER_MAX_BYTES", capacity, long.MaxValue);
        return new TransferLimits((int)concurrency, Math.Min(budget, capacity));
    }

    public void CheckFileSize(long length)
    {
        if (length > MaxScratchBytes)
            throw new ToolException("A file exceeds the active scratch budget. Check the data disk and SPE_TRANSFER_MAX_BYTES.");
    }

    public async Task RunAsync<T>(
        IEnumerable<T> items, Func<T, long> length, Func<T, string>? scratchKey,
        Func<T, CancellationToken, ValueTask> process, CancellationToken ct)
    {
        List<T> batch = new(Concurrency);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct };
        foreach (var item in items)
        {
            var size = length(item);
            CheckFileSize(size);
            var key = scratchKey?.Invoke(item);
            if (batch.Count == Concurrency || size > MaxScratchBytes - bytes || (key is not null && keys.Contains(key)))
            {
                await Parallel.ForEachAsync(batch, options, process);
                batch.Clear();
                keys.Clear();
                bytes = 0;
            }
            batch.Add(item);
            bytes += size;
            if (key is not null)
                keys.Add(key);
        }
        if (batch.Count > 0)
            await Parallel.ForEachAsync(batch, options, process);
    }

    private static long Read(string name, long fallback, long maximum)
    {
        var setting = Environment.GetEnvironmentVariable(name);
        if (setting is null)
            return fallback;
        if (long.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= maximum)
            return value;
        throw new ToolException($"{name} must be a positive integer no greater than {maximum.ToString(CultureInfo.InvariantCulture)}.");
    }
}
