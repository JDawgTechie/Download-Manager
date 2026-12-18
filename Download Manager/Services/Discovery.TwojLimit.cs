using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string TwojLimit = "twojlimit.pl";
    private static readonly Uri TwojLimitEndpoint = new("https://crypt.twojlimit.pl/");
    private static readonly Regex TwojLimitBalance = new("""
        (?:\A|\s)balance=(?<value>[0-9]{1,16})(?:\s|\z)
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex TwojLimitExpiry = new("""
        (?:\A|\s)expire=(?<value>[01])(?=[0-9]{4}-[0-9]{2}-[0-9]{2}(?:\s|$))
        """, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<string> RequestTwojLimit(SavedAccount account, Uri source, CancellationToken token)
    {
        string password = account.Secret();
        if (account is not { Enabled: true, Provider: TwojLimit } ||
            string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
            throw new IOException("Enter an enabled TwojLimit account.");
        if (source != null && !IsDebridPublicLink(source))
            throw new IOException("Enter a public file URL for TwojLimit.");

        using var digest = MD5.Create();
        var fields = new Dictionary<string, string>
        {
            ["username"] = account.Name,
            ["password"] = Hex(digest.ComputeHash(Encoding.UTF8.GetBytes(password))),
            ["site"] = "twojlimit", ["info"] = source == null ? "1" : "0"
        };
        if (source != null) fields["url"] = source.AbsoluteUri;
        using var request = new HttpRequestMessage(HttpMethod.Post, TwojLimitEndpoint)
        {
            Content = new FormUrlEncodedContent(fields)
        };
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"The TwojLimit secure endpoint returned HTTP {(int)response.StatusCode}.");
        string text = (await ReadText(response.Content, token)).Trim();
        if (text.StartsWith("80=", StringComparison.Ordinal))
            throw new IOException("TwojLimit temporarily limited sign-in attempts.");
        if (text.StartsWith("0=", StringComparison.Ordinal) || text.IndexOf("Access from your country is not allowed", StringComparison.OrdinalIgnoreCase) >= 0)
            throw new IOException("TwojLimit denied the account request.");
        return text;
    }

    private async Task CheckTwojLimit(SavedAccount account, CancellationToken token)
    {
        string result = await RequestTwojLimit(account, null, token);
        if (Uri.TryCreate(result, UriKind.Absolute, out var page))
        {
            if (!IsPublishedFileDelivery(page) || !IsPostVideoAddress(page, TwojLimit))
                throw new InvalidDataException("TwojLimit returned an unexpected account address.");
            using var response = await GetFollowing(page, token, (_, next) =>
            {
                if (!IsPublishedFileDelivery(next) || !IsPostVideoAddress(next, TwojLimit))
                    throw new InvalidDataException("TwojLimit redirected outside its account service.");
            });
            if (!response.IsSuccessStatusCode) throw new IOException("TwojLimit could not confirm account status.");
            result = await ReadText(response.Content, token);
        }
        if (!long.TryParse(FilePageValue(TwojLimitBalance, result), out long kibibytes))
            throw new IOException("TwojLimit did not return an account balance.");
        if (FilePageValue(TwojLimitExpiry, result) == "0" && kibibytes <= 10)
            throw new IOException("The TwojLimit account has expired.");
        account.EngineTraffic = checked(kibibytes * 1024);
        account.EngineStatus = "Signed in";
    }

    private async Task<Uri> GenerateTwojLimit(SavedAccount account, Uri source, CancellationToken token)
    {
        string result = await RequestTwojLimit(account, source, token);
        if (!Uri.TryCreate(result, UriKind.Absolute, out var delivery) || !IsGeneratedFile(delivery, TwojLimit))
            throw new IOException("TwojLimit did not return a secure download link.");
        return delivery;
    }
}
