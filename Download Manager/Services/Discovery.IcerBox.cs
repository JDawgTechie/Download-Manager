using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string IcerBox = "icerbox.com";
    internal const string IcerBiz = "icerbox.biz";
    private static readonly Uri IcerBoxApi = new("https://icerbox.com/api/v1/");
    private static readonly Uri IcerBizOrigin = new("https://www.icerbox.biz/");
    private static readonly Regex IcerBoxPath = new(@"\A/(?:(?<folder>folder)/)?(?<value>[a-z0-9]{8})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcerBoxId = new(@"\A[a-z0-9]{8}\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcerBizPath = new(@"\A/(?:watch|view)/(?<value>[a-z0-9]{1,120})/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex IcerBizDelivery = new("""["'](?<value>https://[^/"'<>\s]+/d/[^"'<>\s]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private readonly ConditionalWeakTable<DownloadFile, IcerTicket> icerTickets = new();

    private sealed class IcerTicket
    {
        internal SemaphoreSlim Gate { get; } = new(1);
        internal SavedAccount Account { get; set; }
        internal Uri Address { get; set; }
        internal DateTimeOffset Requested { get; set; }
    }

    internal static bool IsIcerBiz(Uri address) =>
        (IsPostVideoAddress(address, IcerBiz) || IsPostVideoAddress(address, "nitrobit.net")) && IcerBizPath.IsMatch(address.AbsolutePath);

    private async Task<Dictionary<string, object>> ReadIcerBox(string resource, string bearer, Dictionary<string, string> form,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, new Uri(IcerBoxApi, resource));
        if (form != null) request.Content = new FormUrlEncodedContent(form);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        using var reply = await SendForHeaders(request, token);
        if ((int)reply.StatusCode == 429) throw new IOException("IcerBox requires a browser sign-in or an access token right now.");
        if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("IcerBox did not authorize the request.");
        if (reply.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("The IcerBox file or folder is unavailable.");
        reply.EnsureSuccessStatusCode();
        return Parse(await ReadText(reply.Content, token));
    }

    private async Task<string> OpenIcerBox(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: IcerBox } || string.IsNullOrWhiteSpace(account.Name))
            throw new IOException("Select an enabled IcerBox account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter an IcerBox password or Bearer access token.");
        if (secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && ValidPortalToken(secret.Substring(7).Trim()))
            return secret.Substring(7).Trim();
        var result = await ReadIcerBox("auth/login", null, new Dictionary<string, string>
        {
            ["email"] = account.Name, ["password"] = secret
        }, token);
        string bearer = Get(result, "token");
        if (!ValidPortalToken(bearer)) throw new IOException("IcerBox did not accept the saved credentials.");
        return bearer;
    }

    private async Task CheckIcerBox(SavedAccount account, CancellationToken token)
    {
        string bearer = await OpenIcerBox(account, token);
        var profile = Map(await ReadIcerBox("user/account", bearer, null, token), "data");
        if (profile == null) throw new IOException("IcerBox did not confirm the account.");
        account.EngineStatus = ArdFlag(profile, "has_premium") ? "Signed in (Premium)" : "Signed in";
    }

    private static void CheckIcerBiz(SavedAccount account)
    {
        if (string.IsNullOrWhiteSpace(account.Secret())) throw new IOException("Enter the IcerBox.biz access code.");
        account.EngineStatus = "Access code checked at download";
    }

    private async Task<Package> DiscoverIcerBox(Uri source, string destination, SavedAccount account, bool expand, CancellationToken token)
    {
        bool biz = IsIcerBiz(source);
        if (biz)
        {
            if (account != null && account.Provider != IcerBiz) return null;
            string bizId = FilePageValue(IcerBizPath, source.AbsolutePath);
            var page = new Uri(IcerBizOrigin, "view/" + bizId);
            var (current, html) = await ReadPublicVideoPost(page, IcerBiz, token);
            if (html == null) return null;
            string name = EGalleryTitle(current, html);
            var result = new Package { Source = source, Destination = destination, Name = name, Account = account };
            AddEGalleryFile(result, current, name);
            var entry = result.Files[0];
            entry.RequiresAccount = true;
            entry.FFilePage = new PublishedFilePage(IcerBiz, current, account?.Name, null);
            entry.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            return result;
        }
        if (!IsPostVideoAddress(source, IcerBox) || account != null && account.Provider != IcerBox) return null;
        var route = IcerBoxPath.Match(source.AbsolutePath);
        if (!route.Success || route.Groups["folder"].Success && !expand) return null;
        string id = route.Groups["value"].Value;
        var package = new Package { Source = source, Destination = destination, Name = id, Account = account };
        if (route.Groups["folder"].Success)
        {
            var pending = new Queue<(string Id, string Folder)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Enqueue((id, null));
            while (pending.Count > 0 && seen.Count < 1500)
            {
                var node = pending.Dequeue();
                if (!seen.Add(node.Id)) continue;
                var response = await ReadIcerBox("folder?id=" + node.Id, null, null, token);
                var folder = Map(response, "data") ?? response;
                if (node.Folder == null) package.Name = Get(folder, "name") ?? package.Name;
                foreach (var record in ArdObjects(folder, "files")) AddFile(record, Get(record, "id"), node.Folder);
                foreach (var child in ArdObjects(folder, "folders"))
                {
                    string childId = Get(child, "id");
                    if (IcerBoxId.IsMatch(childId ?? ""))
                        pending.Enqueue((childId, Path.Combine(node.Folder ?? "", FileNames.Safe(Get(child, "name") ?? childId))));
                }
            }
        }
        else
        {
            var response = await ReadIcerBox("files?ids=" + id, null, null, token);
            var record = ArdObjects(response, "data").FirstOrDefault(item => id.Equals(Get(item, "id"), StringComparison.OrdinalIgnoreCase));
            if (record == null || !string.Equals(Get(record, "status") ?? "active", "active", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("The IcerBox file is unavailable.");
            package.Name = Get(record, "name") ?? id;
            AddFile(record, id, null);
        }
        return package.Files.Count == 0 ? null : package;

        void AddFile(Dictionary<string, object> record, string fileId, string folder)
        {
            if (!IcerBoxId.IsMatch(fileId ?? "")) return;
            var page = new Uri("https://icerbox.com/" + fileId);
            AddEGalleryFile(package, page, Get(record, "name") ?? fileId, Number(record, "size"));
            var file = package.Files.Last();
            file.RelativeFolder = folder;
            file.RequiresAccount = true;
            file.FFilePage = new PublishedFilePage(IcerBox, page, account?.Name, null);
            file.HttpPolicy = new SavedHttpPolicy(true, true, 0);
            string md5 = Get(record, "md5");
            if (md5 is { Length: 32 } && md5.All(Uri.IsHexDigit)) file.Checksum = md5;
        }
    }

    private async Task<Uri> ResolveIcerBox(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var saved = file.FFilePage;
        if (account is not { Enabled: true } || account.Provider != saved.Provider)
            throw new IOException($"Select an enabled {saved.Provider} account.");
        var ticket = icerTickets.GetOrCreateValue(file);
        await ticket.Gate.WaitAsync(token);
        try
        {
            if (ticket.Address != null && ReferenceEquals(ticket.Account, account) &&
                ticket.Requested.AddMinutes(2) > DateTimeOffset.UtcNow) return ticket.Address;
            Uri address;
            if (saved.Provider == IcerBox)
            {
                string id = FilePageValue(IcerBoxPath, saved.Page.AbsolutePath);
                if (!IcerBoxId.IsMatch(id)) return null;
                string bearer = await OpenIcerBox(account, token);
                var response = await ReadIcerBox("dl/ticket", bearer, new Dictionary<string, string> { ["file"] = id }, token);
                address = ReadMediaLink(saved.Page, Get(response, "url"));
            }
            else
            {
                CheckIcerBiz(account);
                string id = FilePageValue(IcerBizPath, saved.Page.AbsolutePath);
                if (id.Length == 0) return null;
                var endpoint = new Uri(IcerBizOrigin, "ajax/unlock.php?password=" + Uri.EscapeDataString(account.Secret()) +
                    "&file=" + id + "&keep=false");
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.Referrer = saved.Page;
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                using var response = await SendForHeaders(request, token);
                response.EnsureSuccessStatusCode();
                string html = await ReadText(response.Content, token);
                address = ReadMediaLink(saved.Page, FilePageValue(IcerBizDelivery, html));
                if (address == null)
                    foreach (Match tag in AlphaEpisodeAnchors.Matches(html))
                    {
                        string attrs = tag.Groups["attributes"].Value;
                        if (ReadHtmlAttribute(attrs, "id") != "download") continue;
                        address = ReadMediaLink(saved.Page, ReadHtmlAttribute(attrs, "href"));
                        if (address != null) break;
                    }
                if (address != null) account.EngineStatus = "Access code accepted";
            }
            if (address == null) throw new IOException($"{saved.Provider} did not provide a downloadable ticket. Check the account and transfer quota.");
            ticket.Account = account;
            ticket.Address = address;
            ticket.Requested = DateTimeOffset.UtcNow;
            return address;
        }
        finally { ticket.Gate.Release(); }
    }
}
