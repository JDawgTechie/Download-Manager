using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Gb7 = "gb7.pl";
    private static readonly Uri Gb7Origin = new("https://gb7.pl/");
    private static readonly Regex Gb7Logout = new("""\bhref\s*=\s*["']/\?wyloguj\b""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<CookieContainer> OpenGb7Session(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Gb7 }) throw new IOException("Select an enabled GB7 account.");
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the GB7 password or browser session cookies.");
        var jar = new CookieContainer();
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, Gb7Origin, secret, Gb7);
        else
        {
            var (page, html) = await ReadScopedMemberPage(Gb7Origin, new Uri(Gb7Origin, "login"), jar, token, siteName: "GB7");
            var (action, fields) = ReadRegionalForm(Gb7Origin, page, html, (_, body) =>
                body.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0);
            if (action == null) throw new IOException("Complete GB7 sign-in in your browser and enter the session cookies.");
            fields["login"] = account.Name;
            fields["password"] = secret;
            await ReadScopedMemberPage(Gb7Origin, action, jar, token, fields, "GB7");
        }
        var (_, profile) = await ReadScopedMemberPage(Gb7Origin, new Uri(Gb7Origin, "mojekonto"), jar, token, siteName: "GB7");
        if (!Gb7Logout.IsMatch(profile)) throw new IOException("GB7 did not confirm the saved account.");
        account.EngineStatus = "Signed in";
        return jar;
    }

    private async Task<string> GenerateGb7Link(SavedAccount account, Uri source, CancellationToken token)
    {
        var jar = await OpenGb7Session(account, token);
        var generator = new Uri(Gb7Origin, "mojekonto/sciagaj");
        var (_, form) = await ReadScopedMemberPage(Gb7Origin, generator, jar, token, siteName: "GB7");
        if (!Gb7Logout.IsMatch(form) || ShareChallenge.IsMatch(form))
            throw new IOException("GB7 did not make the link generator available.");
        var (_, selected) = await ReadScopedMemberPage(Gb7Origin, generator, jar, token,
            new Dictionary<string, string> { ["step"] = "1", ["content"] = source.AbsoluteUri }, "GB7");
        if (ShareChallenge.IsMatch(selected) ||
            !Regex.IsMatch(selected, """\bname\s*=\s*["']?0(?:["'\s>])""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new IOException("GB7 did not offer a download for this link.");
        var (page, result) = await ReadScopedMemberPage(Gb7Origin, generator, jar, token,
            new Dictionary<string, string> { ["step"] = "2", ["0"] = "on" }, "GB7");
        foreach (Match link in AlphaEpisodeAnchors.Matches(result))
        {
            if (!WebUtility.HtmlDecode(AlphaMarkupTags.Replace(link.Groups["label"].Value, "")).Trim().Equals("Pobierz", StringComparison.OrdinalIgnoreCase)) continue;
            var address = ReadMediaLink(page, ReadHtmlAttribute(link.Groups["attributes"].Value, "href"));
            if (address != null) return address.AbsoluteUri;
        }
        throw new IOException("GB7 did not return a download link.");
    }
}
