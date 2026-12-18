using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private async Task<IReadOnlyList<Package>> ReadArchiveBook(Package files, Dictionary<string, object> metadata,
        string identifier, string path, ArchiveOrgSettings options, CancellationToken token,
        (long Leaf, long? Index, bool ExplicitPreview)? queuedPage = null)
    {
        string server = Get(metadata, "server");
        string directory = Get(metadata, "dir");
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(directory) ||
            !Uri.TryCreate("https://" + server + "/", UriKind.Absolute, out Uri serverUrl) ||
            !IsHost(serverUrl, Archive) || !serverUrl.IsDefaultPort || !string.IsNullOrEmpty(serverUrl.UserInfo) ||
            serverUrl.AbsolutePath != "/")
            return new[] { files };

        var subvolumes = ArchiveMetadataFiles(metadata)
            .Select(file => Regex.Match(Get(file, "original") ?? Get(file, "name") ?? "", @"^(.+?)_(djvu\.xml|page_numbers\.json)$"))
            .Where(match => match.Success).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
        string requestedVolume = path.Split('/').FirstOrDefault();
        if (!string.IsNullOrEmpty(requestedVolume) && subvolumes.Contains(requestedVolume, StringComparer.Ordinal))
            subvolumes = new[] { requestedVolume };
        else if (queuedPage != null && (!string.IsNullOrEmpty(requestedVolume) || subvolumes.Length != 1))
            return new[] { files };
        if (subvolumes.Length == 0) return new[] { files };

        var books = new List<Package>();
        bool publicPreviewOnly = IsArchiveFlagSet(Get(Map(metadata, "metadata"), "access-restricted-item"));
        ArchiveSession session = null;
        if (!publicPreviewOnly && files.Account != null)
        {
            try { session = await ArchiveAccount(files.Account, token); }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or TimeoutException)
            {
                files.SetAccountStatus(AccountState.Attention, $"Archive.org sign-in could not be used for the book listing. {DescribeAccountRequestError(ex)}");
            }
        }

        foreach (string volume in subvolumes)
        {
            var query = new Dictionary<string, string>
            {
                ["id"] = identifier, ["itemPath"] = directory, ["server"] = serverUrl.Host,
                ["format"] = "jsonp", ["subPrefix"] = volume, ["requestUri"] = "/details/" + identifier
            };
            var bookUrl = new Uri(serverUrl, "BookReader/BookReaderJSIA.php?" + string.Join("&",
                query.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value))));
            var book = await ReadArchiveBookPages(bookUrl, files, identifier, volume, options, session, token, queuedPage,
                publicPreviewOnly);
            if (book.Files.Count > 0) books.Add(book);
        }

        if (books.Count == 0) return new[] { files };
        if (options.BookMode == ArchiveBookMode.FilesAndPages) books.Insert(0, files);
        return books;
    }

    private async Task<Package> ReadArchiveBookPages(Uri bookUrl, Package files, string identifier, string volume,
        ArchiveOrgSettings options, ArchiveSession session, CancellationToken token,
        (long Leaf, long? Index, bool ExplicitPreview)? queuedPage, bool publicPreviewOnly)
    {
        var book = new Package
        {
            Name = volume == identifier ? files.Name : files.Name + " - " + volume,
            Source = files.Source, Destination = files.Destination, Account = files.Account
        };
        book.SetAccountStatus(files.AccountState, files.AccountError);
        using var response = await GetFollowing(bookUrl, token, (request, uri) =>
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !IsHost(uri, Archive) ||
                !uri.AbsolutePath.Equals(bookUrl.AbsolutePath, StringComparison.Ordinal) ||
                !ArchiveQuery(uri)["id"].SequenceEqual(new[] { identifier }) ||
                !ArchiveQuery(uri)["subPrefix"].SequenceEqual(new[] { volume }))
                throw new InvalidDataException("Archive.org redirected outside the selected book volume.");
            AddArchiveCookies(request, uri, session);
        });
        if (!response.IsSuccessStatusCode) return book;
        string body = (await ReadText(response.Content, token)).Trim();
        if (!body.StartsWith("{", StringComparison.Ordinal))
        {
            int firstBrace = body.IndexOf('{');
            int lastBrace = body.LastIndexOf('}');
            if (firstBrace < 0 || lastBrace <= firstBrace) return book;
            body = body.Substring(firstBrace, lastBrace - firstBrace + 1);
        }
        var data = Map(Parse(body), "data");
        var lending = Map(data, "lendingInfo");
        publicPreviewOnly |= SavedHttpFlag(lending, "isLendingRequired") || SavedHttpFlag(lending, "isPrintDisabledOnly");
        if (publicPreviewOnly && session != null)
        {
            response.Dispose();
            return await ReadArchiveBookPages(bookUrl, files, identifier, volume, options, null, token, queuedPage,
                publicPreviewOnly: true);
        }
        var reader = Map(data, "brOptions");
        if (reader == null || !reader.TryGetValue("data", out var entries) || entries is not System.Collections.IEnumerable spreads)
            return book;

        var pages = spreads.OfType<System.Collections.IEnumerable>()
            .SelectMany(spread => spread.OfType<Dictionary<string, object>>()).ToArray();
        int digits = pages.Length.ToString(CultureInfo.InvariantCulture).Length;
        for (int i = 0; i < pages.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = pages[i];
            page.TryGetValue("viewable", out var viewable);
            bool unavailable = viewable is false || publicPreviewOnly && viewable is not true;
            if (queuedPage is { } match && (unavailable || match.ExplicitPreview && viewable is not true ||
                Number(page, "leafNum") != match.Leaf || match.Index.HasValue && match.Index != i))
                continue;
            string published = Get(page, "uri");
            if (string.IsNullOrWhiteSpace(published) || !Uri.TryCreate(bookUrl, published, out Uri pageUrl) || pageUrl.Scheme != "https" ||
                !IsHost(pageUrl, Archive) || !pageUrl.IsDefaultPort || pageUrl.UserInfo.Length > 0) continue;
            bool offline = unavailable && !options.ShowUnavailableBookPagesOnline;
            var query = ArchiveQuery(pageUrl).Where(entry => entry.Key is not ("rotate" or "scale"))
                .SelectMany(entry => entry.Select(value => Uri.EscapeDataString(entry.Key) + "=" + Uri.EscapeDataString(value)));
            var imageUrl = new UriBuilder(pageUrl)
            {
                Query = string.Join("&", query.Concat(new[] { "rotate=0", "scale=" + Math.Max(0, Math.Min(10, options.BookImageQuality)) }))
            }.Uri;
            book.Files.Add(new DownloadFile
            {
                Name = FileNames.Safe(i.ToString("D" + digits, CultureInfo.InvariantCulture) + "_" + book.Name + ".jpg"),
                Category = FileCategory.Images, Url = imageUrl, RequiresAccount = unavailable,
                BookPage = new ArchiveBookPage(identifier, bookUrl, i, pages.Length, unavailable), Offline = offline,
                Error = unavailable ? "Open the book on Archive.org to use its lending options." : null
            });
        }
        return book;
    }
}
