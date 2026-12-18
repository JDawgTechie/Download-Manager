using System.Collections;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static bool IsAllDebridMagnetHost(Uri source) =>
        IsWeb(source) && source.IsDefaultPort && source.UserInfo.Length == 0 &&
        (source.Host.StartsWith("www.", StringComparison.Ordinal) ? source.Host.Substring(4) : source.Host)
            is AllDebrid or "alldebrid.fr" or "alldebrid.org" or "alldebrid.it" or "alldebrid.de" or "alldebrid.es";

    private static long? AllDebridMagnetId(Uri source)
    {
        const string prefix = "/getMagnet/";
        string path = source.AbsolutePath.TrimEnd('/');
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(path.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
            id > 0 ? id : null;
    }

    internal static bool IsAllDebridMagnetPage(Uri source) => IsAllDebridMagnetHost(source) &&
        (source.AbsolutePath.TrimEnd('/') == "/magnets" || AllDebridMagnetId(source).HasValue);

    internal static bool IsAllDebridMagnetFile(Uri source) =>
        IsAllDebridMagnetHost(source) && source.Query.Length == 0 && source.Fragment.Length == 0 &&
        source.AbsolutePath.StartsWith("/f/", StringComparison.Ordinal) && source.AbsolutePath.Length > 3 &&
        source.AbsolutePath.Skip(3).All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or
            >= '0' and <= '9' or '-' or '_');

    private async Task<IReadOnlyList<Package>> DiscoverAllDebridMagnets(Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        string key = AllDebridKey(account);
        long? requestedId = AllDebridMagnetId(source);
        var rows = await ReadAllDebridMagnetStatus(requestedId, key, token);
        var ready = new Dictionary<long, Dictionary<string, object>>();
        foreach (var row in rows)
        {
            if (Number(row, "id") is long id && id > 0 && (!requestedId.HasValue || requestedId.Value == id) &&
                Number(row, "statusCode") == 4 && !ready.ContainsKey(id))
                ready.Add(id, row);
        }

        var packages = new List<Package>();
        if (requestedId is long requested && ready.TryGetValue(requested, out var magnet) &&
            magnet.TryGetValue("files", out var files) && files is IList)
        {
            var package = BuildAllDebridMagnet(requested, magnet, (IList)files, destination, account, key);
            if (package != null) packages.Add(package);
        }
        else
        {
            var ids = ready.Keys.ToArray();
            for (int offset = 0; offset < ids.Length; offset += 20)
            {
                var batch = ids.Skip(offset).Take(20).ToArray();
                var results = await ReadAllDebridMagnetFiles(batch, key, token);
                var returned = new HashSet<long>();
                foreach (var row in results)
                {
                    if (Number(row, "id") is not long id || !batch.Contains(id) || !returned.Add(id) ||
                        !row.TryGetValue("files", out var tree) || tree is not IList entries)
                        continue;
                    var package = BuildAllDebridMagnet(id, ready[id], entries, destination, account, key);
                    if (package != null) packages.Add(package);
                }
            }
        }

        if (packages.Count == 0)
            throw new InvalidDataException(requestedId.HasValue ? "This AllDebrid magnet has no files ready to download." :
                "AllDebrid did not list any completed magnets with downloadable files.");
        return packages;
    }

    private async Task<Dictionary<string, object>[]> ReadAllDebridMagnetStatus(long? id, string key, CancellationToken token)
    {
        var status = await ReadAllDebridApi("../v4.1/magnet/status", key, token, new Dictionary<string, string>
        {
            [id.HasValue ? "id" : "status"] = id?.ToString(CultureInfo.InvariantCulture) ?? "ready"
        });
        if (!status.TryGetValue("magnets", out var value) || value is not IList rows)
            throw new InvalidDataException("AllDebrid did not return its magnet list.");
        return rows.OfType<Dictionary<string, object>>().ToArray();
    }

    private async Task<Dictionary<string, object>[]> ReadAllDebridMagnetFiles(long[] ids, string key, CancellationToken token)
    {
        var form = new Dictionary<string, string>();
        for (int index = 0; index < ids.Length; index++)
            form["id[" + index.ToString(CultureInfo.InvariantCulture) + "]"] = ids[index].ToString(CultureInfo.InvariantCulture);
        var listing = await ReadAllDebridApi("magnet/files", key, token, form);
        if (!listing.TryGetValue("magnets", out var objects) || objects is not IList rows)
            throw new InvalidDataException("AllDebrid did not return its magnet files.");
        return rows.OfType<Dictionary<string, object>>().ToArray();
    }

    internal async Task<IReadOnlyList<Package>> QueueAllDebridMagnet(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        bool upload = source.IsFile && Path.GetExtension(source.LocalPath).Equals(".torrent", StringComparison.OrdinalIgnoreCase);
        bool magnet = source.Scheme == "magnet" &&
            (HttpUtility.ParseQueryString(source.Query).GetValues("xt") ?? Array.Empty<string>())
                .Any(value => value.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase) && value.Length > 9);
        if (!upload && !magnet) throw new InvalidDataException("Enter a BitTorrent magnet link or choose a torrent file.");

        string key = AllDebridKey(account);
        Dictionary<string, object> response;
        if (upload)
        {
            using var stream = File.OpenRead(source.LocalPath);
            using var content = new MultipartFormDataContent();
            using var torrent = new StreamContent(stream);
            torrent.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
            content.Add(torrent, "files[]", Path.GetFileName(source.LocalPath));
            response = await SendAllDebridApi("magnet/upload/file", key, token, content);
        }
        else
        {
            response = await ReadAllDebridApi("magnet/upload", key, token,
                new Dictionary<string, string> { ["magnets[]"] = source.AbsoluteUri });
        }

        if (!response.TryGetValue(upload ? "files" : "magnets", out var value) ||
            value is not IList { Count: 1 } rows || rows[0] is not Dictionary<string, object> row)
            throw new InvalidDataException("AllDebrid did not return a result for this torrent.");
        if (Map(row, "error") is { } error) throw new InvalidDataException(AllDebridMagnetError(Get(error, "code")));
        if (Number(row, "id") is not long id || id <= 0)
            throw new InvalidDataException("AllDebrid did not return an ID for this torrent.");

        string name = Get(row, "name");
        if (!IsAllDebridName(name) || name == "noname")
            name = upload ? Path.GetFileName(source.LocalPath) : "AllDebrid torrent";
        var package = new Package { Name = name, Source = source, Destination = destination, Account = account };
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = source, Size = Number(row, "size"), RequiresAccount = true,
            AllDebridFile = new AllDebridDownload(account.Name, name, null, MagnetId: id)
        });
        package.SetAccountStatus(AccountState.Connected);
        return new[] { package };
    }

    private static string AllDebridMagnetError(string code) => code switch
    {
        "MAGNET_NO_URI" or "MAGNET_INVALID_URI" => "AllDebrid rejected the magnet link.",
        "MAGNET_INVALID_FILE" => "AllDebrid rejected the torrent file.",
        "MAGNET_MUST_BE_PREMIUM" => "AllDebrid requires a premium account for this torrent.",
        "MAGNET_TOO_MANY_ACTIVE" => "AllDebrid has reached its active torrent limit.",
        _ => "AllDebrid could not submit the torrent."
    };

    private async Task<CloudTransferResult> PollAllDebridMagnet(string resumeId, long id, SavedAccount account,
        string key, CancellationToken token)
    {
        if (id <= 0) return new CloudTransferResult(resumeId, "The saved AllDebrid magnet ID is invalid.", null);
        Dictionary<string, object> magnet;
        try
        {
            var rows = await ReadAllDebridMagnetStatus(id, key, token);
            magnet = rows.FirstOrDefault(row => Number(row, "id") == id);
        }
        catch (AllDebridInvalidMagnetException error)
        {
            return new CloudTransferResult(resumeId, error.Message, null);
        }
        if (magnet == null) return new CloudTransferResult(resumeId, "AllDebrid no longer lists this magnet.", null);
        long? status = Number(magnet, "statusCode");
        if (status is >= 0 and <= 3) return null;
        if (status != 4) return new CloudTransferResult(resumeId, "Check this torrent's status in AllDebrid.", null);

        var tree = magnet;
        if (!tree.TryGetValue("files", out var nodes) || nodes is not IList)
        {
            var rows = await ReadAllDebridMagnetFiles(new[] { id }, key, token);
            tree = rows.FirstOrDefault(row => Number(row, "id") == id);
            nodes = tree != null && tree.TryGetValue("files", out var files) ? files : null;
        }
        var package = nodes is IList entries ? BuildAllDebridMagnet(id, magnet, entries, "", account, key) : null;
        return package == null ? new CloudTransferResult(resumeId, "AllDebrid has no download links for this torrent yet.", null) :
            new CloudTransferResult(resumeId, null, package.Files);
    }

    private static Package BuildAllDebridMagnet(long id, Dictionary<string, object> magnet, IList files,
        string destination, SavedAccount account, string key)
    {
        string name = Get(magnet, "filename");
        var source = new Uri("https://alldebrid.com/getMagnet/" + id.ToString(CultureInfo.InvariantCulture));
        var package = new Package
        {
            Source = source, Name = IsAllDebridName(name) ? name : "AllDebrid Magnet " + id.ToString(CultureInfo.InvariantCulture),
            Destination = destination, Account = account
        };
        AddAllDebridMagnetFiles(package, files, account, key, "", 0, new HashSet<Uri>());
        if (package.Files.Count == 0) return null;
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private static void AddAllDebridMagnetFiles(Package package, IList entries, SavedAccount account, string key,
        string folder, int depth, HashSet<Uri> seen)
    {
        if (depth > 64) throw new InvalidDataException("The AllDebrid magnet has too many nested folders.");
        foreach (var entry in entries.OfType<Dictionary<string, object>>())
        {
            string name = Get(entry, "n");
            if (!IsAllDebridName(name)) continue;
            if (entry.TryGetValue("e", out var children) && children is IList subfolder)
            {
                AddAllDebridMagnetFiles(package, subfolder, account, key, Path.Combine(folder, FileNames.Safe(name)), depth + 1, seen);
                continue;
            }
            if (Number(entry, "s") is not long size || !Uri.TryCreate(Get(entry, "l"), UriKind.Absolute, out var link) ||
                !IsAllDebridMagnetFile(link) || Uri.UnescapeDataString(link.AbsoluteUri).IndexOf(key, StringComparison.Ordinal) >= 0 ||
                !seen.Add(link))
                continue;
            package.Files.Add(new DownloadFile
            {
                Name = name, Category = FileNames.Category(name), Size = size, Url = link, RelativeFolder = folder,
                RequiresAccount = true, AllDebridFile = new AllDebridDownload(account.Name, name, null)
            });
        }
    }
}
