using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string ExtMatrix = "extmatrix.com";
    private static readonly Uri ExtMatrixOrigin = new("https://www.extmatrix.com/");
    private static readonly Regex ExtMatrixPath = new(@"\A/(?:v2/)?files/(?<id>[a-zA-Z0-9]{1,128})(?:/[^/]+)?/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ExtMatrixId = new(@"\A[a-zA-Z0-9]{1,128}\z", RegexOptions.CultureInvariant);

    private async Task<Dictionary<string, object>> ReadExtMatrix(string route, CookieContainer jar, Uri page,
        object body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(ExtMatrixOrigin, "v2/api/" + route));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = page;
        request.Headers.TryAddWithoutValidation("Origin", ExtMatrixOrigin.GetLeftPart(UriPartial.Authority));
        if (body != null) request.Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json");
        string cookie = jar.GetCookieHeader(request.RequestUri);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await SendForHeaders(request, token);
        if (response.Headers.TryGetValues("Set-Cookie", out var updates))
            foreach (string value in updates)
                try { jar.SetCookies(request.RequestUri, value); }
                catch (CookieException) { }
        if (response.Content.Headers.ContentType?.MediaType != "application/json" && !response.IsSuccessStatusCode)
            throw new IOException($"ExtMatrix returned HTTP {(int)response.StatusCode}.");
        var data = Parse(await ReadText(response.Content, token));
        string failure = Get(Map(data, "error"), "code");
        if (failure == "captcha_required") throw new IOException("Complete ExtMatrix sign-in in your browser and enter the session cookies.");
        if (!response.IsSuccessStatusCode || !string.IsNullOrWhiteSpace(failure))
            throw new IOException("ExtMatrix did not accept the request.");
        return data;
    }

    private async Task<CookieContainer> OpenExtMatrixAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: ExtMatrix }) throw new IOException("Select an enabled ExtMatrix account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the ExtMatrix password or saved session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
        {
            ImportTakefileSession(jar, ExtMatrixOrigin, secret, ExtMatrix);
            var (_, profile) = await ReadScopedMemberPage(ExtMatrixOrigin, new Uri(ExtMatrixOrigin, "v2/account"), jar, token, siteName: "ExtMatrix");
            if (!Regex.IsMatch(profile, @"\b(?:userId\s*:\s*[1-9][0-9]*|/auth/logout|/logout)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                throw new IOException("ExtMatrix did not confirm the saved session.");
            account.EngineStatus = Regex.IsMatch(profile, @"\bisPremium\s*:\s*true\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) ?
                "Signed in (Premium)" : "Signed in";
        }
        else
        {
            var result = await ReadExtMatrix("auth/login", jar, new Uri(ExtMatrixOrigin, "v2/login"),
                new { login = account.Name, password = secret }, token);
            var user = Map(result, "user");
            if (user == null) throw new IOException("ExtMatrix did not confirm the sign-in.");
            account.EngineStatus = ArdFlag(user, "isPremium") ? "Signed in (Premium)" : "Signed in";
        }
        return jar;
    }

    private async Task<Package> DiscoverExtMatrix(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, ExtMatrix) || account != null && account is not { Enabled: true, Provider: ExtMatrix }) return null;
        var match = ExtMatrixPath.Match(source.AbsolutePath);
        if (!match.Success) return null;
        string id = match.Groups["id"].Value;
        var page = new Uri(ExtMatrixOrigin, "v2/files/" + id);
        var jar = account == null ? new CookieContainer() : await OpenExtMatrixAccount(account, token);
        var data = await ReadExtMatrix("download/" + id, jar, page, null, token);
        var info = Map(data, "file");
        string name = Get(info, "name");
        if (string.IsNullOrWhiteSpace(name) || ArdFlag(info, "unavailable")) return null;
        bool premium = ArdFlag(info, "premiumOnly");
        if (premium && account?.EngineStatus != "Signed in (Premium)") throw new IOException("Select the ExtMatrix premium account for this file.");
        name = FileNames.Safe(name);
        var package = new Package { Source = source, Destination = destination, Name = name, Account = account };
        package.Files.Add(new DownloadFile { Url = page, Name = name, Size = Number(info, "size"), Category = FileNames.Category(name),
            ExtMatrixId = id, ExtMatrixAccountName = account?.Name, RequiresAccount = account != null,
            HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: account == null ? 1 : 0) });
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedExtMatrix(DownloadFile file, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (file.RequiresAccount && account == null ||
            file.ExtMatrixAccountName != null && !string.Equals(file.ExtMatrixAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        bool IsShare(Uri uri) => IsPostVideoAddress(uri, ExtMatrix) && ExtMatrixPath.IsMatch(uri.AbsolutePath);
        var page = IsShare(file.Url) ? file.Url : IsShare(source) ? source : null;
        if (page == null) return null;
        string savedId = file.ExtMatrixId;
        if (savedId != null && ExtMatrixPath.Match(page.AbsolutePath).Groups["id"].Value != savedId) return null;
        var current = (await DiscoverExtMatrix(page, destination, account, token))?.Files.SingleOrDefault();
        return string.Equals(current?.Name, file.Name, StringComparison.OrdinalIgnoreCase)
            ? RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file)) : null;
    }

    private async Task<HttpResponseMessage> OpenExtMatrixFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token)
    {
        if (!IsTakefileOrigin(ExtMatrixOrigin, file.Url) || !ExtMatrixId.IsMatch(file.ExtMatrixId) || file.RequiresAccount &&
            (account is not { Enabled: true, Provider: ExtMatrix } || !string.Equals(account.Name, file.ExtMatrixAccountName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The saved ExtMatrix link or account is unavailable.");
        var jar = file.RequiresAccount ? await OpenExtMatrixAccount(account, token) : new CookieContainer();
        Uri address;
        if (file.RequiresAccount)
        {
            var data = await ReadExtMatrix("download/" + file.ExtMatrixId + "/link", jar, file.Url, new Dictionary<string, object>(), token);
            Uri.TryCreate(Get(data, "url"), UriKind.Absolute, out address);
        }
        else if (RequestBrowserLink != null) (address, _) = await RequestBrowserLink(file.Url, token);
        else address = null;
        if (address == null || !IsDebridPublicLink(address) || address.Scheme != "https")
            throw new IOException("ExtMatrix did not return a file link.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (target.Scheme != "https" || !IsDebridPublicLink(target)) throw new InvalidDataException("ExtMatrix redirected to an invalid file address.");
            if (IsTakefileOrigin(ExtMatrixOrigin, target))
            {
                string cookie = jar.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("ExtMatrix returned a page instead of a file.");
        }
        return response;
    }
}
