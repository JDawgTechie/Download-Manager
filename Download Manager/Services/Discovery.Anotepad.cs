using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Anotepad = "anotepad.com";
    private static readonly Regex NotepadPath = new(
        @"\A/(?<kind>notes|note/download)/(?<id>[a-z0-9]{1,80})/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NotepadTitle = new(
        """<span\b[^>]*\bclass\s*=\s*["'][^"']*\bnote_title\b[^"']*["'][^>]*>(?<title>[^<]*)</span>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NotepadContent = new(
        """<(?<element>div|pre)\b[^>]*\bclass\s*=\s*["'][^"']*\b(?:plaintext|richtext)\b[^"']*["'][^>]*>""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NotepadContentElement = new(
        @"<(?<close>/)?(?<element>div|pre)\b[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NotepadLineEnd = new(
        @"<\s*br\b[^>]*>|</(?:div|p|li|h[1-6])\s*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NotepadTextLink = new(
        """\bhttps?://[^\s<>"']+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static Match NotepadSelection(Uri source) =>
        source is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } && IsWeb(source) && IsHost(source, Anotepad)
            ? NotepadPath.Match(source.AbsolutePath) : null;

    private async Task<(Uri Page, string Html)> ReadNotepad(Uri address, string id, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (_, target) =>
        {
            if (target.Scheme != "https" || NotepadSelection(target)?.Groups["id"].Value != id ||
                NotepadSelection(target)?.Groups["kind"].Value != "notes")
                throw new InvalidDataException("aNotepad redirected outside the selected note.");
        });
        return response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"
            ? (response.RequestMessage.RequestUri, await ReadText(response.Content, token)) : default;
    }

    private static string ReadNotepadBody(string html)
    {
        var content = NotepadContent.Match(html);
        if (!content.Success) return null;
        string element = content.Groups["element"].Value;
        int start = content.Index + content.Length;
        int depth = 1;
        for (var match = NotepadContentElement.Match(html, start); match.Success; match = match.NextMatch())
        {
            if (!match.Groups["element"].Value.Equals(element, StringComparison.OrdinalIgnoreCase)) continue;
            depth += match.Groups["close"].Success ? -1 : 1;
            if (depth == 0) return html.Substring(start, match.Index - start);
        }
        return null;
    }

    private static byte[] NotepadText(string body)
    {
        if (body == null) return null;
        string text = NotepadLineEnd.Replace(body, "\r\n");
        return Encoding.UTF8.GetBytes(WebUtility.HtmlDecode(AlphaMarkupTags.Replace(text, "")));
    }

    private async Task<Package> DiscoverAnotepad(Uri source, string destination, CancellationToken token, HashSet<Uri> links = null)
    {
        var selection = NotepadSelection(source);
        if (selection?.Success != true) return null;
        string id = selection.Groups["id"].Value;
        var secure = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
        bool IsExport(Uri link) => link.Scheme == "https" && NotepadSelection(link)?.Groups["id"].Value == id &&
            NotepadSelection(link)?.Groups["kind"].Value == "note/download";
        if (selection.Groups["kind"].Value == "note/download")
            return await DiscoverHttpAttachment(secure, secure, destination, token, IsExport, getOnUnsupportedHead: true);

        var (page, html) = await ReadNotepad(secure, id, token);
        if (html == null) return null;
        string title = WebUtility.HtmlDecode(NotepadTitle.Match(html).Groups["title"].Value).Trim();
        if (title.Length == 0) title = "Note " + id;
        var package = new Package { Source = page, Destination = destination, Name = FileNames.Safe(title) };
        string body = ReadNotepadBody(html);
        if (links != null && body != null)
        {
            foreach (Match anchor in AlphaEpisodeAnchors.Matches(body))
            {
                string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
                if (Uri.TryCreate(page, href, out var link) && IsDebridPublicLink(link) && !IsHost(link, Anotepad))
                    links.Add(link);
            }
            string text = Encoding.UTF8.GetString(NotepadText(body));
            foreach (Match match in NotepadTextLink.Matches(text))
            {
                if (Uri.TryCreate(match.Value, UriKind.Absolute, out var link) && IsDebridPublicLink(link) && !IsHost(link, Anotepad))
                    links.Add(link);
            }
        }
        var exports = new HashSet<Uri>();
        foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
        {
            string href = WebUtility.HtmlDecode(ReadHtmlAttribute(anchor.Groups["attributes"].Value, "href"));
            if (href.Length == 0 || !Uri.TryCreate(page, href, out var address) || !IsExport(address) || !exports.Add(address))
                continue;
            string format = HttpUtility.ParseQueryString(address.Query)["format"]?.ToLowerInvariant();
            string extension = format switch
            {
                "text" or "txt" => ".txt", "pdf" => ".pdf", "word" or "docx" => ".docx",
                "doc" => ".doc", "odt" => ".odt", "html" => ".html",
                _ => null
            };
            if (extension != null)
                package.Files.Add(new DownloadFile { Url = address, Name = package.Name + extension, Category = FileCategory.Documents });
        }
        if (package.Files.Count == 0 && NotepadText(body) is { } bytes)
        {
            using var digest = SHA256.Create();
            package.Files.Add(new DownloadFile
            {
                Url = page, Name = package.Name + ".txt", Category = FileCategory.Documents, Size = bytes.LongLength,
                Checksum = Hex(digest.ComputeHash(bytes)), AnotepadText = true,
                HttpPolicy = new SavedHttpPolicy(Resume: false, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false)
            });
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<IReadOnlyList<Package>> DiscoverAnotepadPackages(Uri source, string destination, bool expand, CancellationToken token)
    {
        var links = expand ? new HashSet<Uri>() : null;
        var note = await DiscoverAnotepad(source, destination, token, links);
        if (note == null && (links == null || links.Count == 0)) return null;
        var packages = new List<Package>();
        if (note != null) packages.Add(note);
        if (links != null)
            foreach (var link in links)
            {
                try
                {
                    packages.AddRange(await DiscoverPackagesCore(link, destination, null, null, token, expandModSources: false));
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
                {
                    continue;
                }
            }
        return packages;
    }

    private async Task<DownloadFile> ResolveQueuedAnotepad(DownloadFile file, string destination, CancellationToken token)
    {
        if (NotepadSelection(file.Url)?.Success != true) return null;
        try
        {
            var package = await DiscoverAnotepad(file.Url, destination, token);
            var selections = package?.Files.Where(item => string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (selections?.Length != 1) return null;
            var selected = selections[0];
            string checksum = ReadQueuedChecksum(file);
            if (selected.AnotepadText)
            {
                if (!MatchesQueuedMetadata(file, selected, checksum)) return null;
            }
            else if (file.Size.HasValue && !file.HasEstimatedSize)
            {
                using var response = await OpenAnotepad(selected, (request, _) =>
                {
                    request.Headers.Range = new RangeHeaderValue(0, 0);
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                }, token);
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range || range.Length != file.Size)
                    return null;
                selected.Size = file.Size;
            }
            selected.Name = file.Name;
            selected.Checksum = checksum ?? selected.Checksum;
            return selected;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> OpenAnotepad(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selection = NotepadSelection(file.Url);
        if (selection?.Success != true) throw new InvalidDataException("The saved aNotepad URL is invalid.");
        string id = selection.Groups["id"].Value;
        if (file.AnotepadText)
        {
            var (_, html) = await ReadNotepad(file.Url, id, token);
            var bytes = html == null ? null : NotepadText(ReadNotepadBody(html));
            if (bytes == null) throw new IOException("aNotepad no longer shows the saved note text.");
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
            return result;
        }
        string originalFormat = HttpUtility.ParseQueryString(file.Url.Query)["format"];
        var response = await GetFollowing(file.Url, token, (request, target) =>
        {
            var export = NotepadSelection(target);
            if (target.Scheme != "https" || export?.Groups["id"].Value != id ||
                export.Groups["kind"].Value != "note/download" ||
                HttpUtility.ParseQueryString(target.Query)["format"] != originalFormat)
                throw new InvalidDataException("aNotepad redirected outside the selected export.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            string.Equals(originalFormat, "html", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(response.Content.Headers.ContentDisposition?.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase)))
        {
            using (response) throw new IOException("aNotepad returned a page instead of the selected export.");
        }
        return response;
    }
}
