using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Danbooru = "danbooru.donmai.us";
    private static readonly Uri DanbooruOrigin = new("https://danbooru.donmai.us/");
    private static readonly Regex DanbooruPath = new(@"\A/posts/(?<id>[0-9]{1,18})/?\z", RegexOptions.CultureInvariant);
    private static readonly SavedHttpPolicy DanbooruReadPolicy = new(Resume: true, Parallel: false, RequestIntervalMilliseconds: 1000);
    private static readonly Regex DanbooruMd5 = new(@"\A[a-fA-F0-9]{32}\z", RegexOptions.CultureInvariant);

    private async Task<object> ReadDanbooru(string path, SavedAccount account, CancellationToken token)
    {
        var address = new Uri(DanbooruOrigin, path);
        RegisterHttpSpacing(address, DanbooruReadPolicy);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        if (account != null)
        {
            string key = account.Secret();
            if (account is not { Enabled: true, Provider: Danbooru } || string.IsNullOrWhiteSpace(account.Name) ||
                account.Name.Contains(':') || string.IsNullOrWhiteSpace(key))
                throw new IOException("Enter your Danbooru username and API key.");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", DavBasic(account.Name, key));
        }
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("Danbooru is limiting requests. Try again later.");
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new IOException($"Danbooru returned HTTP {(int)response.StatusCode}.");
        try { return new JavaScriptSerializer().DeserializeObject(await ReadText(response.Content, token)); }
        catch (ArgumentException) { throw new IOException("Danbooru returned an invalid API response."); }
    }

    private async Task CheckDanbooruAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadDanbooru("profile.json", account, token) as Dictionary<string, object>;
        if (!string.Equals(Get(profile, "name"), account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Danbooru did not accept the saved API credentials.");
        account.EngineStatus = "API account verified";
    }

    private async Task<Package> DiscoverDanbooru(Uri source, string destination, SavedAccount account, bool expandSearch, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Danbooru)) return null;
        string single = DanbooruPath.Match(source.AbsolutePath).Groups["id"].Value;
        var package = new Package { Source = source, Destination = destination, Account = account };
        if (single.Length > 0)
        {
            var item = await ReadDanbooru("posts/" + single + ".json", account, token) as Dictionary<string, object>;
            AddDanbooruPost(package, item, account);
            if (package.Files.Count == 0) throw new IOException("Danbooru did not publish an available original file.");
            package.Name = package.Files[0].Name;
            return package;
        }

        if (!expandSearch || source.AbsolutePath.TrimEnd('/') != "/posts") return null;
        var query = HttpUtility.ParseQueryString(source.Query);
        string tags = query["tags"]?.Trim();
        if (string.IsNullOrEmpty(tags) || tags.Length > 2048) return null;
        package.Name = FileNames.Safe(tags);
        int first = int.TryParse(query["page"], out int start) && start > 0 ? start : 1;
        const int limit = 100;
        var seen = new HashSet<long>();
        for (long number = first; number < (long)first + 1000; number++)
        {
            token.ThrowIfCancellationRequested();
            var list = await ReadDanbooru($"posts.json?tags={Uri.EscapeDataString(tags)}&limit={limit}&page={number}",
                account, token) as object[];
            if (list == null || list.Length == 0) break;
            bool newItems = false;
            foreach (var item in list.OfType<Dictionary<string, object>>())
            {
                if (Number(item, "id") is not long id || !seen.Add(id)) continue;
                newItems = true;
                AddDanbooruPost(package, item, account);
            }
            if (!newItems || list.Length < limit) break;
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static bool IsDanbooruFile(Uri address) => address is { Scheme: "https" } &&
        IsDebridPublicLink(address) && IsHost(address, "donmai.us");

    private static Uri DanbooruFileAddress(Dictionary<string, object> post) =>
        Uri.TryCreate(DanbooruOrigin, Get(post, "file_url") ?? "", out var address) && IsDanbooruFile(address) &&
        address.AbsolutePath != "/" ? address : null;

    private static void AddDanbooruPost(Package package, Dictionary<string, object> post, SavedAccount account)
    {
        var address = DanbooruFileAddress(post);
        if (address == null || Number(post, "id") is not long id || id <= 0) return;
        string name = FileNames.Safe(Uri.UnescapeDataString(address.Segments.Last()));
        string checksum = Get(post, "md5") ?? "";
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = new Uri(DanbooruOrigin, "posts/" + id), Category = FileNames.Category(name),
            Size = Number(post, "file_size"), Checksum = DanbooruMd5.IsMatch(checksum) ? checksum : null,
            RequiresAccount = account != null, DanbooruFile = new DanbooruDownload(id, account?.Name)
        });
    }

    private async Task<HttpResponseMessage> OpenDanbooru(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var saved = file.DanbooruFile;
        if (saved.AccountName != null && (!string.Equals(account?.Name, saved.AccountName, StringComparison.OrdinalIgnoreCase) ||
            account?.Provider != Danbooru)) throw new IOException("Select the saved Danbooru account.");
        var item = await ReadDanbooru("posts/" + saved.Id + ".json", saved.AccountName != null ? account : null, token)
            as Dictionary<string, object>;
        var address = DanbooruFileAddress(item);
        if (address == null || file.Size.HasValue && Number(item, "file_size") is long size && size != file.Size ||
            file.Checksum is { Length: 32 } digest && !string.Equals(digest, Get(item, "md5"), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Danbooru did not return the saved original file.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsDanbooruFile(target)) throw new InvalidDataException("The original file redirected outside Danbooru.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("Danbooru returned a page instead of the original file.");
        }
        return response;
    }

    private async Task<DownloadFile> ResolveQueuedDanbooru(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false || saved.DanbooruFile?.AccountName is { } name &&
            !string.Equals(name, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var properties = ReadQueuedProperties(saved);
        string checksum = ReadQueuedChecksum(saved);
        bool IsPost(Uri address) => IsPostVideoAddress(address, Danbooru) && DanbooruPath.IsMatch(address.AbsolutePath);
        var main = DirectHttpAddress(Get(properties, "mainlink"));
        var original = IsPost(saved.Url) ? saved.Url : IsPost(source) ? source : IsPost(main) ? main :
            (ReadQueuedStreamPages(saved, source, IsPost) is { Length: 1 } posts ? posts[0] : null);
        Package package = null;
        if (original != null)
        {
            package = await DiscoverDanbooru(original, destination, account, expandSearch: false, token);
        }
        if (package == null && saved.DanbooruFile == null)
        {
            string hash = QueuedHexDigest(checksum, 32) ?? QueuedHexDigest(Get(properties, "md5"), 32) ??
                QueuedHexDigest(Get(ReadProviderJsonObject(saved.EngineLink), "md5"), 32);
            var direct = DirectHttpAddress(saved.Url?.OriginalString);
            if (hash == null && IsDanbooruFile(direct) && direct.AbsolutePath.StartsWith("/original/", StringComparison.Ordinal))
                hash = QueuedHexDigest(Path.GetFileNameWithoutExtension(direct.AbsolutePath), 32);
            if (hash == null) return null;
            var found = await ReadDanbooru("posts.json?limit=2&tags=" + Uri.EscapeDataString("md5:" + hash), account, token) as object[];
            var matches = found?.OfType<Dictionary<string, object>>().Where(post =>
                string.Equals(Get(post, "md5"), hash, StringComparison.OrdinalIgnoreCase) &&
                (saved.Size == null || saved.HasEstimatedSize || Number(post, "file_size") == saved.Size)).Take(2).ToArray();
            if (matches?.Length != 1) return null;
            package = new Package { Destination = destination, Account = account };
            AddDanbooruPost(package, matches[0], account);
            original = null;
        }
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || saved.DanbooruFile != null && saved.DanbooruFile.Id != candidate.DanbooruFile.Id) return null;
        if (original != null && IsDanbooruFile(saved.Url) && !DanbooruPath.IsMatch(saved.Url.AbsolutePath) &&
            !string.Equals(saved.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var restored = RestoreIdentifiedQueuedFile(saved, candidate, checksum);
        if (restored != null)
        {
            if (original == null) restored.Name = saved.Name;
            restored.RelativeFolder = saved.RelativeFolder;
        }
        return restored;
    }
}
