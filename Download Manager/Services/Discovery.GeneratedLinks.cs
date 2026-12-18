using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Cocoleech = "cocoleech.com";
    internal const string Conexao = "conexaomega.com";
    private static readonly Uri CocoleechOrigin = new("https://members.cocoleech.com/");
    private static readonly Uri ConexaoOrigin = new("https://www.conexaomega.com/");
    private static readonly Regex ConexaoDelivery = new(
        """https://cdn\.conexaomega\.com/dl/[^"'<>\s]+""", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex ConexaoChallenge = new(
        """\bdata-sitekey\s*=|challenges\.cloudflare\.com|/recaptcha/api\.js""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<Dictionary<string, object>> ReadCocoleech(SavedAccount account, Uri source, CancellationToken token)
    {
        string key = account.Secret()?.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || key.Any(char.IsWhiteSpace))
            throw new IOException("Enter your Cocoleech API key.");
        string path = source == null ? "auth/api/info" : "auth/api";
        string query = "?key=" + Uri.EscapeDataString(key);
        if (source != null) query += "&link=" + Uri.EscapeDataString(source.AbsoluteUri);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(CocoleechOrigin, path + query));
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return null;
            string body = (await ReadText(response.Content, token)).Trim();
            if (body.StartsWith("1{", StringComparison.Ordinal)) body = body.Substring(1);
            return Parse(body);
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Cocoleech could not be reached.");
        }
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> GenerateCocoleech(Uri source, SavedAccount account,
        CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: Cocoleech } || !IsDebridPublicLink(source) || IsHost(source, Cocoleech))
            throw new IOException("Enter the original link to renew the Cocoleech download.");
        var generated = await ReadCocoleech(account, source, token);
        if (!Uri.TryCreate(Get(generated, "download"), UriKind.Absolute, out var address) || !IsGeneratedFile(address, Cocoleech))
            throw new IOException("Cocoleech did not return a downloadable link.");
        int chunks = (int)Math.Min(Number(generated, "chunks") ?? 1, AppSettings.MaximumChunksPerDownload);
        return (address, new SavedHttpPolicy(true, chunks > 1, 0, ProbeRanges: false, MaximumChunks: chunks), null);
    }

    private async Task<CookieContainer> OpenConexaoSession(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        string secret = account.Secret();
        string header = ReadSiteCookieHeader(secret, Conexao, ConexaoOrigin.Host);
        if (header != null)
        {
            foreach (string value in header.Split(';').Select(item => item.Trim()))
            {
                if (value.StartsWith("cm_auth=", StringComparison.Ordinal))
                    jar.Add(ConexaoOrigin, new Cookie("cm_auth", value.Substring("cm_auth=".Length), "/"));
            }
        }
        if (jar.GetCookies(ConexaoOrigin)["cm_auth"] == null)
        {
            if (string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrEmpty(secret))
                throw new IOException("Enter the Conexão Mega sign-in details or session cookie.");
            Uri login = new(ConexaoOrigin, "login");
            var (_, html) = await ReadScopedMemberPage(ConexaoOrigin, login, jar, token, siteName: Conexao);
            if (ConexaoChallenge.IsMatch(html))
                throw new IOException("Complete sign-in on Conexão Mega and enter its session cookie.");
            var fields = new Dictionary<string, string> { ["email"] = account.Name, ["senha"] = secret };
            await ReadScopedMemberPage(ConexaoOrigin, login, jar, token, fields, Conexao);
        }
        var (page, generator) = await ReadScopedMemberPage(ConexaoOrigin, new Uri(ConexaoOrigin, "gerador"),
            jar, token, siteName: Conexao);
        if (jar.GetCookies(ConexaoOrigin)["cm_auth"] == null || page.AbsolutePath.TrimEnd('/') != "/gerador" ||
            ConexaoChallenge.IsMatch(generator) || string.IsNullOrWhiteSpace(generator))
            throw new IOException("Conexão Mega did not accept the saved session.");
        return jar;
    }

    internal static bool IsGeneratedLinkProvider(string provider) => provider is Zevera or Zapisz or WorldDebrid or Pliko or Pobierz or Opdeb or NoPremium or NeoDebrid or MyDebrid or Multiup or MultiVip or Mobilism or MegaDebrid or JubaGet or JubaGetAlias or Cocoleech or Conexao or ContasTurbo or CoolDebrid or Dropx or Esoubory or FakirDebrid or FileBit or Gb7 or Get24 or Grab8 or PremLink or HighWay or SimplyDebrid or SimplyPremium or StoragePortal or Tb7 or Xt7 or Transload or TwojLimit or UploadedPremiumLink || IsNewDebridProvider(provider) || IsLLinkGenerator(provider) || IsPremiumGenerator(provider);

    private async Task CheckGeneratedLinkAccount(SavedAccount account, CancellationToken token)
    {
        if (account.Provider == WorldDebrid)
        {
            await CheckWorldDebridAccount(account, token);
            return;
        }
        if (account.Provider == UploadedPremiumLink)
        {
            await CheckUploadedPremium(account, token);
            return;
        }
        if (account.Provider == TwojLimit)
        {
            await CheckTwojLimit(account, token);
            return;
        }
        if (account.Provider == Pliko)
        {
            await PlikoProfile(account, token);
            return;
        }
        if (account.Provider == Pobierz)
        {
            await PobierzSession(account, token);
            return;
        }
        if (account.Provider == Opdeb)
        {
            await CheckOpdebAccount(account, token);
            return;
        }
        if (account.Provider == NoPremium)
        {
            await CheckNoPremiumAccount(account, token);
            return;
        }
        if (account.Provider == NeoDebrid)
        {
            await CheckNeoDebrid(account, token);
            return;
        }
        if (account.Provider == MyDebrid)
        {
            await CheckMyDebrid(account, token);
            return;
        }
        if (account.Provider == Multiup)
        {
            await OpenMultiup(account, token);
            return;
        }
        if (account.Provider == MultiVip)
        {
            await CheckMultiVip(account, token);
            return;
        }
        if (account.Provider == Mobilism)
        {
            await OpenMobilismAccount(account, token);
            account.EngineStatus = "Link generator available";
            return;
        }
        if (account.Provider == MegaDebrid)
        {
            await CheckMegaDebrid(account, token);
            return;
        }
        if (IsLLinkGenerator(account.Provider))
        {
            await OpenLGeneratorAccount(account, token);
            return;
        }
        if (account.Provider == Transload)
        {
            await CheckTransload(account, token);
            return;
        }
        if (account.Provider is Tb7 or Xt7)
        {
            await CheckTb7(account, token);
            return;
        }
        if (account.Provider == StoragePortal)
        {
            await CheckStoragePortal(account, token);
            return;
        }
        if (account.Provider == SimplyDebrid)
        {
            await CheckSimplyDebrid(account, token);
            return;
        }
        if (account.Provider is HighWay or SimplyPremium)
        {
            await CheckHighWayAccount(account, token);
            return;
        }
        if (account.Provider is Grab8 or PremLink)
        {
            await OpenGrab8Account(account, token);
            return;
        }
        if (account.Provider == Get24)
        {
            await CheckGet24Account(account, token);
            return;
        }
        if (account.Provider == Gb7)
        {
            await OpenGb7Session(account, token);
            return;
        }
        if (account.Provider == FileBit)
        {
            await OpenFileBitAccount(account, token);
            return;
        }
        if (account.Provider == FakirDebrid)
        {
            await CheckFakirAccount(account, token);
            return;
        }
        if (account.Provider == Esoubory)
        {
            await CheckEsouboryAccount(account, token);
            return;
        }
        if (account.Provider == Dropx)
        {
            await CheckDropxAccount(account, token);
            return;
        }
        if (account.Provider == Cocoleech)
        {
            var profile = await ReadCocoleech(account, null, token);
            if (string.IsNullOrWhiteSpace(Get(profile, "username")) && string.IsNullOrWhiteSpace(Get(profile, "traffic_left")))
                throw new IOException("Cocoleech did not accept the saved API key.");
        }
        else if (account.Provider == ContasTurbo) await OpenContasTurboSession(account, token);
        else if (account.Provider == CoolDebrid) await RequestCoolDebridLink(account, null, token);
        else if (IsPremiumGenerator(account.Provider))
        {
            await CheckPremiumGenerator(account, token);
            return;
        }
        else if (IsNewDebridProvider(account.Provider))
        {
            await RequestNewDebrid(account, null, token);
            if (account.Provider == DebridItalia) return;
        }
        else if (account.Provider is JubaGet or JubaGetAlias) await OpenJubaGenerator(account, token);
        else await OpenConexaoSession(account, token);
        account.EngineStatus = "Link generator available";
    }

    private static bool IsGeneratedFile(Uri address, string provider) =>
        address is { Scheme: "https" } && IsDebridPublicLink(address) &&
        (IsLLinkGenerator(provider) || IsPremiumGenerator(provider) || provider is WorldDebrid or Pliko or Pobierz or Opdeb or NoPremium or NeoDebrid or MyDebrid or Multiup or MultiVip or MegaDebrid or JubaGet or JubaGetAlias or Cocoleech or CoolDebrid or DebridLink or DebridPlanet or Dropx or Esoubory or FakirDebrid or FileBit or Gb7 or Get24 or Grab8 or PremLink or HighWay or SimplyDebrid or SimplyPremium or StoragePortal or Tb7 or Xt7 or Transload or TwojLimit or UploadedPremiumLink ||
            provider == Mobilism && IsMobilismDelivery(address) || provider == Deepbrid && IsDeepbridDelivery(address) ||
            provider == DebridItalia && IsDebridItaliaDelivery(address) || address.Host == "cdn." + provider &&
            address.AbsolutePath.StartsWith("/dl/", StringComparison.Ordinal));

    private async Task<Uri> ResolveGeneratedLink(Uri source, SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true } || !IsGeneratedLinkProvider(account.Provider) || !IsDebridPublicLink(source))
            throw new IOException("Select an enabled link generator account and enter a public file URL.");
        string result;
        if (account.Provider == NeoDebrid)
            result = (await GenerateNeoDebrid(source, account, token)).Address.AbsoluteUri;
        else if (account.Provider == MyDebrid)
            result = await GenerateMyDebrid(source, account, token);
        else if (account.Provider == Multiup)
            result = await GenerateMultiup(source, account, token);
        else if (account.Provider == MultiVip)
            result = Get(await CallMultiVip(source, account, token), "directlink");
        else if (account.Provider == Mobilism)
            result = await GenerateMobilism(source, account, token);
        else if (account.Provider == MegaDebrid)
            result = await GenerateMegaDebrid(account, source, token);
        else if (account.Provider == Cocoleech)
            return (await GenerateCocoleech(source, account, token)).Address;
        else if (account.Provider is JubaGet or JubaGetAlias)
            result = await GenerateJubaLink(account, source, token);
        else if (account.Provider == Transload)
            result = (await GenerateTransload(account, source, token)).AbsoluteUri;
        else if (account.Provider is Tb7 or Xt7)
            result = (await GenerateTb7(account, source, token)).AbsoluteUri;
        else if (account.Provider == TwojLimit)
            result = (await GenerateTwojLimit(account, source, token)).AbsoluteUri;
        else if (account.Provider == StoragePortal)
            result = (await GenerateStoragePortal(account, source, null, false, token)).Address.AbsoluteUri;
        else if (account.Provider == SimplyDebrid)
            result = (await GenerateSimplyDebrid(account, source, token)).Address.AbsoluteUri;
        else if (account.Provider is HighWay or SimplyPremium)
            result = (await GenerateHighWay(account, source, null, false, token)).Address.AbsoluteUri;
        else if (account.Provider is Grab8 or PremLink)
            result = (await GenerateGrab8(account, source, token)).Address.AbsoluteUri;
        else if (account.Provider == Get24)
            result = (await GenerateGet24(account, source, token)).Address.AbsoluteUri;
        else if (account.Provider == Gb7)
            result = await GenerateGb7Link(account, source, token);
        else if (account.Provider == FileBit)
            result = await RequestFileBitLink(account, source, token);
        else if (account.Provider == Esoubory)
            result = await RequestEsouboryLink(source, account, token);
        else if (account.Provider == ContasTurbo)
            result = await RequestContasTurboLink(account, source, token);
        else if (account.Provider == CoolDebrid)
            result = await RequestCoolDebridLink(account, source, token);
        else if (account.Provider is Prembox or RpNet or Proleech or Rapidb || IsRapidProvider(account.Provider))
            result = (await GeneratePremiumService(account, source, token)).Address.AbsoluteUri;
        else if (IsNewDebridProvider(account.Provider))
            result = await RequestNewDebrid(account, source, token);
        else
        {
            var jar = await OpenConexaoSession(account, token);
            var address = new Uri(ConexaoOrigin, "_gerar?link=" + Uri.EscapeDataString(source.AbsoluteUri) +
                "&rnd=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("Cookie", jar.GetCookieHeader(address));
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            using var response = await SendForHeaders(request, token);
            string body = response.IsSuccessStatusCode ? await ReadText(response.Content, token) : "";
            result = ConexaoDelivery.Match(WebUtility.HtmlDecode(body).Replace(@"\/", "/")).Value;
        }
        if (Uri.TryCreate(result, UriKind.Absolute, out var file) && IsGeneratedFile(file, account.Provider)) return file;
        throw new IOException($"{account.Provider} did not return a downloadable link.");
    }

    internal async Task<IReadOnlyList<Package>> DiscoverViaGeneratedLink(Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (account?.Provider == Zevera)
            return await DiscoverZevera(source, destination, account, true, token) is { } zevera ? new[] { zevera } : Array.Empty<Package>();
        if (account?.Provider == Zapisz)
            return await DiscoverZapisz(source, destination, account, true, token) is { } zapisz ? new[] { zapisz } : Array.Empty<Package>();
        if (account?.Provider == NeoDebrid && IsNeoDebridFile(source))
            return await DiscoverNeoDebridFile(source, destination, token) is { } hosted ? new[] { hosted } : Array.Empty<Package>();
        if (account?.Provider == Multiup && IsMultiupCollection(source))
            return await DiscoverMultiup(source, destination, token) ?? Array.Empty<Package>();
        if (account?.Provider == HighWay && IsHighWayOwnedLink(source))
            return await DiscoverHighWay(source, destination, account, true, token) ?? Array.Empty<Package>();
        if (account is { Enabled: true, Provider: PremiumTo } && IsDebridPublicLink(source))
            return new[] { DiscoverPremiumTo(source, destination, account) };
        if (account?.Provider == Deepbrid) source = DeepbridTorrentSource(source);
        var generated = account?.Provider switch
        {
            Cocoleech => await GenerateCocoleech(source, account, token),
            WorldDebrid => await GenerateWorldDebrid(source, account, token),
            Pliko => await GeneratePliko(source, account, token),
            UploadedPremiumLink => await GenerateUploadedPremium(source, account, null, token),
            Pobierz => await GeneratePobierz(source, account, token),
            Opdeb => await GenerateOpdeb(source, account, token),
            NoPremium => await GenerateNoPremiumLink(source, account, token),
            NeoDebrid => await GenerateNeoDebrid(source, account, token),
            Get24 => await GenerateGet24(account, source, token),
            Grab8 or PremLink => await GenerateGrab8(account, source, token),
            Prembox or RpNet or Proleech or Rapidb or Rapideo or Rapids or Rapidox or Rapidtraffic when IsDebridPublicLink(source) => await GeneratePremiumService(account, source, token),
            StoragePortal => await GenerateStoragePortal(account, source, null, true, token),
            SimplyDebrid => await GenerateSimplyDebrid(account, source, token),
            HighWay or SimplyPremium => await GenerateHighWay(account, source, null, true, token),
            Dropx => await RequestDropx(account, source, null, true, token),
            Deepbrid => await GenerateDeepbrid(account, source, null, true, token),
            FakirDebrid => await RequestFakir(account, source, null, true, token),
            LeechAll or Linkgen or LinkSnappy or LinksVip => await GenerateLLink(account, source, null, true, token),
            _ => default
        };
        var address = generated.Address ?? await ResolveGeneratedLink(source, account, token);
        var package = await DiscoverHttpAttachment(source, address, destination, token,
            candidate => account.Provider == Deepbrid ? IsDeepbridTransfer(candidate, source) : IsGeneratedFile(candidate, account.Provider),
            getOnUnsupportedHead: true, allowInline: true);
        if (package == null) throw new IOException($"{account.Provider} did not return a downloadable attachment.");
        var file = package.Files.Single();
        file.Url = source;
        file.GeneratedLinkAccountName = account.Name;
        file.GeneratedLinkProvider = account.Provider;
        if (ReusesGeneratedDelivery(account.Provider) || IsLLinkGenerator(account.Provider) || IsNewDebridProvider(account.Provider) || IsPremiumGenerator(account.Provider) || account.Provider is WorldDebrid or Dropx or Esoubory or FakirDebrid or FileBit or Gb7 or Get24 or Grab8 or PremLink or HighWay or SimplyDebrid or SimplyPremium or StoragePortal or Tb7 or Xt7 or Transload or MegaDebrid or Mobilism or Multiup or MultiVip or MyDebrid or NeoDebrid or NoPremium or Opdeb or Pliko or Pobierz or TwojLimit or UploadedPremiumLink)
            file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        file.RequiresAccount = true;
        if (generated.Password != null) file.GeneratedLinkProtectedPassword = SavedAccount.ProtectValue(generated.Password);
        file.HttpPolicy = generated.Policy ?? GeneratedDownloadPolicy(account.Provider);
        package.Account = account;
        return new[] { package };
    }

    private static bool ReusesGeneratedDelivery(string provider) => provider is Cocoleech or Conexao or ContasTurbo or CoolDebrid;

    private static SavedHttpPolicy GeneratedDownloadPolicy(string provider)
    {
        int chunkLimit = provider switch
        {
            Esoubory or MultiVip or ContasTurbo => 2,
            CoolDebrid => 10,
            Cocoleech or Conexao or TwojLimit => 1,
            _ => 0
        };
        return new SavedHttpPolicy(Resume: provider is not (Conexao or FileBit), Parallel: chunkLimit > 1,
            RequestIntervalMilliseconds: 0, ProbeRanges: provider is ContasTurbo or CoolDebrid, MaximumChunks: chunkLimit);
    }

    private async Task<HttpResponseMessage> OpenGeneratedLink(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (file.FileAccount?.Matches(account) == false || file.GeneratedLinkProvider != account?.Provider ||
            !string.Equals(file.GeneratedLinkAccountName, account?.Name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select the saved link generator account for this file.");
        if (account?.Enabled != true) throw new IOException("Enable the saved link generator account for this file.");
        if (account.Provider == PremiumTo) return await OpenPremiumTo(file, account, range, token);
        if (account.Provider == FakirDebrid) return await OpenFakirDelivery(file, account, range, token);
        if (IsNewDebridProvider(account.Provider) || account.Provider == Dropx)
            return await OpenRenewableDebridDelivery(file, account, range, token);
        var address = Uri.TryCreate(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery), UriKind.Absolute, out var saved) &&
            IsGeneratedFile(saved, account.Provider) ? saved : null;
        if (ReusesGeneratedDelivery(account.Provider))
        {
            if (address != null)
            {
                var cached = await OpenGeneratedDelivery(file, address, account.Provider, range, token);
                if (cached.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                    return cached;
                cached.Dispose();
                file.GeneratedLinkProtectedDelivery = null;
            }
            if (!IsDebridPublicLink(file.Url) || IsHost(file.Url, account.Provider))
                throw new IOException("The generated download link expired. Add the original link to renew it.");
            var renewed = await ResolveGeneratedLink(file.Url, account, token);
            var signed = await OpenGeneratedDelivery(file, renewed, account.Provider, range, token);
            if (signed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(renewed.AbsoluteUri);
            return signed;
        }
        if (address == null)
        {
            if (account.Provider == FileBit && file.Url == FileBitOrigin)
                throw new IOException("The saved download link expired. Add the original link to start a new delivery.");
            string password = SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedPassword);
            address = account.Provider switch
            {
                WorldDebrid => (await GenerateWorldDebrid(file.Url, account, token)).Address,
                Pliko => (await GeneratePliko(file.Url, account, token)).Address,
                UploadedPremiumLink => (await GenerateUploadedPremium(file.Url, account, password, token)).Address,
                Pobierz => (await GeneratePobierz(file.Url, account, token)).Address,
                Opdeb => (await GenerateOpdeb(file.Url, account, token)).Address,
                NoPremium => (await GenerateNoPremiumLink(file.Url, account, token)).Address,
                NeoDebrid => (await GenerateNeoDebrid(file.Url, account, token)).Address,
                StoragePortal => (await GenerateStoragePortal(account, file.Url, password, false, token)).Address,
                SimplyDebrid => (await GenerateSimplyDebrid(account, file.Url, token)).Address,
                HighWay or SimplyPremium => (await GenerateHighWay(account, file.Url, password, false, token)).Address,
                Dropx => (await RequestDropx(account, file.Url, password, false, token)).Address,
                LeechAll or Linkgen or LinkSnappy or LinksVip => (await GenerateLLink(account, file.Url, password, false, token)).Address,
                _ => await ResolveGeneratedLink(file.Url, account, token)
            };
            if (IsLLinkGenerator(account.Provider) || IsPremiumGenerator(account.Provider) || account.Provider is WorldDebrid or Dropx or Esoubory or FakirDebrid or FileBit or Gb7 or Get24 or Grab8 or PremLink or HighWay or SimplyDebrid or SimplyPremium or StoragePortal or Tb7 or Xt7 or Transload or MegaDebrid or Mobilism or Multiup or MultiVip or MyDebrid or NeoDebrid or NoPremium or Opdeb or Pliko or Pobierz or TwojLimit or UploadedPremiumLink)
                file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        }
        var response = await OpenGeneratedDelivery(file, address, account.Provider, range, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            file.GeneratedLinkProtectedDelivery = null;
        return response;
    }

    private async Task<HttpResponseMessage> OpenGeneratedDelivery(DownloadFile file, Uri address, string provider,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var response = await GetFollowing(address, token, (request, candidate) =>
        {
            if (!IsGeneratedFile(candidate, provider))
                throw new InvalidDataException("The generated download redirected outside its file service.");
            range(request, candidate);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The link generator returned a page instead of the file.");
        }
        return ReusesGeneratedDelivery(provider) ? RequireSavedDeliverySize(response, file, provider) : response;
    }

    private async Task<DownloadFile> ResolveQueuedGeneratedLink(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true } || account.Provider != saved.EngineHost || saved.Size is not > 0 ||
            saved.HasEstimatedSize || saved.FileAccount?.Matches(account) == false || saved.GeneratedLinkAccountName != null &&
            !string.Equals(saved.GeneratedLinkAccountName, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var original = IsDebridPublicLink(source) && !IsHost(source, account.Provider) ? source : null;
        if (original == null && saved.GeneratedLinkProvider == account.Provider &&
            IsDebridPublicLink(saved.Url) && !IsHost(saved.Url, account.Provider))
            original = saved.Url;
        if (ReusesGeneratedDelivery(account.Provider))
        {
            var properties = ReadQueuedProperties(saved);
            var descriptor = ReadProviderJsonObject(saved.EngineLink);
            string historical = account.Provider switch
            {
                Cocoleech => Get(properties, "cocoleechcom_directlink") ?? Get(descriptor, "cocoleechcom_directlink"),
                CoolDebrid => Get(properties, "cooldebrid.comdirectlink") ?? Get(descriptor, "cooldebrid.comdirectlink"),
                _ => null
            };
            var oldDelivery = DirectHttpAddress(saved.Url?.OriginalString);
            var deliveries = new[] { DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)),
                DirectHttpAddress(historical), oldDelivery != null && IsHost(oldDelivery, account.Provider) ? oldDelivery : null }
                .Where(address => IsGeneratedFile(address, account.Provider)).Distinct().ToArray();
            if (deliveries.Contains(original)) original = null;
            foreach (var cached in deliveries)
            {
                var fallback = new Uri("https://" + account.Provider + "/");
                Package reused = null;
                try
                {
                    reused = await DiscoverHttpAttachment(original ?? fallback, cached, destination, token,
                        address => IsGeneratedFile(address, account.Provider), getOnUnsupportedHead: true, allowInline: true);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                { }
                if (reused?.Files.SingleOrDefault() is { } item && item.Size == saved.Size &&
                    string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
                {
                    item.Url = original ?? fallback;
                    item.GeneratedLinkAccountName = account.Name;
                    item.GeneratedLinkProvider = account.Provider;
                    item.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(cached.AbsoluteUri);
                    item.RequiresAccount = true;
                    item.HttpPolicy = GeneratedDownloadPolicy(account.Provider);
                    item.RelativeFolder = saved.RelativeFolder;
                    BindFileToAccount(item, account);
                    if (account.Provider == Conexao)
                    {
                        try
                        {
                            using var probe = await OpenGeneratedDelivery(item, cached, account.Provider, (request, _) =>
                            {
                                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                                request.Headers.AcceptEncoding.ParseAdd("identity");
                            }, token);
                            if (probe.StatusCode == HttpStatusCode.PartialContent &&
                                probe.Content.Headers.ContentRange is { Unit: "bytes", From: 0, To: 0 } range &&
                                range.Length == saved.Size &&
                                probe.Content.Headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                                item.HttpPolicy = item.HttpPolicy with { Resume = true, ProbeRanges = true };
                        }
                        catch (Exception error) when (!token.IsCancellationRequested &&
                            error is IOException or HttpRequestException or InvalidDataException or TimeoutException)
                        { }
                    }
                    return RestoreIdentifiedQueuedFile(saved, item, ReadQueuedChecksum(saved));
                }
            }
            bool IsOriginal(Uri address) => IsDebridPublicLink(address) && !IsHost(address, account.Provider) && !deliveries.Contains(address);
            var main = DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink"));
            original ??= IsOriginal(main) ? main :
                (ReadQueuedStreamPages(saved, source, IsOriginal) is { Length: 1 } originals ? originals[0] : null);
        }
        if (account.Provider == Rapidb && !string.IsNullOrWhiteSpace(account.Name))
        {
            bool IsOriginal(Uri address) => IsDebridPublicLink(address) && !IsHost(address, Rapidb);
            var retained = ReadQueuedStreamPages(saved, source, IsOriginal)
                .Select(address => new UriBuilder(address) { Fragment = "" }.Uri).Distinct().Take(2).ToArray();
            if (saved.GeneratedLinkProvider == Rapidb && IsOriginal(saved.Url))
                original = new UriBuilder(saved.Url) { Fragment = "" }.Uri;
            else
                original = retained.Length == 1 ? retained[0] : null;
            if (original == null) return null;
            await RememberRapidbJob(saved, account, original, token);
        }
        if (original == null) return null;
        var packages = await DiscoverViaGeneratedLink(original, destination, account, token);
        var candidate = packages.SingleOrDefault()?.Files.SingleOrDefault();
        if (candidate == null || candidate.Url != original ||
            !string.Equals(candidate.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        candidate.RelativeFolder = saved.RelativeFolder;
        BindFileToAccount(candidate, account);
        return RestoreIdentifiedQueuedFile(saved, candidate, ReadQueuedChecksum(saved));
    }
}
