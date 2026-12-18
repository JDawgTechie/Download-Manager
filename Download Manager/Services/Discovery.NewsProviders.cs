using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string PureUsenet = "pureusenet.nl";
    internal const string NewsDemon = "newsdemon.com";
    internal const string NewsGroupDirect = "newsgroupdirect.com";
    internal const string NewsHosting = "newshosting.com";

    private sealed record NewsMemberPortal(Uri Origin, string Login, string Member, string UserField, string PasswordField);
    private sealed class NewsCredentialsRejected(int status) : IOException(
        $"The news server did not accept the news server credentials (status {status}).");

    private static readonly Regex NewsGroupDirectUser = new(
        """Username\s*</th>\s*<td[^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex NewsHostingUser = new(
        """\bUsername\s*</div>\s*<div[^>]*>\s*(?<value>[^<]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex PureUsenetUser = new(
        """>\s*(?<value>[^<>]+?)\s*</div>\s*<a\b[^>]*href=["']/[a-z]+/member/settings["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static NewsMemberPortal NewsPortal(string provider) => provider switch
    {
        PureUsenet => new(new Uri("https://www.pureusenet.nl/"), "en/login", "en/member", "email", "password"),
        NewsDemon => new(new Uri("https://members.newsdemon.com/"), "members/memlogin.php", "members/index.php", "memberid", "password"),
        NewsGroupDirect => new(new Uri("https://newsgroupdirect.com/"), "login-form", "member", "email", "login_password"),
        NewsHosting => new(new Uri("https://controlpanel.newshosting.com/"), "customer/index.php", "customer/index.php", "username", "password"),
        _ => null
    };

    private async Task<string> ReadNewsMemberUsername(SavedAccount account, CancellationToken token)
    {
        var portal = NewsPortal(account.Provider);
        if (portal == null) return null;
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(portal.Origin, new Uri(portal.Origin, portal.Login), jar, token,
            siteName: NewsProviderName(account.Provider));
        var (action, fields) = ReadRegionalForm(portal.Origin, page, html ?? "", (_, form) =>
            HasPublishedFormField(form, portal.UserField) && HasPublishedFormField(form, portal.PasswordField) &&
            !HasPublishedFormField(form, "captcha_code"));
        if (action == null) return null;
        fields[portal.UserField] = account.Name;
        fields[portal.PasswordField] = account.Secret();
        await ReadScopedMemberPage(portal.Origin, action, jar, token, fields, NewsProviderName(account.Provider));
        var (_, member) = await ReadScopedMemberPage(portal.Origin, new Uri(portal.Origin, portal.Member), jar, token,
            siteName: NewsProviderName(account.Provider));
        if (member == null) return null;
        string name = account.Provider switch
        {
            NewsGroupDirect => FilePageValue(NewsGroupDirectUser, member),
            NewsHosting => FilePageValue(NewsHostingUser, member),
            PureUsenet => WebUtility.HtmlDecode(FilePageValue(PureUsenetUser, member)).Trim(),
            _ => ""
        };
        return name.Length > 0 ? name : null;
    }
}
