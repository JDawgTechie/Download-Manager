using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static bool IsRealDebridTorrentId(string id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z');

    internal async Task<IReadOnlyList<Package>> QueueRealDebridTransfer(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider != RealDebrid || !account.Enabled || string.IsNullOrWhiteSpace(account.Name))
            throw new InvalidDataException("Choose an enabled Real-Debrid account.");

        bool upload = source.IsFile && Path.GetExtension(source.LocalPath).Equals(".torrent", StringComparison.OrdinalIgnoreCase);
        bool magnet = source.Scheme == "magnet" && source.Query.Split('&').Any(part =>
            part.TrimStart('?').StartsWith("xt=urn:btih:", StringComparison.OrdinalIgnoreCase));
        if (!upload && !magnet)
            throw new InvalidDataException("Enter a BitTorrent magnet link or choose a torrent file.");

        string bearer = await RealDebridToken(account, token);
        var (row, _) = await RequestRealDebridTorrent(upload ? HttpMethod.Put : HttpMethod.Post,
            upload ? "torrents/addTorrent" : "torrents/addMagnet", account, bearer, token,
            upload ? () => new StreamContent(File.OpenRead(source.LocalPath)) :
                () => new FormUrlEncodedContent(new Dictionary<string, string> { ["magnet"] = source.AbsoluteUri }));
        string id = Get(row, "id");
        if (!IsRealDebridTorrentId(id))
            throw new InvalidDataException("Real-Debrid did not return an ID for this torrent.");

        string name = upload ? Path.GetFileName(source.LocalPath) : "Real-Debrid torrent";
        var package = new Package { Name = name, Source = source, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = source, RequiresAccount = true, RealDebridAccountName = account.Name,
            RealDebridPendingTorrentId = id
        });
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    internal async Task<CloudTransferResult[]> PollRealDebridTransfers(string[] ids, SavedAccount account, CancellationToken token)
    {
        string bearer = await RealDebridToken(account, token);
        var results = new List<CloudTransferResult>();
        foreach (string id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!IsRealDebridTorrentId(id))
            {
                results.Add(new CloudTransferResult(id, "The saved Real-Debrid torrent ID is invalid.", null));
                continue;
            }

            var (row, acceptedBearer) = await RequestRealDebridTorrent(HttpMethod.Get, "torrents/info/" + id, account, bearer, token);
            bearer = acceptedBearer;
            if (row == null)
            {
                results.Add(new CloudTransferResult(id, "Real-Debrid no longer lists this torrent.", null));
                continue;
            }

            if (Get(row, "id") != id)
            {
                results.Add(new CloudTransferResult(id, "Real-Debrid returned a different torrent ID.", null));
                continue;
            }

            switch (Get(row, "status"))
            {
                case "waiting_files_selection":
                    (_, bearer) = await RequestRealDebridTorrent(HttpMethod.Post, "torrents/selectFiles/" + id, account, bearer, token,
                        () => new FormUrlEncodedContent(new Dictionary<string, string> { ["files"] = "all" }), readBody: false);
                    break;
                case "downloaded":
                    var files = new List<DownloadFile>();
                    AddRealDebridTorrentFiles(files, row, id, account, bearer, new HashSet<Uri>());
                    results.Add(files.Count > 0 ? new CloudTransferResult(id, null, files) :
                        new CloudTransferResult(id, "Real-Debrid has no download links for this torrent yet.", null));
                    break;
                case "magnet_error" or "error" or "virus" or "dead":
                    results.Add(new CloudTransferResult(id, "Check this torrent's status in Real-Debrid.", null));
                    break;
            }
        }
        return results.ToArray();
    }

    private async Task<(Dictionary<string, object> Row, string Bearer)> RequestRealDebridTorrent(HttpMethod method, string path,
        SavedAccount account, string bearer, CancellationToken token, Func<HttpContent> createBody = null, bool readBody = true)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(RealDebridApi, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            request.Content = createBody?.Invoke();
            using var response = await SendForHeaders(request, token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                bearer = await RealDebridToken(account, token, rejectedToken: bearer);
                continue;
            }
            if (method == HttpMethod.Get && response.StatusCode == HttpStatusCode.NotFound) return (null, bearer);
            response.EnsureSuccessStatusCode();
            if (!readBody) return (null, bearer);

            object result = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(await ReadText(response.Content, token));
            var row = result as Dictionary<string, object>;
            if (row == null && result is IList { Count: 1 } entries) row = entries[0] as Dictionary<string, object>;
            return (row ?? throw new InvalidDataException("Real-Debrid returned an invalid torrent response."), bearer);
        }
        throw new InvalidDataException("Real-Debrid did not accept the saved authorization.");
    }
}
