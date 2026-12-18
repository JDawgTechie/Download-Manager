using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Pornbox = "pornbox.com";
    private static readonly Uri PornboxOrigin = new("https://pornbox.com/");
    private static readonly Regex PornboxScene = Route(@"/application/watch-page/(?<value>[0-9]{1,18})");
    private static readonly Regex PornboxSaved = new(@"\A#asset=(?<value>[0-9]{1,18}|trailer-[0-9]{1,18})\z");

    internal static bool IsPornboxScene(Uri source) =>
        IsPostVideoAddress(source, Pornbox) && PornboxScene.IsMatch(source.AbsolutePath);

    private static CookieContainer PornboxSession(SavedAccount account)
    {
        var jar = new CookieContainer();
        if (account is not { Enabled: true, Provider: Pornbox }) return jar;
        string secret = account.Secret() ?? "";
        if (!IsAbbyWintersCookie(secret) && !secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            throw new IOException("Save the browser session from a signed-in account.");
        ImportTakefileSession(jar, PornboxOrigin, secret, Pornbox);
        return jar;
    }

    private async Task<Dictionary<string, object>> PornboxJson(string path, CookieContainer jar, Uri page, CancellationToken token)
    {
        var (_, content) = await ReadScopedMemberPage(PornboxOrigin, new Uri(PornboxOrigin, path), jar, token, siteName: Pornbox,
            headers: request =>
            {
                request.Headers.Referrer = page;
                request.Headers.Accept.ParseAdd("application/json");
            });
        return ReadProviderJsonObject(content) ?? throw new IOException("The provider did not return a media response.");
    }

    private async Task CheckPornbox(SavedAccount account, CancellationToken token)
    {
        var profile = await PornboxJson("chat/total-unread-messages", PornboxSession(account), PornboxOrigin, token);
        if (!profile.ContainsKey("total_unread_messages")) throw new IOException("The site did not accept the saved session.");
        account.EngineStatus = "Signed in";
    }

    private async Task<Uri> PornboxTrailer(string trailer, CookieContainer jar, Uri source, CancellationToken token)
    {
        var response = await PornboxJson("media/" + trailer + "/stream?label_id=29", jar, source, token);
        return IJsonObjects(Map(response, "fallback")).OrderByDescending(item => Number(item, "bitrate"))
            .Select(item => ReadMediaLink(source, Get(item, "src"))).FirstOrDefault(IsPublishedFileDelivery);
    }

    private async Task<Package> DiscoverPornbox(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPornboxScene(source) || account != null && account.Provider != Pornbox) return null;
        string content = FilePageValue(PornboxScene, source.AbsolutePath);
        var page = new Uri(PornboxOrigin, "application/watch-page/" + content);
        var jar = PornboxSession(account);
        var scene = await PornboxJson("contents/" + content, jar, page, token);
        string title = FileNames.Safe(Get(scene, "scene_name") ?? content);
        var package = new Package { Source = source, Name = title, Destination = destination, Account = account };
        var seen = new HashSet<Uri>();
        AddAsset(Get(Map(scene, "thumbnail"), "large"), "_thumbnail.jpg");
        AddAsset(Get(scene, "player_poster"), "_poster.jpg");
        AddAsset(Get(scene, "video_preview"), "_preview.mp4");
        foreach (string field in new[] { "image_gallery_zip", "image_screenshot_zip" })
        {
            var album = Map(scene, field);
            AddAsset(Get(album, "url"), "_" + field.Substring(0, field.Length - 4) + ".zip", Number(album, "size"));
        }

        string trailer = null;
        foreach (var media in AlfafileRows(scene, "medias"))
        {
            if (string.Equals(Get(media, "type"), "free", StringComparison.OrdinalIgnoreCase))
            {
                string id = Get(media, "media_id");
                if (PixivId.IsMatch(id ?? "")) trailer = id;
                continue;
            }
            if (account?.Enabled != true) continue;
            foreach (var item in AlfafileRows(media, "transcodings"))
            {
                string id = Get(item, "file_id");
                if (!PixivId.IsMatch(id ?? "")) continue;
                var address = new UriBuilder(page) { Fragment = "asset=" + id }.Uri;
                if (package.Files.Any(file => file.Url.AbsoluteUri == address.AbsoluteUri)) continue;
                string label = Get(item, "video_mode") ?? "video";
                string bitrate = Get(item, "bitrate");
                AddEGalleryFile(package, address, title + "_" + label + (bitrate == null ? "" : "_" + bitrate) + ".mp4", Number(item, "filesize"));
                BindFileToAccount(package.Files.Last(), account);
            }
        }
        if (trailer != null)
        {
            Uri delivery = await PornboxTrailer(trailer, jar, page, token);
            if (delivery != null)
            {
                var address = new UriBuilder(page) { Fragment = "asset=trailer-" + trailer }.Uri;
                if (FileNames.Extension(delivery.AbsolutePath).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                {
                    var stream = await DiscoverHlsPackage(address, delivery, title + "_trailer", destination, token, page);
                    if (stream != null) package.Files.AddRange(stream.Files);
                }
                else AddEGalleryFile(package, address, title + "_trailer.mp4");
            }
        }
        return package.Files.Count > 0 ? package : null;

        void AddAsset(string value, string suffix, long? length = null)
        {
            var media = ReadMediaLink(page, value);
            if (IsPublishedFileDelivery(media) && seen.Add(media)) AddEGalleryFile(package, media, title + suffix, length);
        }
    }

    private async Task<DownloadFile> ResolveQueuedPornbox(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount && account?.Provider != Pornbox) return null;
        var page = IsPornboxScene(saved.Url) ? saved.Url : IsPornboxScene(source) ? source : null;
        if (page == null) return null;
        var package = await DiscoverPornbox(page, destination, account, token);
        if (package == null) return null;
        Uri direct = !IsPornboxScene(saved.Url) && IsPublishedFileDelivery(saved.Url) ? saved.Url : null;
        package.Files.RemoveAll(file => !IsPornboxScene(file.Url) && (direct == null || file.Url.AbsoluteUri != direct.AbsoluteUri));
        return await ResolveQueuedPVariant(saved, package, PornboxSaved.IsMatch(page.Fragment) ? page.Fragment : null, direct,
            (file, cancellation) => IsPornboxScene(file.Url) ? RenewPornbox(file, account, cancellation) : Task.FromResult(file.Url), token);
    }

    private async Task<Uri> RenewPornbox(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, Pornbox);
        var source = file.Url;
        var jar = PornboxSession(account);
        string item = FilePageValue(PornboxSaved, source.Fragment);
        if (item.StartsWith("trailer-", StringComparison.Ordinal))
            return await PornboxTrailer(item.Substring(8), jar, source, token) ??
                throw new IOException("The provider no longer publishes this trailer.");
        if (account is not { Enabled: true, Provider: Pornbox }) throw new IOException("Select an authorized account for this file.");
        var response = await PornboxJson("video_file/" + item, jar, source, token);
        Uri media = ReadMediaLink(source, Get(Map(response, "urls"), "mp4"));
        return IsPublishedFileDelivery(media) ? media : throw new IOException("The provider did not issue a file link for this video.");
    }
}
