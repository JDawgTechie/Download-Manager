using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Youtv = "youtv.de";
    private static readonly Uri YoutvOrigin = new("https://www.youtv.de/");
    private static readonly Regex YoutvRecordingPath = Route(@"/tv-sendungen/(?<value>[0-9]+)(?:-[a-z0-9-]+)?");
    private static readonly Regex YoutvQuality = new(@"\A#quality-(?<value>[a-z0-9_-]{1,20})\z", RegexOptions.IgnoreCase);
    private static readonly Regex YoutvSignedIn = new(
        """<a\b[^>]*>\s*(?:Mein Abo|Abmelden)\s*</a>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsYoutvRecording(Uri address) =>
        IsPostVideoAddress(address, Youtv) && YoutvRecordingPath.IsMatch(address.AbsolutePath);

    private async Task<CookieContainer> OpenYoutvSession(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Youtv }) throw new IOException("Select the saved YouTV account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the YouTV password or browser session.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, YoutvOrigin, secret, Youtv);
        else
        {
            var (page, html) = await ReadScopedMemberPage(YoutvOrigin, new Uri(YoutvOrigin, "login"), jar, token, siteName: Youtv);
            var (action, fields) = ReadRegionalForm(YoutvOrigin, page, html, (target, form) =>
                target.AbsolutePath == "/login" && HasPublishedFormField(form, "session[email]") &&
                HasPublishedFormField(form, "session[password]"));
            if (action == null) throw new IOException("YouTV did not provide its sign-in form.");
            fields["session[email]"] = account.Name;
            fields["session[password]"] = secret;
            await ReadScopedMemberPage(YoutvOrigin, action, jar, token, fields, Youtv);
        }
        return jar;
    }

    private async Task CheckYoutvAccount(SavedAccount account, CancellationToken token)
    {
        var jar = await OpenYoutvSession(account, token);
        var (_, profile) = await ReadScopedMemberPage(YoutvOrigin, new Uri(YoutvOrigin, "abo-shop"), jar, token, siteName: Youtv);
        if (!YoutvSignedIn.IsMatch(profile)) throw new IOException("YouTV could not confirm the account.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Dictionary<string, object>> ReadYoutvRecordings(string id, CookieContainer jar, CancellationToken token)
    {
        string path = id == null ? "api/v2/recs.json" : "api/v2/recordings/" + id + ".json";
        var (_, json) = await ReadScopedMemberPage(YoutvOrigin, new Uri(YoutvOrigin, path), jar, token, siteName: Youtv,
            headers: request => request.Headers.Accept.ParseAdd("application/json"));
        var result = ReadProviderJsonObject(json);
        if (result == null || result.TryGetValue("errors", out var errors) && errors != null)
            throw new IOException("YouTV could not read the recording for this account.");
        return result;
    }

    private static IEnumerable<(string Quality, Uri Asset, long? Size)> YoutvFiles(Dictionary<string, object> recording)
    {
        if (recording == null) yield break;
        foreach (var rendition in AlfafileRows(recording, "files"))
        {
            string quality = Get(rendition, "quality")?.ToLowerInvariant();
            var asset = ReadMediaLink(YoutvOrigin, Get(rendition, "file"));
            if (quality == null || !YoutvQuality.IsMatch("#quality-" + quality) ||
                asset == null || !IsPublishedFileDelivery(asset)) continue;
            yield return (quality, asset, Number(rendition, "size"));
        }
    }

    private static void AddYoutvRecording(Package package, Uri source, Dictionary<string, object> recording)
    {
        string id = FilePageValue(YoutvRecordingPath, source.AbsolutePath);
        string title = FileNames.Safe(Get(recording, "title") ?? id);
        foreach (var variant in YoutvFiles(recording).GroupBy(item => item.Quality).Select(group => group.First()))
        {
            var stable = new UriBuilder(source) { Fragment = "quality-" + variant.Quality }.Uri;
            AddEGalleryFile(package, stable, title + " - " + variant.Quality.ToUpperInvariant() +
                (variant.Quality == "ad" ? ".m4a" : ".mp4"), variant.Size);
            BindFileToAccount(package.Files.Last(), package.Account);
        }
    }

    private async Task<Package> DiscoverYoutv(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Youtv } || !IsPostVideoAddress(source, Youtv)) return null;
        bool library = source.AbsolutePath.TrimEnd('/') == "/videorekorder" ||
            source.AbsolutePath.StartsWith("/videorekorder/", StringComparison.OrdinalIgnoreCase);
        if (library ? !expand : !IsYoutvRecording(source)) return null;
        var jar = await OpenYoutvSession(account, token);
        string id = library ? null : FilePageValue(YoutvRecordingPath, source.AbsolutePath);
        var data = await ReadYoutvRecordings(id, jar, token);
        var recording = Map(data, "recording");
        var package = new Package { Source = source, Name = library ? "YouTV recordings" : Get(recording, "title") ?? id,
            Destination = destination, Account = account };
        if (library)
        {
            foreach (var entry in AlfafileRows(data, "recordings").Take(500))
            {
                string key = Get(entry, "id") ?? "";
                if (!Regex.IsMatch(key, @"\A[0-9]{1,18}\z")) continue;
                AddYoutvRecording(package, new Uri(YoutvOrigin, "tv-sendungen/" + key), entry);
            }
        }
        else AddYoutvRecording(package, new Uri(YoutvOrigin, "tv-sendungen/" + id), recording);
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<HttpResponseMessage> OpenYoutvFile(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false) throw new IOException("Select the saved YouTV account for this recording.");
        var jar = await OpenYoutvSession(account, token);
        string id = FilePageValue(YoutvRecordingPath, file.Url.AbsolutePath);
        var data = await ReadYoutvRecordings(id, jar, token);
        string quality = FilePageValue(YoutvQuality, file.Url.Fragment);
        var selected = YoutvFiles(Map(data, "recording")).FirstOrDefault(item => item.Quality == quality);
        if (selected.Asset == null || selected.Size.HasValue && file.Size.HasValue && selected.Size != file.Size)
            throw new IOException("YouTV did not renew the selected recording quality.");
        return await OpenKFileDelivery(file, selected.Asset, range, token, YoutvOrigin);
    }

    private async Task<DownloadFile> ResolveQueuedYoutv(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.HasSegmentedMedia || account is not { Enabled: true, Provider: Youtv } ||
            saved.FileAccount?.Matches(account) == false) return null;
        var page = IsYoutvRecording(saved.Url) ? saved.Url : IsYoutvRecording(source) ? source : null;
        if (page == null) return null;
        var properties = ReadQueuedProperties(saved);
        string quality = FilePageValue(YoutvQuality, page.Fragment);
        if (quality.Length == 0)
            quality = (Get(properties, "last_used_quality") ?? Get(properties, "last_force_chosen_quality_in_linkcheck"))?.ToLowerInvariant() ?? "";
        var package = await DiscoverYoutv(page, destination, account, false, token);
        var matches = package?.Files.Where(file =>
            string.Equals(FileNames.Extension(file.Name), FileNames.Extension(saved.Name), StringComparison.OrdinalIgnoreCase) &&
            (quality.Length == 0 ? string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) :
                file.Url.Fragment == "#quality-" + quality)).Take(2).ToArray();
        if (matches?.Length != 1) return null;
        var current = matches[0];
        current.Name = saved.Name;
        current.RelativeFolder = saved.RelativeFolder;
        if (current.Size.HasValue) return RestoreIdentifiedQueuedFile(saved, current, QueuedChecksum(saved, properties));
        return await ProbeQueuedFile(saved, current, (file, range, cancel) => OpenYoutvFile(file, account, range, cancel), token);
    }
}
