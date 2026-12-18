using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string MediaFireAccount = "mediafire.com";
    private static readonly Regex MediaFireSessionToken = new(
        """(?:parent\.bqx\(["']|/templates/tos\.php\?token=)(?<value>[a-f0-9]{16,256})""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MediaFireSecurityValue = new(
        """\bsecurity\s*:\s*["'](?<value>[^"']+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<(string Session, CookieContainer Cookies)> OpenMediaFireAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: MediaFireAccount } || string.IsNullOrWhiteSpace(account.Secret()))
            throw new IOException("Enter the MediaFire credentials or an authorized browser session.");
        var jar = ReadJBrowserSession(account, MediaFireOrigin);
        if (jar.GetCookies(MediaFireOrigin)["user"] == null)
        {
            if (string.IsNullOrWhiteSpace(account.Name)) throw new IOException("Enter the MediaFire account email.");
            var (page, html) = await ReadScopedMemberPage(MediaFireOrigin, new Uri(MediaFireOrigin, "/login/"), jar, token, siteName: "MediaFire");
            if (ShareChallenge.IsMatch(html))
                throw new IOException("Complete MediaFire sign-in in your browser and save the browser session.");
            var loginForm = TakefileForms.Matches(html).Cast<Match>().FirstOrDefault(form =>
                ReadHtmlAttribute(form.Groups["attributes"].Value, "id") == "form_login1");
            if (loginForm == null) throw new IOException("MediaFire did not publish the sign-in form.");
            var fields = new Dictionary<string, string>
            {
                ["login_email"] = account.Name,
                ["login_pass"] = account.Secret(),
                ["login_remember"] = "true"
            };
            foreach (Match field in TakefileInputs.Matches(loginForm.Groups["body"].Value))
            {
                string attributes = field.Groups["attributes"].Value;
                string name = ReadHtmlAttribute(attributes, "name");
                if (name.Length > 0 && ReadHtmlAttribute(attributes, "type") == "hidden" && !fields.ContainsKey(name))
                    fields[name] = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "value"));
            }
            string security = FilePageValue(MediaFireSecurityValue, html);
            if (security.Length > 0) fields["security"] = security;
            var endpoint = ReadMediaLink(page, ReadHtmlAttribute(loginForm.Groups["attributes"].Value, "action"));
            if (endpoint == null || endpoint == page) endpoint = new Uri(MediaFireOrigin, "dynamic/client_login/mediafire.php");
            if (!IsTakefileOrigin(MediaFireOrigin, endpoint)) throw new IOException("The MediaFire sign-in form is on a different origin.");
            await ReadScopedMemberPage(MediaFireOrigin, endpoint, jar, token, fields, "MediaFire", request =>
                request.Headers.Referrer = page);
        }
        string user = jar.GetCookies(MediaFireOrigin)["user"]?.Value;
        if (string.IsNullOrWhiteSpace(user) || user.Equals("x", StringComparison.OrdinalIgnoreCase))
            throw new IOException("MediaFire did not accept the saved credentials.");
        var (_, profile) = await ReadScopedMemberPage(MediaFireOrigin, new Uri(MediaFireOrigin, "/myaccount/"), jar, token, siteName: "MediaFire");
        string session = FilePageValue(MediaFireSessionToken, profile);
        if (session.Length == 0) throw new IOException("MediaFire did not provide an account session.");
        return (session, jar);
    }

    private async Task CheckMediaFireAccount(SavedAccount account, CancellationToken token)
    {
        var (session, _) = await OpenMediaFireAccount(account, token);
        var answer = await ReadMediaFireApi("user/get_info.php?format=json", token, session);
        var info = Map(answer, "user_info");
        if (info == null) throw new IOException("MediaFire did not confirm the account.");
        string type = Get(info, "premium");
        account.EngineStatus = type is "yes" or "true" or "1" ? "Signed in (Premium)" : "Signed in";
    }

    internal async Task<DownloadFile> ResolveAccountMediaFireDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        if (!TryMediaFireShare(file.MediaFirePage, out string key, out bool folder) || folder)
            throw new InvalidDataException("The saved MediaFire address is invalid.");
        if (!IsMediaFireAccountFor(file, account))
            throw new InvalidDataException("Select the saved MediaFire account for this file.");
        var (session, jar) = await OpenMediaFireAccount(account, token);
        Dictionary<string, object> response = null;
        try { response = await ReadMediaFireApi("file/get_links.php?quick_key=" + key + "&link_type=direct_download", token, session); }
        catch (InvalidDataException) when (!token.IsCancellationRequested) { }
        Uri address = null;
        foreach (var item in ArdObjects(response, "links"))
        {
            if (!string.Equals(Get(item, "quickkey") ?? key, key, StringComparison.OrdinalIgnoreCase)) continue;
            var published = ReadMediaLink(MediaFireOrigin, Get(item, "direct_download"));
            if (published != null && IsMediaFireDownloadServer(published, key))
            {
                address = published;
                break;
            }
        }
        if (address == null)
        {
            var (page, html) = await ReadScopedMemberPage(MediaFireOrigin, file.MediaFirePage, jar, token, siteName: "MediaFire");
            address = await ResolveMediaFirePageLink(file.MediaFirePage, page, html, key, token);
        }
        if (address == null) throw new IOException("MediaFire did not provide a download for the selected account.");
        return new DownloadFile { Name = file.Name, Url = address, Size = file.Size, Checksum = file.Checksum, HttpPolicy = file.HttpPolicy };
    }
}