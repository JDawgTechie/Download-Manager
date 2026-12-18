using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string UploaderJp = "uploader.jp";
    private static readonly Regex UploaderJpPageHost = new(@"\Au[a-z0-9]\.getuploader\.com\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploaderJpDeliveryHost = new(@"\Ad(?:ownload|l)(?:x|[0-9]+)\.getuploader\.com\z", RegexOptions.IgnoreCase);
    private static readonly Regex UploaderJpFile = Route(@"/[a-z0-9_-]+/download/[0-9]{1,20}");
    private static readonly Regex UploaderJpFolder = Route(@"/[a-z0-9_-]+");
    private static readonly Regex UploaderJpLabel = new("""
        (?:オリジナル</span>\s*<span\b[^>]*>|オリジナル</th>\s*<td\b[^>]*>)\s*(?<value>[^<]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploaderJpSize = new("""
        (?:容量</th>\s*<td\b[^>]*>|ファイル</span>\s*<span\b[^>]*>\s*download\s*\()\s*(?<value>[0-9.,]+\s*[a-z]+)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploaderJpChecksum = new("""
        \bMD5</label>\s*<input\b[^>]*\bvalue\s*=\s*["'](?<value>[0-9a-f]{32})["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex UploaderJpDirect = new("""
        ["'](?<value>https://d(?:ownload|l)(?:x|[0-9]+)\.getuploader\.com/[^"'<>]+)["']
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool IsUploaderJpFile(Uri source) => IsPostVideoAddress(source, "getuploader.com") &&
        UploaderJpPageHost.IsMatch(source.Host) && UploaderJpFile.IsMatch(source.AbsolutePath);

    private static bool IsUploaderJpDelivery(Uri source) =>
        IsPublishedFileDelivery(source) && UploaderJpDeliveryHost.IsMatch(source.Host);

    private async Task<DownloadFile> ResolveQueuedUploaderJp(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.HasSegmentedMedia) return null;
        var page = IsUploaderJpFile(saved.Url) ? saved.Url : source;
        if (!IsUploaderJpFile(page)) return null;
        var package = await DiscoverUploaderJp(page, destination, false, token);
        var file = package?.Files.SingleOrDefault();
        if (!string.Equals(file?.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (file != null) file.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved));
    }

    private static Uri ReadUploaderJpDelivery(Uri page, string html)
    {
        var published = ReadMediaLink(page, FilePageValue(UploaderJpDirect, html));
        return IsUploaderJpDelivery(published) ? published : SPageLinks(page, html).FirstOrDefault(IsUploaderJpDelivery);
    }

    private async Task<Package> DiscoverUploaderJp(Uri source, string destination, bool expand, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, "getuploader.com") || !UploaderJpPageHost.IsMatch(source.Host)) return null;
        bool single = IsUploaderJpFile(source);
        if (!single && (!expand || !UploaderJpFolder.IsMatch(source.AbsolutePath))) return null;
        var (page, markup) = await ReadPublicVideoPost(JPublicAddress(source), source.Host, token);
        if (markup == null) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, markup) };
        if (single)
        {
            if (!IsUploaderJpFile(page)) return null;
            string name = FilePageValue(UploaderJpLabel, markup);
            if (name.Length == 0 && ReadUploaderJpDelivery(page, markup) == null && RequestBrowserLink == null) return null;
            AddEGalleryFile(package, page, name.Length == 0 ? package.Name : name, ReadPublishedSize(FilePageValue(UploaderJpSize, markup)));
            var file = package.Files[0];
            string checksum = FilePageValue(UploaderJpChecksum, markup);
            if (checksum.Length > 0) file.Checksum = checksum;
            file.HttpPolicy = new SavedHttpPolicy(false, false, 0, ProbeRanges: false, MaximumChunks: 1);
            return package;
        }

        foreach (var link in SPageLinks(page, markup).Where(link => IsUploaderJpFile(link) && link.Host == page.Host)
            .Select(JPublicAddress).Distinct())
        {
            var item = await DiscoverUploaderJp(link, destination, false, token);
            if (item != null) package.Files.AddRange(item.Files);
        }
        return package.Files.Count > 0 ? package : null;
    }

    private static (Uri Address, Dictionary<string, string> Fields, bool Password) ReadUploaderJpForm(Uri page, string markup)
    {
        var forms = TakefileForms.Matches(markup);
        foreach (Match form in forms)
        {
            string attributes = form.Groups["attributes"].Value;
            if (forms.Count > 1 && ReadHtmlAttribute(attributes, "name") != "agree" ||
                !ReadHtmlAttribute(attributes, "method").Equals("post", StringComparison.OrdinalIgnoreCase)) continue;
            string raw = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "action"));
            if (!Uri.TryCreate(page, raw, out var target) || !IsTakefileOrigin(page, target)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            bool password = false;
            foreach (Match input in TakefileInputs.Matches(form.Groups["body"].Value))
            {
                string attrs = input.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attrs, "name");
                if (name == "password") password = true;
                if (name.Length > 0 && ReadHtmlAttribute(attrs, "type").Equals("hidden", StringComparison.OrdinalIgnoreCase))
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value"));
            }
            if (fields.TryGetValue("q", out string operation) && operation == "age_confirmation") continue;
            if (fields.Keys.Any(name => name.EndsWith("captcha-response", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("cf-turnstile-response", StringComparison.OrdinalIgnoreCase))) continue;
            return (target, fields, password);
        }
        return default;
    }

    private async Task<HttpResponseMessage> OpenUploaderJp(DownloadFile file, CancellationToken token)
    {
        var origin = JPublicAddress(file.Url);
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, origin, jar, token, siteName: UploaderJp);
        var media = ReadUploaderJpDelivery(page, html);
        bool passwordSent = false;
        for (int step = 0; media == null && step < 2 && !ShareChallenge.IsMatch(html); step++)
        {
            var (action, fields, password) = ReadUploaderJpForm(page, html);
            if (action == null) break;
            if (password)
            {
                if (passwordSent) throw new IOException("Uploader.jp did not accept the file password.");
                if (RequestPastePassword == null) break;
                string secret = await RequestPastePassword(file.Name, token);
                if (string.IsNullOrEmpty(secret)) throw new IOException("This file requires its Uploader.jp password.");
                fields["password"] = secret;
                passwordSent = true;
            }
            var referrer = page;
            (page, html) = await ReadScopedMemberPage(origin, action, jar, token, fields, UploaderJp,
                request => request.Headers.Referrer = referrer);
            media = ReadUploaderJpDelivery(page, html);
        }
        if (media == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(origin, token);
            if (IsUploaderJpDelivery(selected)) media = selected;
        }
        if (!IsUploaderJpDelivery(media)) throw new IOException("Uploader.jp did not provide a downloadable file.");
        var response = await GetFollowing(media, token, (request, next) =>
        {
            if (!IsUploaderJpDelivery(next)) throw new InvalidDataException("Uploader.jp redirected outside its file service.");
            request.Headers.Referrer = page;
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            response.Dispose();
            throw new IOException("Uploader.jp returned a page instead of the file.");
        }
        return response;
    }
}
