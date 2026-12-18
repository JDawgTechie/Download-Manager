using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string WorldClips = "worldclips.ru";
    private static readonly Uri WorldClipsOrigin = new("https://worldclips.ru/");
    private static readonly Regex WorldClipsPage = Route(@"/clips/(?!(?:top|new)/)[^/]+/[^/]+");
    private static readonly Regex WorldClipsLogout = new("""\bhref\s*=\s*["'](?:https://worldclips\.ru)?/personal/exit/?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WorldClipsMetadata = new(
        """<tr\b[^>]*class\s*=\s*["']off["'][^>]*>\s*<td\b[^>]*>(?<size>[^<]+)</td>\s*<td\b[^>]*>(?<format>[a-z0-9]+)</td>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    internal static bool IsWorldClip(Uri source) => IsPostVideoAddress(source, WorldClips) && WorldClipsPage.IsMatch(source.AbsolutePath);

    private async Task<CookieContainer> OpenWorldClipsAccount(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, WorldClipsOrigin, WorldClips);
        bool suppliedSession = jar.Count > 0;
        var (page, html) = await ReadScopedMemberPage(WorldClipsOrigin, WorldClipsOrigin, jar, token, siteName: WorldClips);
        if (!WorldClipsLogout.IsMatch(html) && !suppliedSession)
        {
            var (action, fields) = ReadRegionalForm(WorldClipsOrigin, page, html, (address, form) =>
                address.AbsolutePath.TrimEnd('/') == "/personal" && HasPublishedFormField(form, "mail") && HasPublishedFormField(form, "pass"));
            if (action == null) throw new IOException("Sign in to WorldClips in your browser and provide the saved session cookies.");
            fields["mail"] = account.Name;
            fields["pass"] = account.Secret();
            if (HasPublishedFormField(html, "expire")) fields["expire"] = "on";
            (_, html) = await ReadScopedMemberPage(WorldClipsOrigin, action, jar, token, fields, WorldClips);
        }
        if (!WorldClipsLogout.IsMatch(html)) throw new IOException("WorldClips did not confirm the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private static (string Name, long? Size) GetWorldClipMetadata(Uri page, string html)
    {
        var clip = WorldClipsMetadata.Match(html);
        if (!clip.Success) return default;
        string extension = clip.Groups["format"].Value.ToLowerInvariant();
        if (extension is not ("mp4" or "mkv" or "mov" or "avi" or "vob" or "mpg" or "mpeg" or "webm")) return default;
        string name = FileNames.Safe(Uri.UnescapeDataString(page.Segments[2].Trim('/')) + " - " +
            Uri.UnescapeDataString(page.Segments[3].Trim('/')) + "." + extension);
        string raw = clip.Groups["size"].Value.Replace('Г', 'G').Replace('М', 'M').Replace('К', 'K').Replace('к', 'K')
            .Replace('Б', 'B').Replace('б', 'B').Trim();
        return (name, ParseDataHuSize(raw.EndsWith("B", StringComparison.OrdinalIgnoreCase) ? raw : raw + "B"));
    }

    private async Task<Package> DiscoverWorldClip(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsWorldClip(source) || account is not { Enabled: true, Provider: WorldClips }) return null;
        var jar = await OpenWorldClipsAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(WorldClipsOrigin, new Uri(WorldClipsOrigin, source.PathAndQuery), jar, token, siteName: WorldClips);
        if (!IsWorldClip(page)) return null;
        var (name, size) = GetWorldClipMetadata(page, html);
        if (name == null) return null;
        var package = new Package { Name = name, Source = page, Destination = destination, Account = account };
        AddEGalleryFile(package, page, name, size);
        var file = package.Files.Last();
        file.RequiresAccount = true;
        file.HasEstimatedSize = size.HasValue;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumChunks: 1);
        file.FFilePage = new PublishedFilePage(WorldClips, page, account.Name, null);
        return package;
    }

    private async Task<HttpResponseMessage> OpenWorldClip(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: WorldClips } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved WorldClips account for this file.");
        var jar = await OpenWorldClipsAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(WorldClipsOrigin, file.Url, jar, token, siteName: WorldClips);
        if (!IsWorldClip(page) || GetWorldClipMetadata(page, html).Name != file.Name)
            throw new IOException("WorldClips did not return the matching clip.");
        var (action, fields) = ReadRegionalForm(WorldClipsOrigin, page, html, (address, _) =>
            address.AbsolutePath == page.AbsolutePath);
        if (action == null || !fields.TryGetValue("download_clip_id", out string id) || !id.All(char.IsDigit) || id.Length is 0 or > 18)
            throw new IOException("WorldClips did not publish a download form for this clip.");
        return await SendWDownloadForm(file, action, page, fields, jar, range, token);
    }
}
