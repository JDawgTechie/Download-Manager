using System.Globalization;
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
    internal const string DataHu = "data.hu";
    private static readonly Uri DataHuOrigin = new("https://data.hu/");
    private static readonly Regex DataHuFilePath = new(
        @"\A/get/(?<id>[0-9]{1,18})/(?<name>[^/]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DataHuDeliveryPath = new(
        @"\A/get/(?<id>[0-9]{1,18})/[0-9]{1,18}/(?<name>[^/]+)/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DataHuFolderPath = new(@"\A/dir/[a-zA-Z0-9]+/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex DataHuSize = new(@"\A\s*(?<size>[0-9]+(?:[.,][0-9]+)?)\s*(?<unit>[kKmMgGtT]?[bB])?\s*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex DataHuDirectLink = new(
        """https://ddl[0-9]+\.data\.hu/get/[0-9]+/[0-9]+/[^<>"'\s]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex DataHuChecksum = new(@"\A(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{40})\z", RegexOptions.CultureInvariant);

    private async Task<Dictionary<string, object>> ReadDataHuApi(string operation, string argument, string value, SavedAccount account,
        CancellationToken token)
    {
        var parameters = HttpUtility.ParseQueryString("");
        parameters["act"] = operation;
        if (argument != null) parameters[argument] = value;
        if (account != null)
        {
            string secret = account.Secret();
            if (account is not { Enabled: true, Provider: DataHu } || string.IsNullOrWhiteSpace(account.Name) ||
                string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the saved Data.hu username and password.");
            parameters["username"] = account.Name;
            parameters["password"] = secret;
        }
        var address = new UriBuilder(DataHuOrigin) { Path = "/api.php", Query = parameters.ToString() }.Uri;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) throw new IOException($"Data.hu returned HTTP {(int)response.StatusCode}.");
            var result = Parse(await ReadText(response.Content, token));
            if (result == null || Get(result, "error") is { } error && error != "0")
                throw new IOException("Data.hu did not accept the request. Check account access or file availability.");
            return result;
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested) { throw new IOException("Data.hu could not be reached."); }
        catch (ArgumentException) { throw new IOException("Data.hu returned an invalid API response."); }
    }

    private async Task CheckDataHuAccount(SavedAccount account, CancellationToken token)
    {
        var result = await ReadDataHuApi("check_login_data", null, null, account, token);
        if (string.IsNullOrWhiteSpace(Get(result, "expiration_date")) && Get(result, "error") != "0")
            throw new IOException("Data.hu did not confirm the saved premium account.");
        account.EngineStatus = "Premium account";
    }

    private static bool IsDataHuFile(Uri address) => IsPostVideoAddress(address, DataHu) && DataHuFilePath.IsMatch(address.AbsolutePath);
    private static bool IsDataHuFolder(Uri address) => IsPostVideoAddress(address, DataHu) && DataHuFolderPath.IsMatch(address.AbsolutePath);
    private static bool IsDataHuDirect(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, DataHu) &&
        DataHuDeliveryPath.IsMatch(address.AbsolutePath);

    private static string DataHuFileId(Uri address) => DataHuFilePath.Match(address.AbsolutePath).Groups["id"].Value;
    private static Uri DataHuCanonical(Uri address) => new(DataHuOrigin, address.AbsolutePath.TrimEnd('/'));

    private static long? ParseDataHuSize(string text)
    {
        var match = DataHuSize.Match(text ?? "");
        if (!match.Success || !decimal.TryParse(match.Groups["size"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal size)) return null;
        decimal unit = match.Groups["unit"].Value.ToUpperInvariant() switch
        {
            "KB" => 1024m, "MB" => 1048576m, "GB" => 1073741824m, "TB" => 1099511627776m, _ => 1m
        };
        return size >= 0 && size <= long.MaxValue / unit ? (long)(size * unit) : (long?)null;
    }

    private async Task<Package> DiscoverDataHu(Uri source, string destination, SavedAccount account, bool expandFolders,
        CancellationToken token, bool allowBrowser = true)
    {
        if (!IsDataHuFile(source) && (!expandFolders || !IsDataHuFolder(source))) return null;
        if (account != null && account.Provider != DataHu) return null;
        var package = new Package { Source = source, Destination = destination, Account = account };
        var items = new Dictionary<string, (Uri Address, string Folder)>();
        if (IsDataHuFile(source))
        {
            var file = DataHuCanonical(source);
            items.Add(DataHuFileId(file), (file, null));
        }
        else
        {
            var folder = new UriBuilder(source) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
            var seen = new HashSet<Uri>();
            var pending = new Queue<(Uri Page, string Folder)>();
            pending.Enqueue((folder, null));
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var (address, relative) = pending.Dequeue();
                if (!seen.Add(address)) continue;
                if (seen.Count > 10000) throw new IOException("The Data.hu folder contains too many listing pages.");
                var (page, html) = await ReadDataHuListing(address, token);
                if (html == null) continue;
                if (package.Name == null)
                {
                    string title = WebUtility.HtmlDecode(PostVideoTitle.Match(html).Groups["title"].Value).Trim();
                    package.Name = FileNames.Safe(title.Length > 0 ? title : page.Segments.Last().Trim('/'));
                }
                foreach (Match anchor in AlphaEpisodeAnchors.Matches(html))
                {
                    string attrs = anchor.Groups["attributes"].Value;
                    string value = WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "href"));
                    if (value.Length == 0 || !Uri.TryCreate(page, value, out var target) || !IsPostVideoAddress(target, DataHu)) continue;
                    if (IsDataHuFile(target))
                    {
                        string id = DataHuFileId(target);
                        if (!items.ContainsKey(id)) items[id] = (DataHuCanonical(target), relative);
                    }
                    else if (IsDataHuFolder(target))
                    {
                        var secure = new UriBuilder(target) { Scheme = "https", Port = -1, Fragment = "" }.Uri;
                        string[] classes = ReadHtmlAttribute(attrs, "class").Split(' ');
                        if (target.AbsolutePath.TrimEnd('/') == page.AbsolutePath.TrimEnd('/'))
                        {
                            if (classes.Contains("next_page_link") && int.TryParse(HttpUtility.ParseQueryString(target.Query)["page"], out _))
                                pending.Enqueue((secure, relative));
                            continue;
                        }
                        string name = WebUtility.HtmlDecode(AlphaMarkupTags.Replace(anchor.Groups["label"].Value, "")).Trim();
                        pending.Enqueue((secure, Path.Combine(relative ?? "", FileNames.Safe(name.Length > 0 ? name : target.Segments.Last().Trim('/')))));
                    }
                }
            }
            if (items.Count == 0 && allowBrowser && RequestBrowserLink != null)
            {
                var (selected, _) = await RequestBrowserLink(folder, token);
                if (IsDataHuFile(selected)) return await DiscoverDataHu(selected, destination, account, false, token);
                if (IsDataHuDirect(selected))
                    return await DiscoverHttpAttachment(source, selected, destination, token, IsDataHuDirect, getOnUnsupportedHead: true);
            }
        }

        var files = items.Values.ToArray();
        for (int index = 0; index < files.Length; index += 20)
        {
            var batch = files.Skip(index).Take(20).ToArray();
            var result = await ReadDataHuApi("check_download_links", "links",
                string.Join(",", batch.Select(item => item.Address.AbsoluteUri)), null, token);
            var listing = Map(result, "link_info");
            foreach (var item in batch)
            {
                var info = Map(listing, item.Address.AbsoluteUri);
                if (!string.Equals(Get(info, "status"), "online", StringComparison.OrdinalIgnoreCase)) continue;
                string name = Get(info, "filename");
                if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(item.Address.Segments.Last());
                name = FileNames.Safe(name);
                string checksum = Get(info, "sha1") ?? "";
                if (!DataHuChecksum.IsMatch(checksum)) checksum = Get(info, "md5") ?? "";
                string sizeText = Get(info, "filesize");
                long? exactSize = Number(info, "filesize_bytes");
                long? size = exactSize ?? ParseDataHuSize(sizeText);
                bool needsAccount = Get(info, "info")?.IndexOf("only premium", StringComparison.OrdinalIgnoreCase) >= 0;
                package.Files.Add(new DownloadFile
                {
                    Url = item.Address, Name = name, Category = FileNames.Category(name), RelativeFolder = item.Folder,
                    Size = size, HasEstimatedSize = exactSize == null && size.HasValue &&
                        (sizeText.IndexOfAny(new[] { '.', ',' }) >= 0 || DataHuSize.Match(sizeText).Groups["unit"].Length > 1),
                    Checksum = DataHuChecksum.IsMatch(checksum) ? checksum : null,
                    RequiresAccount = account != null || needsAccount, DataHuAccountName = account?.Name,
                    HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: account != null, RequestIntervalMilliseconds: 0,
                        MaximumActiveFiles: account != null ? 4 : 1)
                });
            }
        }

        if (package.Files.Count == 0) return null;
        package.Name ??= package.Files[0].Name;
        if (account == null && package.Files.Count == 1 && IsDataHuFile(source) && !package.Files[0].RequiresAccount &&
            allowBrowser && RequestBrowserLink != null)
        {
            var (_, listing) = await ReadDataHuListing(package.Files[0].Url, token);
            if (listing != null && IsDataHuChallenge(listing))
            {
                var (selected, _) = await RequestBrowserLink(source, token);
                if (IsDataHuDeliveryFor(selected, package.Files[0].Url) &&
                    await DiscoverHttpAttachment(source, selected, destination, token, IsDataHuDirect,
                        getOnUnsupportedHead: true) is { } browserFile)
                {
                    var file = browserFile.Files.Single();
                    file.Url = package.Files[0].Url;
                    file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(selected.AbsoluteUri);
                    file.Checksum = package.Files[0].Checksum;
                    file.HttpPolicy = package.Files[0].HttpPolicy;
                    return browserFile;
                }
                throw new IOException("Select the download link after completing the Data.hu browser step.");
            }
        }
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedDataHu(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (saved.RequiresAccount && account == null || saved.FileAccount?.Matches(account) == false || saved.DataHuAccountName is { } accountName &&
            !string.Equals(account?.Name, accountName, StringComparison.OrdinalIgnoreCase)) return null;
        var properties = ReadQueuedProperties(saved);
        var cached = DirectHttpAddress(saved.Url?.OriginalString);
        string stored = SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery);
        if (!IsDataHuDirect(cached) && Uri.TryCreate(string.IsNullOrEmpty(stored) ? Get(properties,
            account == null ? "directlink" : "dllink_premium") : stored, UriKind.Absolute, out var delivery) && IsDataHuDirect(delivery))
            cached = delivery;
        bool IsOriginal(Uri address) => IsDataHuFile(address) && (!IsDataHuDirect(cached) || IsDataHuDeliveryFor(cached, address));
        var main = DirectHttpAddress(Get(properties, "mainlink"));
        var page = IsOriginal(saved.Url) ? saved.Url : IsOriginal(source) ? source : IsOriginal(main) ? main :
            (ReadQueuedStreamPages(saved, source, IsOriginal).GroupBy(DataHuFileId, StringComparer.Ordinal).Take(2).ToArray() is
                { Length: 1 } originals ? originals[0].First() : null);
        if (page == null && IsDataHuDirect(cached))
        {
            var path = DataHuDeliveryPath.Match(cached.AbsolutePath);
            page = new Uri(DataHuOrigin, "get/" + path.Groups["id"].Value + "/" + path.Groups["name"].Value);
        }
        if (page == null) return null;
        var package = await DiscoverDataHu(page, destination, account, false, token, allowBrowser: false);
        var current = package?.Files.SingleOrDefault();
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (current.RequiresAccount && account == null) return null;
        current.RelativeFolder = saved.RelativeFolder;
        BindFileToAccount(current, account);
        if (IsDataHuDeliveryFor(cached, current.Url)) current.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
        if (current.Size == null || current.HasEstimatedSize)
        {
            using var response = await OpenDataHu(current, account, (request, _) =>
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.AcceptEncoding.ParseAdd("identity");
            }, token, allowBrowser: false);
            if (!response.IsSuccessStatusCode) return null;
            current.Size = response.Content.Headers.ContentRange?.Length ??
                (response.StatusCode == HttpStatusCode.OK ? response.Content.Headers.ContentLength : null);
            current.HasEstimatedSize = false;
        }
        return current.Size.HasValue ? RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved)) : null;
    }

    private async Task<(Uri Page, string Html)> ReadDataHuListing(Uri address, CancellationToken token)
    {
        using var response = await GetFollowing(address, token, (_, next) =>
        {
            if (next.Scheme != "https" || !IsPostVideoAddress(next, DataHu))
                throw new InvalidDataException("Data.hu redirected outside the share site.");
        });
        if (!response.IsSuccessStatusCode) return default;
        string html = await ReadText(response.Content, token);
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var json = new JavaScriptSerializer().DeserializeObject(html);
            if (json is string markup) html = markup;
            else if (json is Dictionary<string, object> data)
                html = Get(data, "html") ?? Get(data, "content") ?? "";
        }
        return (response.RequestMessage.RequestUri, html);
    }

    private static bool IsDataHuChallenge(string html) => ShareChallenge.IsMatch(html) ||
        html.IndexOf("captcha_form", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool IsDataHuDeliveryFor(Uri address, Uri page) => IsDataHuDirect(address) && IsDataHuFile(page) &&
        DataHuDeliveryPath.Match(address.AbsolutePath).Groups["id"].Value == DataHuFileId(page);

    private async Task<HttpResponseMessage> OpenDataHu(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token, bool allowBrowser = true)
    {
        if (file.DataHuAccountName != null && (!string.Equals(account?.Name, file.DataHuAccountName,
            StringComparison.OrdinalIgnoreCase) || account?.Provider != DataHu))
            throw new IOException("Select the saved Data.hu account for this file.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsDataHuDeliveryFor(cached, file.Url))
        {
            var existing = await OpenDataHuDelivery(file, cached, range, token);
            if (existing.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                return existing;
            existing.Dispose();
        }
        Uri delivery = file.Url;
        if (!IsDataHuDirect(delivery))
        {
            string link;
            if (account?.Provider == DataHu)
                link = Get(await ReadDataHuApi("get_direct_link", "link", file.Url.AbsoluteUri, account, token), "direct_link");
            else
            {
                if (file.RequiresAccount) throw new IOException("This Data.hu file requires a premium account.");
                var (_, html) = await ReadDataHuListing(file.Url, token);
                if (html == null || IsDataHuChallenge(html))
                {
                    if (!allowBrowser || RequestBrowserLink == null)
                        throw new IOException("Open the Data.hu share in your browser to complete its download step.");
                    var (selected, _) = await RequestBrowserLink(file.Url, token);
                    token.ThrowIfCancellationRequested();
                    link = IsDataHuDeliveryFor(selected, file.Url) ? selected.AbsoluteUri : null;
                }
                else link = DataHuDirectLink.Match(WebUtility.HtmlDecode(html)).Value;
            }
            if (!Uri.TryCreate(link, UriKind.Absolute, out delivery) || !IsDataHuDeliveryFor(delivery, file.Url))
                throw new IOException("Data.hu did not provide a downloadable file.");
        }
        var response = await OpenDataHuDelivery(file, delivery, range, token);
        if (response.IsSuccessStatusCode && IsDataHuFile(file.Url)) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        return response;
    }

    private async Task<HttpResponseMessage> OpenDataHuDelivery(DownloadFile file, Uri delivery, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var response = await GetFollowing(delivery, token, (request, target) =>
        {
            if (!IsDataHuDirect(target)) throw new InvalidDataException("The Data.hu file redirected outside its download service.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            !file.HasEstimatedSize && file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long actual && actual != expected))
        {
            using (response) throw new IOException("Data.hu returned a page instead of the requested file.");
        }
        return response;
    }
}
