namespace DownloadManager;

internal sealed partial class Transfers
{
    internal static string ProfileSiteFor(Package package, DownloadFile file) =>
        ProfileSite(file.GoFileFolder) ?? ProfileSite(package.SourceFor(file)) ?? ProfileSite(file.Url);

    private static string ProfileSite(Uri address)
    {
        if (address is not { IsAbsoluteUri: true, Scheme: "http" or "https" or "ftp", IdnHost.Length: > 0 })
            return null;
        string site = address.IdnHost.TrimEnd('.').ToLowerInvariant();
        return site.StartsWith("www.", StringComparison.Ordinal) ? site.Substring(4) : site;
    }

    private sealed class SiteTransferActivity
    {
        private readonly HashSet<Work> readingFiles = new();

        internal IDisposable BeginRead(Work work)
        {
            lock (readingFiles)
            {
                readingFiles.Add(work);
                work.File.ActivePayloadConnections++;
                if (work.Site != null)
                    foreach (var transfer in readingFiles)
                        ConnectionLimits.Remember(transfer.ObservedConnections,
                            new ConnectionLimits(readingFiles.Count, transfer.File.ActivePayloadConnections));
            }
            return new PayloadRead(this, work);
        }

        private void EndRead(Work work)
        {
            lock (readingFiles)
            {
                work.File.ActivePayloadConnections--;
                if (work.File.ActivePayloadConnections == 0) readingFiles.Remove(work);
            }
        }

        private sealed class PayloadRead(SiteTransferActivity activity, Work work) : IDisposable
        {
            public void Dispose() => activity.EndRead(work);
        }
    }
}
