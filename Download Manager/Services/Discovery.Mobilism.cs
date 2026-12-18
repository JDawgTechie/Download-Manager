using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Mobilism = "mobilism.org";
    private static readonly Uri MobilismOrigin = new("https://mblservices.org/");
    private static readonly Uri MobilismDownloader = new(MobilismOrigin, "amember/downloader/downloader/app/bindex3.php");
    private static readonly Regex MobilismGenerated = new(
        """["'](?<value>(?:https://mblservices\.org)?/[^"'<>]*?/downloader/app/files/[^"'<>]+)["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex MobilismDownloadLabel = new(
        """\bDownload:\s*<a\b[^>]*href=["'](?<value>[^"'<>]+)""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool HasPublishedFormField(string html, string name) => TakefileInputs.Matches(html ?? "").Cast<Match>()
        .Any(input => ReadHtmlAttribute(input.Groups["attributes"].Value, "name").Equals(name, StringComparison.OrdinalIgnoreCase));

    private async Task<CookieContainer> OpenMobilismAccount(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        string secret = account.Secret() ?? "";
        bool cookies = IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal);
        if (cookies)
            ImportTakefileSession(jar, MobilismOrigin, secret, MobilismOrigin.Host);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0) throw new IOException("Enter the Mobilism sign-in.");
            var (page, login) = await ReadScopedMemberPage(MobilismOrigin, new Uri(MobilismOrigin, "amember/login"), jar, token, siteName: Mobilism);
            var (address, fields) = ReadRegionalForm(MobilismOrigin, page, login ?? "",
                (_, form) => HasPublishedFormField(form, "amember_login") && HasPublishedFormField(form, "amember_pass"));
            if (address == null) throw new IOException("Mobilism did not publish its sign-in form.");
            fields["amember_login"] = account.Name;
            fields["amember_pass"] = secret;
            await ReadScopedMemberPage(MobilismOrigin, address, jar, token, fields, Mobilism);
        }
        var (_, member) = await ReadScopedMemberPage(MobilismOrigin, new Uri(MobilismOrigin, "amember/member"), jar, token, siteName: Mobilism);
        if (member == null || member.IndexOf("/amember/logout", StringComparison.OrdinalIgnoreCase) < 0)
            throw new IOException("Mobilism did not accept the saved account.");
        var (downloader, html) = await ReadScopedMemberPage(MobilismOrigin, MobilismDownloader, jar, token, siteName: Mobilism);
        var (secondLogin, secondFields) = ReadRegionalForm(MobilismOrigin, downloader, html ?? "",
            (_, form) => HasPublishedFormField(form, "username") && HasPublishedFormField(form, "password"));
        if (secondLogin != null)
        {
            if (cookies) throw new IOException("Sign in to the Mobilism downloader before saving the browser session.");
            secondFields["username"] = account.Name;
            secondFields["password"] = secret;
            (_, html) = await ReadScopedMemberPage(MobilismOrigin, secondLogin, jar, token, secondFields, Mobilism);
        }
        if (html == null || Regex.IsMatch(html, @"Account expired|username or password is incorrect", RegexOptions.IgnoreCase))
            throw new IOException("The Mobilism downloader did not accept the account.");
        return jar;
    }

    private static bool IsMobilismDelivery(Uri address) => IsTakefileOrigin(MobilismOrigin, address) &&
        address.AbsolutePath.IndexOf("/downloader/app/files/", StringComparison.OrdinalIgnoreCase) >= 0;

    private async Task<string> GenerateMobilism(Uri source, SavedAccount account, CancellationToken token)
    {
        var jar = await OpenMobilismAccount(account, token);
        var address = new Uri(MobilismDownloader + "?dl=" + Uri.EscapeDataString(source.AbsoluteUri));
        var (page, html) = await ReadScopedMemberPage(MobilismOrigin, address, jar, token, siteName: Mobilism);
        if (html == null) return null;
        string link = FilePageValue(MobilismGenerated, html);
        if (link.Length == 0) link = FilePageValue(MobilismDownloadLabel, html);
        var target = ReadMediaLink(page, link);
        return IsMobilismDelivery(target) ? target.AbsoluteUri : null;
    }
}
