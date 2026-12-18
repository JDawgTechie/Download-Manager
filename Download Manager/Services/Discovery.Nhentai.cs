using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string NhentaiTo = "nhentai.to";
    private const string NhentaiXxx = "nhentai.xxx";
    private const string NhentaiNet = "nhentai.net";
    private static readonly Uri NhentaiApi = new("https://nhentai.net/api/v2/");
    private static readonly Uri NhentaiImages = new("https://i.nhentai.net/");
    private static readonly Regex NhentaiPage = new(@"\A/g/(?<gallery>[0-9]{1,18})(?:/(?<page>[0-9]{1,8}))?/?\z");
    private static readonly Regex NhentaiPath = new(@"\A/?(?:galleries/)?[0-9]+(?:/[\w-]+)*/[0-9]+\.(?:jpe?g|png|gif|webp)\z", RegexOptions.IgnoreCase);
    private static readonly Regex NhentaiImageTag = new("""<img\b(?<attrs>[^>]*)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string NhentaiSite(Uri address) => IsPostVideoAddress(address, NhentaiNet) ? NhentaiNet :
        IsPostVideoAddress(address, NhentaiTo) ? NhentaiTo : IsPostVideoAddress(address, NhentaiXxx) ? NhentaiXxx : null;

    private static Match NhentaiSelection(Uri address) =>
        NhentaiSite(address) != null ? NhentaiPage.Match(address.AbsolutePath) : null;

    private static bool IsNhentaiImage(Uri address) => IsPublishedFileDelivery(address) && NhentaiSite(address) != null &&
        FileNames.Category(address.AbsolutePath) == FileCategory.Images;

    private async Task<Dictionary<string, object>> ReadNhentaiApi(string route, SavedAccount account, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NhentaiApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        if (account != null)
        {
            string key = account.Secret() ?? "";
            if (!Regex.IsMatch(key, @"\Anh[k]_[a-z0-9-]{40,200}\z", RegexOptions.IgnoreCase))
                throw new IOException("Enter the gallery account's API key.");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Key", key);
        }
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("The gallery API is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return null;
        string body = (await ReadText(response.Content, token)).TrimStart();
        return body.StartsWith("{", StringComparison.Ordinal) ? Parse(body) : null;
    }

    private async Task CheckNhentai(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadNhentaiApi("user", account, token);
        if (string.IsNullOrEmpty(Get(profile, "username"))) throw new IOException("The gallery API did not accept the saved key.");
        account.EngineStatus = "API account verified";
    }

    private static Uri NhentaiApiImage(Dictionary<string, object> item)
    {
        string path = Get(item, "path");
        return !string.IsNullOrEmpty(path) && NhentaiPath.IsMatch(path)
            ? new Uri(NhentaiImages, path.TrimStart('/')) : null;
    }

    private async Task<(Uri Page, string Html)> ReadNhentaiPage(Uri address, string site, CancellationToken token)
    {
        return await ReadPublicVideoPost(JPublicAddress(address), site, token);
    }

    private static Uri NhentaiImageFromPage(Uri page, string html)
    {
        foreach (Match tag in NhentaiImageTag.Matches(html ?? ""))
        {
            string attrs = tag.Groups["attrs"].Value;
            string raw = ReadHtmlAttribute(attrs, "data-src");
            if (raw.Length == 0) raw = ReadHtmlAttribute(attrs, "src");
            var image = ReadMediaLink(page, raw);
            if (IsNhentaiImage(image) && NhentaiPath.IsMatch(image.AbsolutePath) &&
                image.AbsolutePath.IndexOf("/thumb", StringComparison.OrdinalIgnoreCase) < 0)
                return image;
        }
        return null;
    }

    private async Task<Package> DiscoverNhentai(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (NhentaiSelection(source) is not { Success: true } selection ||
            account != null && account.Provider is not (NhentaiTo or NhentaiXxx)) return null;
        string site = NhentaiSite(source);
        string id = selection.Groups["gallery"].Value;
        string selected = selection.Groups["page"].Value;
        var package = new Package { Source = source, Destination = destination, Name = id, Account = account };
        var api = site == NhentaiXxx ? null : await ReadNhentaiApi("galleries/" + id, account, token);
        var pages = ArdObjects(api, "pages");
        if (pages.Length > 0)
        {
            var title = Map(api, "title");
            package.Name = FileNames.Safe(id + "_" + (Get(title, "english") ?? Get(title, "japanese") ?? "Gallery"));
            for (int index = 0; index < pages.Length; index++)
            {
                string number = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var image = NhentaiApiImage(pages[index]);
                if (image == null || selected.Length > 0 && selected != number) continue;
                var page = new Uri("https://" + NhentaiNet + "/g/" + id + "/" + number + "/");
                string name = number.PadLeft(pages.Length > 999 ? 4 : pages.Length > 99 ? 3 : 2, '0') + FileNames.Extension(image.AbsolutePath);
                AddEGalleryFile(package, page, name);
                BindFileToAccount(package.Files.Last(), account);
            }
            return package.Files.Count > 0 ? package : null;
        }

        var (listing, html) = await ReadNhentaiPage(source, site, token);
        if (html == null) return null;
        package.Name = FileNames.Safe(id + "_" + EGalleryTitle(listing, html));
        if (selected.Length > 0)
        {
            var image = NhentaiImageFromPage(listing, html);
            if (image != null) AddEGalleryFile(package, listing, selected.PadLeft(2, '0') + FileNames.Extension(image.AbsolutePath));
        }
        else
        {
            var items = MirrorAnchors.Matches(html).Cast<Match>()
                .Select(match => ReadMediaLink(listing, ReadHtmlAttribute(match.Groups["attrs"].Value, "href")))
                .Where(address => NhentaiSite(address) == site).Distinct()
                .Select(address => (Address: address, Match: NhentaiPage.Match(address.AbsolutePath)))
                .Where(item => item.Match.Success && item.Match.Groups["gallery"].Value == id && item.Match.Groups["page"].Length > 0)
                .GroupBy(item => item.Match.Groups["page"].Value).Select(group => group.First());
            foreach (var item in items.OrderBy(item => long.Parse(item.Match.Groups["page"].Value)))
                AddEGalleryFile(package, item.Address, item.Match.Groups["page"].Value.PadLeft(2, '0') + ".jpg");
        }
        return package.Files.Count > 0 ? package : null;
    }

    private async Task<DownloadFile> ResolveQueuedNhentaiImage(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.FileAccount?.Matches(account) == false || saved.RequiresAccount &&
            account?.Provider is not (NhentaiTo or NhentaiXxx)) return null;
        bool IsPage(Uri url) => NhentaiSelection(url) is { Success: true } match && match.Groups["page"].Success;
        var page = IsPage(saved.Url) ? saved.Url : NhentaiSelection(source)?.Success == true ? source : null;
        if (page == null) return null;
        var package = await DiscoverNhentai(page, destination, account, token);
        var matches = package?.Files.Where(file => string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches?.Length != 1 || saved.RequiresAccount && !matches[0].RequiresAccount) return null;
        return await ProbeQueuedFile(saved, matches[0],
            (file, range, cancellation) => OpenNhentaiImage(file, account, range, cancellation), token,
            !IsPage(saved.Url) && IsNhentaiImage(saved.Url) ? saved.Url : null);
    }

    private async Task<HttpResponseMessage> OpenNhentaiImage(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.RequiresAccount &&
            account?.Provider is not (NhentaiTo or NhentaiXxx))
            throw new IOException("Select the saved gallery account for this image.");
        var selection = NhentaiSelection(file.Url);
        string page = selection.Groups["page"].Value;
        string site = NhentaiSite(file.Url);
        Uri media = null;
        if (site != NhentaiXxx && int.TryParse(page, out int index) && index > 0)
        {
            var api = await ReadNhentaiApi("galleries/" + selection.Groups["gallery"].Value, account, token);
            var pages = ArdObjects(api, "pages");
            if (index <= pages.Length) media = NhentaiApiImage(pages[index - 1]);
        }
        if (media == null)
        {
            var (imagePage, html) = await ReadNhentaiPage(file.Url, site, token);
            media = NhentaiImageFromPage(imagePage, html);
        }
        if (!IsNhentaiImage(media)) throw new IOException("The gallery did not publish the selected image.");
        return await OpenKFileDelivery(file, media, range, token, file.Url);
    }
}
