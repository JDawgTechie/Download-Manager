using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Cboxera = "cboxera.com";
    private static readonly Uri CboxeraApi = new("https://api.cboxera.com/");
    private static readonly Uri CboxeraLogin = new("https://www.cboxera.com/login/");
    private static readonly SavedHttpPolicy CboxeraApiPolicy = new(Resume: true, Parallel: false, RequestIntervalMilliseconds: 4100,
        ProbeRanges: false);

    private static string CboxeraToken(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: Cboxera }) return null;
        return ReadCboxeraToken(SavedAccount.ReadProtectedValue(account.ProtectedCboxeraToken)) ?? ReadCboxeraToken(account.Secret());
    }

    internal static bool IsCboxeraBrowserAccount(SavedAccount account) =>
        account?.Provider == Cboxera && ReadCboxeraToken(SavedAccount.ReadProtectedValue(account.ProtectedCboxeraToken)) == null &&
        ReadCboxeraToken(account.Secret()) == null;

    internal static string ReadCboxeraToken(string value)
    {
        string secret = value?.Trim();
        if (secret == null) return null;
        if (secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) secret = secret.Substring(7).Trim();
        else if (secret.Count(character => character == '.') != 2 || !secret.StartsWith("eyJ", StringComparison.Ordinal)) return null;
        return ValidPortalToken(secret) ? secret : null;
    }

    private async Task<Dictionary<string, object>> ReadCboxera(string path, string credential, CancellationToken token, object data = null)
    {
        RegisterHttpSpacing(CboxeraApi, CboxeraApiPolicy);
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post, new Uri(CboxeraApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.Accept.ParseAdd("application/json");
        if (data != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(data), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        var result = Parse(await ReadText(response.Content, token));
        return ArdFlag(result, "error") ? null : result;
    }

    private async Task CheckCboxeraAccount(SavedAccount account, CancellationToken token)
    {
        string credential = CboxeraToken(account);
        if (credential == null && IsCboxeraBrowserAccount(account))
        {
            account.EngineStatus = "Browser sign-in";
            return;
        }
        if (credential == null) throw new IOException("Sign in on Cboxera and enter a valid browser session token.");
        var profile = await ReadCboxera("private/user/info", credential, token);
        var subscription = Map(profile, "subscription");
        if (subscription == null) throw new IOException("Cboxera did not accept the saved session token.");
        account.EngineStatus = ArdFlag(subscription, "is_vip") ? "Premium account" : "Signed in";
        string traffic = Get(subscription, "bw_limit") ?? "";
        account.EngineTraffic = ReadPublishedSize(Regex.Replace(traffic.Trim(), @"(?<=[0-9])(?=[a-zA-Z])", " "));
        account.EngineUnlimitedTraffic = false;
    }

    private static bool IsCboxeraDelivery(Uri address) => address is { Scheme: "https" } && IsPostVideoAddress(address, Cboxera);

    private async Task<Uri> RequestCboxeraFile(Uri source, string credential, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file URL for the Cboxera link generator.");
        var data = await ReadCboxera("private/generatelink", credential, token, new { link = source.AbsoluteUri });
        return Uri.TryCreate(Get(data, "dlink"), UriKind.Absolute, out var file) && IsCboxeraDelivery(file) ? file : null;
    }

    internal async Task<IReadOnlyList<Package>> DiscoverViaCboxera(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Cboxera }) throw new IOException("Select an enabled Cboxera account.");
        if (await DiscoverCboxeraGeneratedFile(source, destination, account, token) is { } generated) return new[] { generated };
        var browserPackage = await SelectCboxeraFile(source, destination, token);
        if (browserPackage?.Files.SingleOrDefault() is { } file)
        {
            BindCboxeraFile(file, source, file.Url, account);
            browserPackage.Account = account;
            return new[] { browserPackage };
        }
        throw new IOException("Complete the link on Cboxera and enter the resulting download URL.");
    }

    private async Task<Package> SelectCboxeraFile(Uri source, string destination, CancellationToken token)
    {
        if (RequestBrowserLink == null) return null;
        var (completed, _) = await RequestBrowserLink(CboxeraLogin, token);
        token.ThrowIfCancellationRequested();
        return IsCboxeraDelivery(completed) ? await DiscoverHttpAttachment(source, completed, destination, token,
            IsCboxeraDelivery, getOnUnsupportedHead: true, allowInline: true) : null;
    }

    private static void BindCboxeraFile(DownloadFile file, Uri source, Uri delivery, SavedAccount account)
    {
        file.Url = source;
        file.RequiresAccount = true;
        file.CboxeraAccountName = account.Name;
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        file.HttpPolicy = new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0, ProbeRanges: false);
    }

    private async Task<Package> DiscoverCboxeraGeneratedFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        string credential = CboxeraToken(account);
        var address = credential == null ? null : await RequestCboxeraFile(source, credential, token);
        if (address == null || await DiscoverHttpAttachment(source, address, destination, token, IsCboxeraDelivery,
            getOnUnsupportedHead: true, allowInline: true) is not { } package) return null;
        BindCboxeraFile(package.Files.Single(), source, address, account);
        package.Account = account;
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedCboxera(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.CboxeraAccountName != null && !string.Equals(saved.CboxeraAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        Package package;
        if (account == null)
        {
            if (saved.RequiresAccount || !IsCboxeraDelivery(saved.Url)) return null;
            package = await DiscoverHttpAttachment(saved.Url, saved.Url, destination, token, IsCboxeraDelivery,
                getOnUnsupportedHead: true, allowInline: true);
        }
        else
        {
            var original = IsCboxeraDelivery(saved.Url) ? source : saved.Url;
            if (!IsDebridPublicLink(original) || IsPostVideoAddress(original, Cboxera)) return null;
            package = await DiscoverCboxeraGeneratedFile(original, destination, account, token);
        }
        var candidate = package?.Files.SingleOrDefault();
        if (candidate == null || candidate.Size != saved.Size || !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }

    private async Task<HttpResponseMessage> OpenCboxera(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Cboxera } || !string.Equals(account.Name, file.CboxeraAccountName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved Cboxera session for this file.");
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var cached) &&
            IsCboxeraDelivery(cached))
        {
            var response = await OpenCboxeraDelivery(file, cached, range, token);
            if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                return response;
            response.Dispose();
        }
        string credential = CboxeraToken(account);
        Uri address = credential == null ? null : await RequestCboxeraFile(file.Url, credential, token);
        if (address == null && file.Size is long expected)
        {
            var selected = await SelectCboxeraFile(file.Url, "", token);
            if (selected?.Files.SingleOrDefault() is { } candidate && candidate.Size == expected &&
                string.Equals(candidate.Name, file.Name, StringComparison.OrdinalIgnoreCase)) address = candidate.Url;
        }
        if (address == null) throw new IOException("Cboxera did not return a direct download for the saved file.");
        var renewed = await OpenCboxeraDelivery(file, address, range, token);
        if (renewed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return renewed;
    }

    private async Task<HttpResponseMessage> OpenCboxeraDelivery(DownloadFile file, Uri address, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsCboxeraDelivery(target)) throw new InvalidDataException("The Cboxera file redirected outside its service.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && (IsUnexpectedHtml(response, file) ||
            file.Size is long expected && (response.Content.Headers.ContentRange?.Length ??
                response.Content.Headers.ContentLength) is long size && size != expected))
        {
            using (response) throw new IOException("Cboxera did not return the saved file.");
        }
        return response;
    }
}
