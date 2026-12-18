using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string BaixarPremium = "baixarpremium.net";
    internal const string ComprarPremium = "comprarpremium.com";
    private static readonly Uri BaixarOrigin = new("https://baixarpremium.net/");
    private static readonly Regex BaixarSessionKey = new(
        @"(?:^|;\s*)utmhb=(?<token>[^;\s]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BaixarGenerator = new(
        """\bid\s*=\s*["']BaixarLinkstxt["']""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex BaixarRemainingTraffic = new(
        @"\b(?:tr[aá]fego|banda|franquia)\s+(?:dispon[ií]vel|restante)\s*[:–-]?\s*(?<amount>[0-9]+(?:[.,][0-9]+)?\s*(?:TB|GB|MB|KB|B))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BaixarNoPackage = new(
        @"\bVoc[eê]\s+n[aã]o\s+possui\s+nenhum\s+pacote\s+de\s+Conta\s+Premium\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string BaixarCookieKey(SavedAccount account)
    {
        if (account is not { Enabled: true, Provider: BaixarPremium or ComprarPremium }) return null;
        string cookies = ReadSiteCookieHeader(account.Secret(), account.Provider, account.Provider);
        var match = cookies == null ? Match.Empty : BaixarSessionKey.Match(cookies);
        return match.Success ? match.Groups["token"].Value : null;
    }

    private async Task<string> OpenBaixarSession(SavedAccount account, CancellationToken token, bool readAccountStatus = false)
    {
        if (account is not { Enabled: true, Provider: BaixarPremium or ComprarPremium })
            throw new IOException("Select an enabled BaixarPremium account.");
        var origin = new Uri("https://" + account.Provider + "/");
        string key = BaixarCookieKey(account);
        var jar = new CookieContainer();
        if (key != null)
            jar.Add(origin, new Cookie("utmhb", key, "/"));
        else
        {
            string password = account.Secret();
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(password))
                throw new IOException("Enter the BaixarPremium credentials or browser session.");
            var (_, html) = await ReadScopedMemberPage(origin, new Uri(origin, "logar/"), jar, token, siteName: account.Provider);
            if (html.IndexOf("/captcha.php", StringComparison.OrdinalIgnoreCase) >= 0 || ShareChallenge.IsMatch(html))
                throw new IOException("Sign in to BaixarPremium in your browser and enter the resulting session cookies.");
            var fields = new Dictionary<string, string> { ["login"] = account.Name, ["senha"] = password };
            await ReadScopedMemberPage(origin, new Uri(origin, "acoes/deslogado/logar.php"),
                jar, token, fields, account.Provider);
        }
        var status = await ReadScopedMemberPage(origin, new Uri(origin, "gerador/"), jar, token, siteName: account.Provider);
        key = jar.GetCookies(origin)["utmhb"]?.Value;
        if (readAccountStatus && !string.IsNullOrEmpty(key))
        {
            string plans;
            try
            {
                (_, plans) = await ReadScopedMemberPage(origin, new Uri(origin, "contas-ativas/"),
                    jar, token, siteName: account.Provider, allowMissing: true);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
            {
                plans = null;
            }
            string text = Regex.Replace(WebUtility.HtmlDecode(AlphaMarkupTags.Replace(plans ?? "", " ")), @"\s+", " ");
            if (BaixarNoPackage.IsMatch(text))
            {
                account.EngineTraffic = 0;
                throw new IOException("The provider reports that there is no active premium package.");
            }
            var amounts = BaixarRemainingTraffic.Matches(text).Cast<Match>()
                .Select(match => ParseDataHuSize(match.Groups["amount"].Value)).Where(amount => amount.HasValue)
                .Distinct().Take(2).ToArray();
            if (amounts.Length == 1) account.EngineTraffic = amounts[0];
        }
        if (string.IsNullOrEmpty(key) || !BaixarGenerator.IsMatch(status.Html))
            throw new IOException("BaixarPremium did not provide an active link generator for the saved account.");
        return key;
    }

    private async Task CheckBaixarAccount(SavedAccount account, CancellationToken token)
    {
        await OpenBaixarSession(account, token, readAccountStatus: true);
        account.EngineStatus = "Link generator available";
    }

    private static bool IsDebridPublicLink(Uri uri) => IsWebDestination(uri) && uri.IsDefaultPort &&
        uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') && !uri.IsLoopback;

    private async Task<Uri> ResolveBaixarLink(Uri source, SavedAccount account, CancellationToken token)
    {
        if (!IsDebridPublicLink(source)) throw new IOException("Enter a public file URL for the BaixarPremium link generator.");
        string key = await OpenBaixarSession(account, token);
        string encoded = Hex(Encoding.UTF8.GetBytes(source.AbsoluteUri));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(BaixarOrigin, "api/index.php?link=" + encoded + "&keypass=" + Uri.EscapeDataString(key) +
                (account.Provider == ComprarPremium ? "&cp=1" : "")));
        try
        {
            using var response = await SendForHeaders(request, token);
            string result = response.IsSuccessStatusCode ? (await ReadText(response.Content, token)).Trim() : null;
            if (result == "Arquivo-nao-encontrado") throw new IOException("BaixarPremium could not find the file.");
            if (result == "autenticacao") throw new IOException("BaixarPremium rejected the saved session.");
            if (!Uri.TryCreate(result, UriKind.Absolute, out var delivery) || !IsBaixarDelivery(delivery))
                throw new IOException("BaixarPremium did not return a secure file URL for this link.");
            return delivery;
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            throw new IOException("BaixarPremium could not contact its link generator.");
        }
    }

    internal async Task<IReadOnlyList<Package>> DiscoverViaBaixar(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        var delivery = await ResolveBaixarLink(source, account, token);
        var package = await DiscoverHttpAttachment(source, delivery, destination, token,
            IsBaixarDelivery, getOnUnsupportedHead: true, allowInline: true);
        if (package == null) throw new IOException("BaixarPremium did not return a downloadable attachment.");
        var file = package.Files.Single();
        BindBaixarDelivery(file, source, delivery, account);
        package.Account = account;
        return new[] { package };
    }

    private static bool IsBaixarDelivery(Uri address) => address?.Scheme == "https" && IsDebridPublicLink(address) &&
        (!(IsHost(address, BaixarPremium) || IsHost(address, ComprarPremium)) ||
            !address.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase));

    private static bool IsBaixarOriginalSource(Uri address) =>
        IsDebridPublicLink(address) && !IsHost(address, BaixarPremium) && !IsHost(address, ComprarPremium);

    private static void BindBaixarDelivery(DownloadFile file, Uri source, Uri delivery, SavedAccount account)
    {
        file.Url = source;
        file.BaixarAccountName = account.Name;
        file.BaixarAccountProvider = account.Provider;
        file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        file.RequiresAccount = true;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0);
    }

    private async Task<DownloadFile> ResolveQueuedBaixar(DownloadFile file, Uri originalSource, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: BaixarPremium or ComprarPremium } ||
            account.Provider != (file.BaixarAccountProvider ?? file.EngineHost) ||
            file.BaixarAccountName != null && !string.Equals(file.BaixarAccountName, account.Name, StringComparison.OrdinalIgnoreCase) ||
            file.FileAccount?.Matches(account) == false || file.Size is not > 0 || file.HasEstimatedSize)
            return null;
        var sources = ReadQueuedStreamPages(file, originalSource, IsBaixarOriginalSource)
            .Concat(ReadQueuedDescriptorPages(file, IsBaixarOriginalSource))
            .Where(candidate => candidate != file.Url || file.BaixarAccountProvider == account.Provider)
            .Select(candidate => new UriBuilder(candidate) { Fragment = "" }.Uri).Distinct().Take(2).ToArray();
        var source = sources.Length == 1 ? sources[0] : null;
        if (sources.Length == 0 && file.BaixarAccountProvider == null && file.EngineHost == account.Provider)
        {
            var descriptor = ReadProviderJsonObject(file.EngineLink);
            var payload = new[] { Get(descriptor, "URL"), Get(descriptor, "url") }
                .Select(DirectHttpAddress).Where(IsBaixarOriginalSource)
                .Select(candidate => new UriBuilder(candidate) { Fragment = "" }.Uri).Distinct().Take(2).ToArray();
            if (payload.Length == 1) source = payload[0];
        }
        async Task<DownloadFile> RecoverGenerated(Uri original)
        {
            try
            {
                var packages = await DiscoverViaBaixar(original, destination, account, token);
                var regenerated = packages.Single().Files.Single();
                if (MatchesQueuedMetadata(file, regenerated, null) &&
                    string.Equals(file.Name, regenerated.Name, StringComparison.OrdinalIgnoreCase))
                {
                    regenerated.Checksum = ReadQueuedChecksum(file);
                    regenerated.RelativeFolder = file.RelativeFolder;
                    BindFileToAccount(regenerated, account);
                    return regenerated;
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
            { }
            return null;
        }
        var delivery = Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var stored) &&
            IsBaixarDelivery(stored) ? stored : DirectHttpAddress(file.Url?.OriginalString);
        if (delivery != null && new UriBuilder(delivery) { Fragment = "" }.Uri == source) delivery = null;
        if (IsBaixarDelivery(delivery) && delivery != source)
        {
            var resumeSource = source ?? new Uri("https://" + account.Provider + "/gerador/");
            Package cached = null;
            try
            {
                cached = await DiscoverHttpAttachment(resumeSource, delivery, destination, token,
                    IsBaixarDelivery, getOnUnsupportedHead: true, allowInline: true);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException or RegexMatchTimeoutException)
            { }
            var candidate = cached?.Files.SingleOrDefault();
            if (MatchesQueuedMetadata(file, candidate, null) && string.Equals(file.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
            {
                candidate.Checksum = ReadQueuedChecksum(file);
                candidate.RelativeFolder = file.RelativeFolder;
                BindBaixarDelivery(candidate, resumeSource, delivery, account);
                BindFileToAccount(candidate, account);
                return candidate;
            }
        }
        return source != null ? await RecoverGenerated(source) : null;
    }

    private async Task<HttpResponseMessage> OpenBaixar(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (account is not { Enabled: true } || account.Provider != (file.BaixarAccountProvider ?? BaixarPremium) ||
            !string.Equals(file.BaixarAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved BaixarPremium account for this download.");
        Task<HttpResponseMessage> Open(Uri delivery) => GetFollowing(delivery, token, (request, uri) =>
        {
            if (!IsBaixarDelivery(uri))
                throw new InvalidDataException("The generated file URL redirected to an unsupported address.");
            range(request, uri);
        });
        bool MatchesDelivery(HttpResponseMessage candidate) => !IsUnexpectedHtml(candidate, file) &&
            (file.Size is not long expected || (candidate.Content.Headers.ContentRange?.Length ??
                (candidate.StatusCode == HttpStatusCode.OK ? candidate.Content.Headers.ContentLength : null)) is not long actual ||
                actual == expected);
        if (Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute,
            out var cached) && IsBaixarDelivery(cached))
        {
            var existing = await Open(cached);
            if (existing.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) &&
                (!existing.IsSuccessStatusCode || MatchesDelivery(existing))) return existing;
            existing.Dispose();
        }
        if (!IsBaixarOriginalSource(file.Url))
            throw new IOException("The saved generated link expired. Add the original file link to request a new one.");
        var delivery = await ResolveBaixarLink(file.Url, account, token);
        var response = await Open(delivery);
        if (response.IsSuccessStatusCode && !MatchesDelivery(response))
        {
            using (response) throw new IOException("BaixarPremium returned a page instead of the generated file.");
        }
        if (response.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        return response;
    }
}
