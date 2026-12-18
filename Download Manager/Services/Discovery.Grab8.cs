using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Grab8 = "grab8.com";
    private const string PremLink = "prem.link";
    private static readonly Uri Grab8Origin = new("https://grab8.com/");
    private static readonly Regex Grab8Anchor = new("""<a\b(?<attrs>[^>]+)>""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenGrab8Account(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Grab8 or PremLink })
            throw new IOException("Select an enabled Grab8 account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter a Grab8 password or browser session cookies.");
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, Grab8Origin, secret, Grab8);
        else
        {
            var (page, html) = await ReadScopedMemberPage(Grab8Origin, Grab8Origin, jar, token, siteName: "Grab8");
            var (_, fields) = ReadRegionalForm(Grab8Origin, page, html, (_, form) =>
                form.IndexOf("username", StringComparison.OrdinalIgnoreCase) >= 0 && form.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
            if (fields == null || html.IndexOf("g-recaptcha-response", StringComparison.OrdinalIgnoreCase) >= 0 ||
                html.IndexOf("captcha.php?tp=login", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("Sign in to Grab8 in your browser and enter the session cookies.");
            fields["username"] = account.Name;
            fields["password"] = secret;
            fields["rememberme"] = "true";
            await SendGrab8Action(jar, fields, token);
        }
        var (_, profile) = await ReadScopedMemberPage(Grab8Origin, new Uri(Grab8Origin, "account"), jar, token, siteName: "Grab8");
        if (jar.GetCookies(Grab8Origin)["auth"] == null || jar.GetCookies(Grab8Origin)["user"] == null ||
            profile.IndexOf("Account type", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Grab8 did not accept the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<Dictionary<string, object>> SendGrab8Action(CookieContainer jar, Dictionary<string, string> fields, CancellationToken token)
    {
        var address = new Uri(Grab8Origin, "ajax/action.php");
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = Grab8Origin;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        string cookies = jar.GetCookieHeader(address);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Grab8 returned HTTP {(int)response.StatusCode}.");
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (string value in values)
            {
                try { jar.SetCookies(address, value); }
                catch (CookieException) { }
            }
        }
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateGrab8(SavedAccount account, Uri source, CancellationToken token)
    {
        var jar = await OpenGrab8Account(account, token);
        Uri delivery;
        var accountPage = new Uri(Grab8Origin, "account");
        if ((IsPostVideoAddress(source, Grab8) || IsPostVideoAddress(source, PremLink)) &&
            source.AbsolutePath.Equals("/dl.php", StringComparison.OrdinalIgnoreCase) &&
            HttpUtility.ParseQueryString(source.Query)["id"] is { } id && id.Length is > 0 and <= 18 && id.All(character => character is >= '0' and <= '9'))
        {
            delivery = new Uri(Grab8Origin, "dl.php?id=" + id);
        }
        else
        {
            if (account.Provider == PremLink) throw new IOException("Open the issued Prem.link download link.");
            var data = await SendGrab8Action(jar, new Dictionary<string, string>
            {
                ["action"] = "getlink",
                ["link"] = source.AbsoluteUri
            }, token);
            delivery = ReadMediaLink(Grab8Origin, Get(data, "linkdown"));
            string key = Get(data, "key");
            if ((delivery == null || delivery.AbsolutePath.Equals("/account", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrEmpty(key))
            {
                delivery = null;
                for (int attempt = 0; attempt < 12 && delivery == null; attempt++)
                {
                    if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(10), token);
                    var (page, html) = await ReadScopedMemberPage(Grab8Origin, accountPage, jar, token, siteName: "Grab8");
                    foreach (Match tag in Grab8Anchor.Matches(html))
                    {
                        string attrs = tag.Groups["attrs"].Value;
                        string classes = ReadHtmlAttribute(attrs, "class") ?? "";
                        if (ReadHtmlAttribute(attrs, "data-key") != key &&
                            !classes.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Contains("linkfile-" + key)) continue;
                        string link = ReadHtmlAttribute(attrs, "href");
                        if (!string.IsNullOrWhiteSpace(link) && !link.StartsWith("#", StringComparison.Ordinal)) delivery = ReadMediaLink(page, link);
                        if (delivery != null) break;
                    }
                }
            }
        }
        if (!IsGeneratedFile(delivery, Grab8) || delivery.AbsolutePath.Equals("/account", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Grab8 did not return a file link. Check the link and any pending transfers in your Grab8 account.");
        return (delivery, new SavedHttpPolicy(true, false, 0, MaximumChunks: 1), null);
    }
}
