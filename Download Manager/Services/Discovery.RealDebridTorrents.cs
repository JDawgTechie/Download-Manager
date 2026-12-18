using System.Collections;
using System.Globalization;
using System.IO;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal static bool IsRealDebridTorrents(Uri source) => IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 &&
        source.Host is (RealDebrid or "www.real-debrid.com") &&
        source.AbsolutePath.TrimEnd('/') == "/torrents" && source.Query.Length == 0;

    private static bool IsRealDebridTorrentLink(Uri link) =>
        RealDebridTransferAddress(link) && RealDebridDirectPath.IsMatch(link.AbsolutePath);

    private async Task<Package> DiscoverRealDebridTorrents(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account?.Provider != RealDebrid || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose a saved Real-Debrid account to find its completed torrents.");

        var package = new Package { Source = source, Destination = destination, Name = "Real-Debrid Torrents", Account = account };
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenLinks = new HashSet<Uri>();
        string bearer = await RealDebridToken(account, token);
        const int pageSize = 100;
        for (long offset = 0; ;)
        {
            var api = new Uri(RealDebridApi, string.Format(CultureInfo.InvariantCulture, "torrents?offset={0}&limit={1}", offset, pageSize));
            var (rows, total) = await ReadRealDebridListPage(api, bearer, token);
            if (rows == null)
            {
                bearer = await RealDebridToken(account, token, rejectedToken: bearer);
                (rows, total) = await ReadRealDebridListPage(api, bearer, token);
            }
            if (rows == null) throw new InvalidDataException("Real-Debrid did not accept the saved authorization.");

            int newRows = 0;
            foreach (var row in rows.OfType<Dictionary<string, object>>())
            {
                string id = Get(row, "id");
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id)) continue;
                newRows++;
                if (Get(row, "status") == "downloaded")
                    AddRealDebridTorrentFiles(package.Files, row, id, account, bearer, seenLinks);
            }

            offset += rows.Count;
            if (total.HasValue ? offset >= total : rows.Count < pageSize) break;
            if (newRows == 0) throw new InvalidDataException("Real-Debrid repeated a torrent page before the end of the list.");
        }
        if (package.Files.Count == 0) throw new InvalidDataException("Real-Debrid did not list any completed torrent downloads.");
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private static void AddRealDebridTorrentFiles(List<DownloadFile> files, Dictionary<string, object> row,
        string id, SavedAccount account, string bearer, HashSet<Uri> seenLinks)
    {
        if (!row.TryGetValue("links", out var value) || value is not IList links) return;
        string torrentName = Get(row, "filename") ?? id;
        for (int index = 0; index < links.Count; index++)
        {
            if (links[index] is not string text || !Uri.TryCreate(text, UriKind.Absolute, out var supplied) || !IsWeb(supplied) ||
                !supplied.IsDefaultPort || !IsRealDebridDownloadHost(supplied) || supplied.UserInfo.Length != 0)
                continue;
            Uri link = new UriBuilder(supplied) { Scheme = Uri.UriSchemeHttps, Port = -1, Fragment = "" }.Uri;
            if (!IsRealDebridTorrentLink(link) || Uri.UnescapeDataString(link.AbsoluteUri).Contains(bearer) || !seenLinks.Add(link))
                continue;

            string name = link.Segments.Length > 3 ? Uri.UnescapeDataString(link.Segments.Last()) : "";
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\'))
                name = links.Count == 1 ? torrentName : $"{torrentName} ({index + 1})";
            files.Add(new DownloadFile
            {
                Name = name, Category = FileNames.Category(name), Url = link, RequiresAccount = true,
                RealDebridAccountName = account.Name, RealDebridTorrent = new RealDebridTorrentLink(id, name)
            });
        }
    }

    internal async Task<(RealDebridDownload Download, long? Size)> PrepareRealDebridTorrentDownload(DownloadFile file,
        SavedAccount account, CancellationToken token)
    {
        EnsureRealDebridTransferAccount(file, account);
        if (file.RealDebridTorrent == null || !IsRealDebridTorrentLink(file.Url))
            throw new InvalidDataException("The saved Real-Debrid torrent link is invalid.");
        var prepared = await PrepareRealDebridLinks(file.Url, account, token);
        if (prepared.Count != 1)
            throw new InvalidDataException("Real-Debrid returned several files for this torrent link. Find them in its download history.");
        return prepared[0];
    }
}
