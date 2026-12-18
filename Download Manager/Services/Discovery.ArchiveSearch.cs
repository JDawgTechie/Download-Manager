using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Regex ArchiveIdentifier = new(@"^@?[A-Za-z0-9._-]{2,}$", RegexOptions.CultureInvariant);

    private async Task<IReadOnlyList<Package>> DiscoverArchivePackages(Uri url, string destination, SavedAccount account,
        ArchiveOrgSettings options, CancellationToken token)
    {
        options ??= new ArchiveOrgSettings();
        var packages = new List<Package>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<Uri>();
        pending.Enqueue(url);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            Uri source = pending.Dequeue();
            string[] segments = source.AbsolutePath.Trim('/').Split('/');
            var query = ArchiveQuery(source);
            if (source.AbsolutePath.EndsWith("/view_archive.php", StringComparison.OrdinalIgnoreCase))
            {
                var contents = await ReadArchiveContents(source, destination, account, null, token);
                if (contents.Files.Count > 0) packages.Add(contents);
                continue;
            }
            string identifier = ArchiveItemId(segments);
            if (identifier == null && !(segments[0] == "search" && query.Contains("query")))
            {
                packages.Add(await Discover(source, destination, account, token, options));
                continue;
            }

            if (identifier != null && !visited.Add(identifier)) continue;
            bool profile = identifier?.StartsWith("@", StringComparison.Ordinal) == true;
            bool collection = false;
            if (identifier != null && !profile)
            {
                var metadata = await GetJson(new Uri(ArchiveOrigin, "metadata/" + Uri.EscapeDataString(identifier)), token);
                if (metadata != null && !ArchiveMetadataMatchesItem(metadata, identifier))
                    throw new InvalidDataException("Archive.org returned metadata for a different item.");
                collection = segments.Length <= 2 &&
                    string.Equals(Get(Map(metadata, "metadata"), "mediatype"), "collection", StringComparison.OrdinalIgnoreCase);
                if (!collection)
                {
                    var package = new Package { Source = source, Name = identifier, Destination = destination, Account = account };
                    string path = segments.Length > 2 ? Uri.UnescapeDataString(string.Join("/", segments.Skip(2))) : "";
                    if (path.Length > 0 && source.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
                        path += "/";
                    if (segments[0] == "download" && ArchiveMemberContainer(metadata, path) is { } container)
                    {
                        string item = Get(container, "name");
                        var listing = ArchiveMemberListing(identifier, item);
                        string member = path.Substring(item.Length + 1);
                        var contents = await ReadArchiveContents(listing, destination, account, member.Length == 0 ? null : member, token);
                        if (contents.Files.Count > 0)
                        {
                            contents.Source = source;
                            packages.Add(contents);
                            continue;
                        }
                    }
                    ReadArchive(package, metadata, identifier, path, options);
                    var itemMetadata = Map(metadata, "metadata");
                    bool book = Get(itemMetadata, "mediatype") == "texts";
                    bool bookNeedsPages = options.BookMode != ArchiveBookMode.PreferFiles ||
                        IsArchiveFlagSet(Get(itemMetadata, "access-restricted-item"));
                    if (book && bookNeedsPages && (path.Length == 0 || segments[0] != "download"))
                    {
                        packages.AddRange((await ReadArchiveBook(package, metadata, identifier, path, options, token))
                            .Where(result => result.Files.Count > 0));
                        continue;
                    }
                    packages.AddRange(ArchiveItemPackages(package, metadata, identifier, path, segments[0] == "download", options)
                        .Where(result => result.Files.Count > 0));
                    continue;
                }
            }

            int limit = collection ? int.MaxValue : options.SearchResultLimit;
            if (limit <= 0)
                throw new InvalidDataException("Archive.org search and profile crawling is disabled in Settings.");
            foreach (string match in await FindArchiveItems(source, query, identifier, profile, collection, limit, token))
                if (!visited.Contains(match))
                    pending.Enqueue(new Uri(ArchiveOrigin, "download/" + Uri.EscapeDataString(match)));
        }

        if (packages.Count == 0) throw new InvalidDataException("Archive.org returned no downloadable files.");
        return packages;
    }

    private static string ArchiveItemId(string[] segments)
    {
        var identifier = segments.Length >= 2 && segments[0] is "details" or "download" or "embed" or "stream" or "metadata"
            ? Uri.UnescapeDataString(segments[1])
            : Uri.UnescapeDataString(segments[0]).StartsWith("@", StringComparison.Ordinal)
                ? Uri.UnescapeDataString(segments[0]) : null;
        return identifier != null && ArchiveIdentifier.IsMatch(identifier) ? identifier : null;
    }

    private async Task<IEnumerable<string>> FindArchiveItems(Uri source, ILookup<string, string> query, string identifier,
        bool profile, bool collection, int limit, CancellationToken token)
    {
        int page = int.TryParse(query["page"].FirstOrDefault(), out int startPage) ? Math.Max(1, startPage) : 1;
        int size = Math.Min(100, limit);
        var parameters = new Dictionary<string, string>
        {
            ["user_query"] = query["query"].FirstOrDefault() ?? "",
            ["hits_per_page"] = size.ToString(CultureInfo.InvariantCulture),
            ["aggregations"] = "false",
            ["client_url"] = Display.Source(source) + source.Query
        };
        if (profile || collection)
        {
            parameters["page_type"] = profile ? "account_details" : "collection_details";
            parameters["page_target"] = identifier;
            if (profile) parameters["page_elements"] = "[\"uploads\"]";
        }
        var filters = ArchiveSearchFilters(query);
        if (filters.Count > 0) parameters["filter_map"] = new JavaScriptSerializer().Serialize(filters);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<string>();
        while (results.Count < limit)
        {
            parameters["page"] = page.ToString(CultureInfo.InvariantCulture);
            string queryString = string.Join("&", parameters.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)));
            var endpoint = new Uri(ArchiveOrigin, "services/search/beta/page_production/?" + queryString);
            using var response = await GetFollowing(endpoint, token);
            if (response.StatusCode == HttpStatusCode.BadRequest && results.Count > 0) break;
            response.EnsureSuccessStatusCode();
            var data = Parse(await ReadText(response.Content, token));
            var body = Map(Map(data, "response"), "body");
            var resultSet = profile ? Map(Map(body, "page_elements"), "uploads") : body;
            var hits = Map(resultSet, "hits");
            if (hits == null || !hits.TryGetValue("hits", out var entries) || entries is not System.Collections.IEnumerable rows)
                throw new InvalidDataException("Archive.org did not return the expected search results.");

            var batch = rows.OfType<Dictionary<string, object>>().ToArray();
            int before = results.Count;
            foreach (var entry in batch)
            {
                string match = Get(Map(entry, "fields"), "identifier");
                if (match == null || !ArchiveIdentifier.IsMatch(match) || !seen.Add(match)) continue;
                results.Add(match);
                if (results.Count == limit) break;
            }
            if (batch.Length < size || results.Count == before || results.Count >= (Number(hits, "total") ?? long.MaxValue)) break;
            page++;
        }
        return results;
    }

    private static ILookup<string, string> ArchiveQuery(Uri url) => url.Query.TrimStart('?')
        .Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.Split(new[] { '=' }, 2))
        .ToLookup(pair => WebUtility.UrlDecode(pair[0]), pair => pair.Length == 2 ? WebUtility.UrlDecode(pair[1]) : "");

    private static Dictionary<string, Dictionary<string, string>> ArchiveSearchFilters(ILookup<string, string> query)
    {
        var filters = new Dictionary<string, Dictionary<string, string>>();
        foreach (var (values, action) in new[] { (query["and[]"], "inc"), (query["not[]"], "exc") })
        {
            foreach (string value in values)
            {
                var item = Regex.Match(value, "^([^:]+):\\s*\"([^\"]*)\"$");
                if (item.Success)
                {
                    AddFilter(item.Groups[1].Value, item.Groups[2].Value, action);
                    continue;
                }
                if (action != "inc") continue;
                var range = Regex.Match(value, @"^([^:]+):\s*\[\s*(\d+)\s+TO\s+(\d+)\s*\]$");
                if (!range.Success) continue;
                AddFilter(range.Groups[1].Value, range.Groups[2].Value, "gte");
                AddFilter(range.Groups[1].Value, range.Groups[3].Value, "lte");
            }
        }
        return filters;

        void AddFilter(string field, string value, string operation)
        {
            field = field.Trim();
            if (field == "lending") field = "lending___status";
            if (!filters.TryGetValue(field, out var entries))
                filters[field] = entries = new Dictionary<string, string>();
            entries[value] = operation;
        }
    }
}
