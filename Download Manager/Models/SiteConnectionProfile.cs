namespace DownloadManager;

public readonly record struct ConnectionLimits(int SimultaneousDownloads, int ChunksPerDownload)
{
    internal static ConnectionLimits Initial { get; } = new(1, 1);

    internal ConnectionLimits Validated() =>
        new(Math.Max(1, Math.Min(SimultaneousDownloads, AppSettings.MaximumSimultaneousDownloads)),
            Math.Max(1, Math.Min(ChunksPerDownload, AppSettings.MaximumChunksPerDownload)));

    internal static bool Remember(List<ConnectionLimits> combinations, ConnectionLimits observed)
    {
        if (combinations.Any(existing => Covers(existing, observed))) return false;
        combinations.RemoveAll(existing => Covers(observed, existing));
        combinations.Add(observed);
        return true;
    }

    private static bool Covers(ConnectionLimits first, ConnectionLimits second) =>
        first.SimultaneousDownloads >= second.SimultaneousDownloads &&
        first.ChunksPerDownload >= second.ChunksPerDownload;
}

public sealed class SiteConnectionProfile
{
    public ConnectionLimits Limits { get; set; } = ConnectionLimits.Initial;
    public List<ConnectionLimits> SuccessfulCombinations { get; set; } = new();
}
