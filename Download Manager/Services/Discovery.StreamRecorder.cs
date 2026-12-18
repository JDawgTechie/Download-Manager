using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string StreamRecorder = "streamrecorder.io";
    private static readonly Uri RecorderOrigin = new("https://streamrecorder.io/");
    private static readonly Regex RecorderRoute = Route(@"/(?:clip/(?<clip>[a-z0-9_-]+)|userrecordings(?:/(?<kind>recording|playlist)/(?<id>[0-9]+))?)");
    private static readonly Regex RecorderTargets = new(@"\bcontent-(?<id>[0-9]+)\b");
    private static readonly Regex RecorderParts = new(@"\bloadModalPlayer\s*\(\s*(?<id>[0-9]+)\b");
    private static readonly Regex RecorderVariant = new(@"\A#source-(?<value>[a-zA-Z0-9_-]+)\z");
    private static readonly Regex RecorderQuality = new(@"\A[a-zA-Z0-9_-]{1,36}\z");

    internal static bool IsStreamRecorder(Uri url) => IsPostVideoAddress(url, StreamRecorder) && RecorderRoute.IsMatch(url.AbsolutePath);

    private static CookieContainer RecorderSession(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: StreamRecorder })
            throw new IOException("Choose a saved StreamRecorder account.");
        var jar = SCookies(account, RecorderOrigin, StreamRecorder);
        if (jar.Count == 0) throw new IOException("Enter a signed-in StreamRecorder browser session.");
        return jar;
    }

    private async Task CheckStreamRecorder(SavedAccount account, CancellationToken token)
    {
        var jar = RecorderSession(account);
        var (page, html) = await ReadScopedMemberPage(RecorderOrigin, new Uri(RecorderOrigin, "profilesettings"), jar, token, siteName: "StreamRecorder");
        if (page.AbsolutePath.TrimEnd('/') != "/profilesettings" || html == null ||
            html.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) < 0 && html.IndexOf("profile-settings", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("StreamRecorder did not confirm the signed-in browser session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadRecorderJson(string path, CookieContainer cookies, CancellationToken token)
    {
        var (_, text) = await ReadScopedMemberPage(RecorderOrigin, new Uri(RecorderOrigin, path), cookies, token,
            siteName: "StreamRecorder", headers: request => request.Headers.Accept.ParseAdd("application/json"));
        if (text == null) return null;
        var data = ReadProviderJsonObject(text);
        if (!string.IsNullOrWhiteSpace(Get(data, "error"))) throw new IOException("StreamRecorder did not grant access to the requested recording.");
        return data;
    }

    private static IEnumerable<(string Key, Uri Link, long? Size)> RecorderSources(Dictionary<string, object> entry)
    {
        if (IsArchiveFlagSet(Get(entry, "premium_required")) ||
            !string.Equals(Get(entry, "status"), "finished", StringComparison.OrdinalIgnoreCase)) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in AlfafileRows(entry, "sources"))
        {
            var link = ReadMediaLink(RecorderOrigin, Get(row, "downloadlink") ?? Get(row, "src"));
            string key = Get(row, "resolution") ?? Get(row, "size");
            if (key != null && RecorderQuality.IsMatch(key) && IsPublishedFileDelivery(link) &&
                !IsPlaylist(link) && seen.Add(key)) yield return (key, link, Number(row, "filesize"));
        }
        var poster = ReadMediaLink(RecorderOrigin, Get(entry, "thumb_large") ?? Get(entry, "poster"));
        if (IsPublishedFileDelivery(poster)) yield return ("poster", poster, null);
    }

    private async Task<(Uri Address, string Title)> ReadRecorderClip(string clip, CookieContainer cookies, CancellationToken token)
    {
        var (page, html) = await ReadScopedMemberPage(RecorderOrigin, new Uri(RecorderOrigin, "clip/" + clip), cookies, token, siteName: "StreamRecorder");
        if (html == null) return default;
        var media = SMediaCandidates(page, html, false, false).FirstOrDefault().Address;
        return (media != null && IsPlaylist(media) ? null : media, EGalleryTitle(page, html));
    }

    private async Task<IReadOnlyList<Package>> DiscoverStreamRecorder(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsStreamRecorder(source) || account?.Provider != StreamRecorder) return null;
        var cookies = RecorderSession(account);
        var match = RecorderRoute.Match(source.AbsolutePath);
        var result = new List<Package>();
        if (match.Groups["clip"].Success)
        {
            string clip = match.Groups["clip"].Value;
            var (media, title) = await ReadRecorderClip(clip, cookies, token);
            if (media == null) return null;
            var package = new Package { Source = JPublicAddress(source), Name = title, Destination = destination, Account = account };
            AddEGalleryFile(package, new Uri(RecorderOrigin, "clip/" + clip), title + ".mp4");
            BindFileToAccount(package.Files[0], account);
            return new[] { package };
        }

        string kind = match.Groups["kind"].Value;
        string id = match.Groups["id"].Value;
        if (kind == "recording") await AddRecording(id);
        else if (kind == "playlist")
        {
            var (_, html) = await ReadScopedMemberPage(RecorderOrigin, new Uri(RecorderOrigin, "userrecordings/playlist/" + id),
                cookies, token, siteName: "StreamRecorder");
            foreach (string item in RecorderParts.Matches(html ?? "").Cast<Match>().Select(row => row.Groups["id"].Value).Distinct())
                await AddRecording(item);
        }
        else
        {
            var (_, html) = await ReadScopedMemberPage(RecorderOrigin, new Uri(RecorderOrigin, "userrecordings"), cookies, token, siteName: "StreamRecorder");
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (string target in RecorderTargets.Matches(html ?? "").Cast<Match>().Select(row => row.Groups["id"].Value).Distinct())
            {
                for (int offset = 0; ;)
                {
                    var data = await ReadRecorderJson($"api/user/recordingsv2?targetid={target}&offset={offset}&limit=20", cookies, token);
                    var records = AlfafileRows(data, "data").ToArray();
                    bool advanced = false;
                    foreach (var item in records)
                    {
                        string identity = Get(item, "id");
                        if (identity == null || !SaveTvId.IsMatch(identity) || !known.Add(identity)) continue;
                        Append(identity, item);
                        advanced = true;
                    }
                    offset += records.Length;
                    if (!advanced || offset >= (Number(data, "count") ?? offset)) break;
                }
            }
        }
        return result;

        async Task AddRecording(string identity)
        {
            var item = await ReadRecorderJson("recordings/stream/" + identity, cookies, token);
            if (item != null) Append(identity, item);
        }

        void Append(string identity, Dictionary<string, object> item)
        {
            string title = FileNames.Safe(Get(item, "streamtitle") ?? Get(item, "title") ?? "Recording " + identity);
            string user = Get(item, "target_name") ?? Get(item, "displayname");
            var recording = new Uri(RecorderOrigin, "userrecordings/recording/" + identity);
            var package = new Package { Source = recording, Name = title, Destination = destination, Account = account };
            foreach (var (key, _, size) in RecorderSources(item))
            {
                var stable = new UriBuilder(recording) { Fragment = "source-" + key }.Uri;
                string name = key == "poster" ? title + "_thumb_large.jpg" :
                    FileNames.Safe(string.IsNullOrWhiteSpace(user) ? title : user + "_" + title) + "_" + key + ".mp4";
                AddEGalleryFile(package, stable, name, size);
                BindFileToAccount(package.Files.Last(), account);
            }
            if (package.Files.Count > 0) result.Add(package);
        }
    }

    private async Task<HttpResponseMessage> OpenRecorderFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, StreamRecorder);
        var cookies = RecorderSession(account);
        var match = RecorderRoute.Match(file.Url.AbsolutePath);
        Uri media;
        if (match.Groups["clip"].Success) media = (await ReadRecorderClip(match.Groups["clip"].Value, cookies, token)).Address;
        else
        {
            string identity = match.Groups["id"].Value;
            string quality = FilePageValue(RecorderVariant, file.Url.Fragment);
            if (identity.Length == 0 || quality.Length == 0) throw new IOException("The saved StreamRecorder selection is incomplete.");
            var item = await ReadRecorderJson("recordings/stream/" + identity, cookies, token);
            media = RecorderSources(item).FirstOrDefault(asset => asset.Key == quality).Link;
        }
        if (!IsPublishedFileDelivery(media)) throw new IOException("StreamRecorder did not renew the saved file.");
        return await GetFollowing(media, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new IOException("StreamRecorder returned an invalid file address.");
            request.Headers.Referrer = JPublicAddress(file.Url);
            if (IsTakefileOrigin(RecorderOrigin, target)) request.Headers.TryAddWithoutValidation("Cookie", cookies.GetCookieHeader(target));
            range(request, target);
        });
    }

    private async Task<DownloadFile> ResolveQueuedRecorder(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: StreamRecorder } || saved.FileAccount?.Matches(account) == false ||
            saved.HasSegmentedMedia) return null;
        bool IsItem(Uri address) => IsStreamRecorder(address) && RecorderRoute.Match(address.AbsolutePath) is { } match &&
            (match.Groups["clip"].Success || match.Groups["kind"].Value == "recording");
        var page = IsItem(saved.Url) ? saved.Url : IsItem(source) ? source : null;
        if (page == null) return null;
        var packages = await DiscoverStreamRecorder(page, destination, account, token);
        var matches = packages?.SelectMany(package => package.Files).Where(file =>
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (!RecorderVariant.IsMatch(page.Fragment) || file.Url.Fragment == page.Fragment)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        return await ProbeQueuedFile(saved, matches[0], (file, range, cancel) => OpenRecorderFile(file, account, range, cancel),
            token, !IsItem(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null);
    }
}

