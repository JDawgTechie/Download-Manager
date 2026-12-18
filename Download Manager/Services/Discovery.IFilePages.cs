using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string IronFiles = "ironfiles.net";
    private const string InboxFiles = "files.inbox.lv";
    private const string Ivoox = "ivoox.com";
    private static readonly Uri IronFilesOrigin = new("https://ironfiles.net/");
    private static readonly Regex IronFilePage = new(@"\A/file/download/id/(?<value>[0-9]{1,18}(?:/key/[a-z0-9]+)?)/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex InboxFilePage = new(@"\A/(?:ticket|shared/file)/(?<value>[a-f0-9]{1,100})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex InboxDownload = new("""["'](?<value>(?:https://[^"'<>/\s]+)?/download/[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex IvooxPage = new(@"\A/(?:[a-z]{2}/)?[a-z0-9-]+audios-mp3_rf_(?<value>[0-9]{1,18})_[0-9]+\.html\z", RegexOptions.IgnoreCase);
    private static readonly Regex IvooxDownloadWidget = new("""downloadlink["']\s*\)\s*\.load\(\s*["'](?<value>[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex IvooxDownload = new("""\bdownloadFollow\(\s*event\s*,\s*["'](?<value>https://[^"']+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex IvooxAudio = new("""["'](?<value>(?:https://[^"']+|/)?listen[^"'<>]+?\.mp3(?:\?[^"']*)?)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsInboxFile(Uri source) => IsPostVideoAddress(source, InboxFiles) && InboxFilePage.IsMatch(source.AbsolutePath);
    private static bool IsIvooxPage(Uri source) => IsPostVideoAddress(source, Ivoox) && IvooxPage.IsMatch(source.AbsolutePath);

    private async Task<CookieContainer> OpenIronFiles(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: IronFiles }) throw new IOException("Select an enabled IronFiles account.");
        string password = account.Secret();
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the IronFiles password.");
        var jar = new CookieContainer();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(IronFilesOrigin, "api/auth"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["login"] = account.Name, ["password"] = password })
        };
        using var reply = await SendForHeaders(request, token);
        RememberIDriveCookies(reply, request.RequestUri, jar);
        if (!reply.IsSuccessStatusCode || jar.GetCookies(IronFilesOrigin)["PHPSESSID"] == null)
            throw new IOException("IronFiles did not accept the saved account.");
        var data = Parse(await ReadText(reply.Content, token));
        if (!ArdFlag(data, "result")) throw new IOException("IronFiles did not accept the saved account.");
        bool premium = ArdFlag(data, "premium") || ArdFlag(Map(data, "data"), "premium");
        account.EngineStatus = premium ? "Signed in (Premium)" : "Signed in";
        return jar;
    }

    private async Task<Package> DiscoverIronFiles(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, IronFiles) || account != null && account.Provider != IronFiles) return null;
        string id = FilePageValue(IronFilePage, source.AbsolutePath);
        if (id.Length == 0) return null;
        var jar = account != null ? await OpenIronFiles(account, token) : new CookieContainer();
        var info = new Uri(IronFilesOrigin, "api/fileInfo/file/" + id);
        using var request = new HttpRequestMessage(HttpMethod.Get, info);
        ApplyIDriveCookies(request, info, jar);
        using var reply = await SendForHeaders(request, token);
        if (!reply.IsSuccessStatusCode) return null;
        var data = Parse(await ReadText(reply.Content, token));
        if (!ArdFlag(data, "result")) return null;
        var metadata = Map(data, "data") ?? data;
        string name = Get(metadata, "filename") ?? id.Split('/')[0];
        var page = new Uri(IronFilesOrigin, "file/download/id/" + id);
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        AddEGalleryFile(package, page, name, Number(metadata, "size"));
        var file = package.Files[0];
        file.RequiresAccount = true;
        file.FFilePage = new PublishedFilePage(IronFiles, page, account?.Name, null);
        bool premium = account?.EngineStatus == "Signed in (Premium)";
        file.HttpPolicy = new SavedHttpPolicy(premium, false, 0, MaximumActiveFiles: premium ? 20 : 1, MaximumChunks: 1);
        return package;
    }

    private async Task<(Uri Address, CookieContainer Cookies)> ResolveIronFiles(Uri page, SavedAccount account, CancellationToken token)
    {
        string id = FilePageValue(IronFilePage, page.AbsolutePath);
        if (id.Length == 0) return default;
        var jar = await OpenIronFiles(account, token);
        return (new Uri(IronFilesOrigin, "download/file/id/" + id), jar);
    }

    private async Task<Package> DiscoverIFilePage(Uri source, string destination, CancellationToken token)
    {
        string site = IsInboxFile(source) ? InboxFiles : IsIvooxPage(source) ? Ivoox : null;
        if (site == null) return null;
        var start = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        var (page, markup) = await ReadPublicVideoPost(start, site, token);
        if (markup == null) return null;
        if (site == InboxFiles && markup.IndexOf("File has been deleted or is no longer shared", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new FileNotFoundException("The Inbox.lv file is unavailable.");
        string name = EGalleryTitle(page, markup).Replace(" - Inbox.lv Files", "");
        if (site == Ivoox && !name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) name += ".mp3";
        var package = new Package { Source = source, Destination = destination, Name = name };
        AddEGalleryFile(package, page, name);
        var file = package.Files[0];
        file.FFilePage = new PublishedFilePage(site, page, null, null);
        file.HttpPolicy = new SavedHttpPolicy(true, site == InboxFiles, 0, MaximumChunks: site == InboxFiles ? 2 : 1);
        return package;
    }

    private async Task<Uri> ResolveIFilePage(Uri source, string site, CancellationToken token)
    {
        var (page, markup) = await ReadPublicVideoPost(source, site, token);
        if (markup == null) return null;
        if (site == InboxFiles)
        {
            var address = ReadMediaLink(page, FilePageValue(InboxDownload, markup));
            return IsPostVideoAddress(address, "inbox.lv") ? address : null;
        }
        string id = FilePageValue(IvooxPage, source.AbsolutePath);
        var widget = ReadMediaLink(page, FilePageValue(IvooxDownloadWidget, markup));
        if (IsPostVideoAddress(widget, Ivoox) && widget != page)
        {
            var (widgetPage, widgetMarkup) = await ReadPublicVideoPost(widget, Ivoox, token);
            if (widgetMarkup != null && ReadMediaLink(widgetPage, FilePageValue(IvooxDownload, widgetMarkup)) is { } published &&
                IsPostVideoAddress(published, Ivoox)) return published;
        }
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(markup))
        {
            var link = ReadMediaLink(page, ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (!IsPostVideoAddress(link, Ivoox) || link.AbsolutePath.IndexOf("-audios-mp3_rf_" + id, StringComparison.OrdinalIgnoreCase) < 0 ||
                link == page || !link.AbsolutePath.StartsWith("/download", StringComparison.OrdinalIgnoreCase)) continue;
            var (downloadPage, details) = await ReadPublicVideoPost(link, Ivoox, token);
            if (details == null) continue;
            var direct = ReadMediaLink(downloadPage, FilePageValue(IvooxDownload, details));
            if (IsPostVideoAddress(direct, Ivoox)) return direct;
        }
        var stream = IvooxAudio.Matches(markup).Cast<Match>().Select(match => match.Groups["value"].Value)
            .Where(value => value.IndexOf(id, StringComparison.Ordinal) >= 0).Select(value => ReadMediaLink(page, value))
            .FirstOrDefault(address => IsPostVideoAddress(address, Ivoox));
        return stream ?? new Uri("https://files.ivoox.com/listen/" + id);
    }
}
