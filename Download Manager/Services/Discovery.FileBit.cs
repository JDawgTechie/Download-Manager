using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string FileBit = "filebit.pl";
    private static readonly Uri FileBitOrigin = new("https://filebit.pl/");
    private static readonly Regex FileBitPremium = new(@"KONTO\s*<span[^>]*>\s*PREMIUM\s*</span>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex FileBitLogout = new(@"/panel/(?:logout|wyloguj)(?:[/?""']|$)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static readonly Regex FileBitStageToken = new(@"\A[a-zA-Z0-9_-]{1,256}\z", RegexOptions.CultureInvariant);

    private async Task<CookieContainer> OpenFileBitAccount(SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FileBit }) throw new IOException("Select an enabled FileBit account.");
        var jar = new CookieContainer();
        string secret = account.Secret();
        if (string.IsNullOrWhiteSpace(secret)) throw new IOException("Enter the FileBit password or signed-in browser cookies.");
        bool cookies = IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal);
        if (cookies) ImportTakefileSession(jar, FileBitOrigin, secret, FileBit);
        var (page, html) = await ReadScopedMemberPage(FileBitOrigin, FileBitOrigin, jar, token, siteName: FileBit);
        if (!cookies && !FileBitLogout.IsMatch(html))
        {
            var (action, fields) = TakefileLoginForm(FileBitOrigin, page, html, account.Name, secret, exactLoginPath: "/panel/login");
            if (action == null || ShareChallenge.IsMatch(html))
                throw new IOException("Complete FileBit sign-in in your browser and enter its session cookies.");
            (_, html) = await ReadScopedMemberPage(FileBitOrigin, action, jar, token, fields, FileBit);
            if (!FileBitLogout.IsMatch(html))
                (_, html) = await ReadScopedMemberPage(FileBitOrigin, FileBitOrigin, jar, token, siteName: FileBit);
        }
        if (!FileBitLogout.IsMatch(html) && !FileBitPremium.IsMatch(html))
            throw new IOException("FileBit did not confirm the saved session.");
        if (!FileBitPremium.IsMatch(html)) throw new IOException("FileBit requires a premium account to generate downloads.");
        account.EngineStatus = "Signed in (Premium)";
        return jar;
    }

    private async Task<string> RequestFileBitLink(SavedAccount account, Uri source, CancellationToken token)
    {
        var jar = await OpenFileBitAccount(account, token);
        var fields = new Dictionary<string, string>
        {
            ["a"] = "serverNewFile",
            ["url"] = source.AbsoluteUri,
            ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var (_, body) = await ReadScopedMemberPage(FileBitOrigin, new Uri(FileBitOrigin, "includes/ajax.php"), jar, token, fields, FileBit,
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        object response = new JavaScriptSerializer().DeserializeObject(body);
        var entry = response is object[] list ? list.OfType<Dictionary<string, object>>().FirstOrDefault() : response as Dictionary<string, object>;
        return Get(Map(entry, "array"), "download");
    }

    private async Task<DownloadFile> ResolveQueuedFileBit(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FileBit } || saved.Size is not > 0 || saved.HasEstimatedSize ||
            saved.FileAccount?.Matches(account) == false || saved.GeneratedLinkAccountName != null &&
            !string.Equals(saved.GeneratedLinkAccountName, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var deliveries = new[] { SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery),
            Get(properties, "filebitpldirectlink"), Get(descriptor, "filebitpldirectlink") }
            .Select(DirectHttpAddress).Where(address => IsGeneratedFile(address, FileBit)).Distinct().ToArray();
        bool IsOriginal(Uri address) => IsDebridPublicLink(address) && !IsHost(address, FileBit) &&
            !deliveries.Contains(address) && (address != saved.Url || saved.GeneratedLinkProvider == FileBit);
        var original = DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink"));
        if (!IsOriginal(original))
        {
            var known = ReadQueuedStreamPages(saved, source, IsOriginal);
            original = known.Length == 1 ? known[0] : null;
        }
        string stageId = Get(properties, "filebitpl_fileid") ?? Get(descriptor, "filebitpl_fileid");
        bool alreadyStaged = !string.IsNullOrWhiteSpace(stageId);
        foreach (var delivery in deliveries)
        {
            if (await RestoreDelivery(delivery) is { } matched) return matched;
        }
        if (alreadyStaged)
        {
            var staged = await ReadSavedFileBitStage(account, stageId, token);
            return staged.Address != null && !deliveries.Contains(staged.Address)
                ? await RestoreDelivery(staged.Address, staged.Resume, staged.Connections) : null;
        }
        return original == null ? null : await ResolveQueuedGeneratedLink(saved, original, destination, account, token);

        async Task<DownloadFile> RestoreDelivery(Uri delivery, bool? stageResume = null, long? stageConnections = null)
        {
            Package package;
            try
            {
                package = await DiscoverHttpAttachment(original ?? FileBitOrigin, delivery, destination, token,
                    candidate => IsGeneratedFile(candidate, FileBit), getOnUnsupportedHead: true, allowInline: true);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { return null; }
            var item = package?.Files.SingleOrDefault();
            if (item != null && item.Size == saved.Size && string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase))
            {
                item.Url = alreadyStaged ? FileBitOrigin : original ?? FileBitOrigin;
                item.GeneratedLinkAccountName = account.Name;
                item.GeneratedLinkProvider = FileBit;
                item.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
                item.RequiresAccount = true;
                var defaultPolicy = saved.HttpPolicy ?? GeneratedDownloadPolicy(FileBit);
                bool resume = stageResume ?? (bool.TryParse(Get(properties, "filebitpl_resumable") ??
                    Get(descriptor, "filebitpl_resumable"), out bool value) ? value : defaultPolicy.Resume);
                long? connections = stageConnections ?? Number(properties, "filebitpl_maxconnections") ??
                    Number(descriptor, "filebitpl_maxconnections");
                int limit = connections.HasValue ? (int)Math.Abs(Math.Max(-64, Math.Min(64, connections.Value))) : defaultPolicy.MaximumChunks;
                item.HttpPolicy = defaultPolicy with { Resume = resume, Parallel = defaultPolicy.Parallel && resume && limit != 1, MaximumChunks = limit };
                item.RelativeFolder = saved.RelativeFolder;
                BindFileToAccount(item, account);
                return RestoreIdentifiedQueuedFile(saved, item, ReadQueuedChecksum(saved));
            }
            return null;
        }
    }

    private async Task<(Uri Address, bool? Resume, long? Connections)> ReadSavedFileBitStage(SavedAccount account,
        string stageId, CancellationToken token)
    {
        if (!FileBitStageToken.IsMatch(stageId)) return default;
        string cookie = ReadSiteCookieHeader(account.Secret(), FileBit, FileBitOrigin.Host);
        string session = cookie?.Split(';').Select(pair => pair.Trim())
            .FirstOrDefault(pair => pair.StartsWith("sessident=", StringComparison.Ordinal))?.Substring("sessident=".Length);
        if (string.IsNullOrEmpty(session) || !FileBitStageToken.IsMatch(session)) return default;
        var address = new Uri(FileBitOrigin, "api/index.php?a=checkFileStatus&sessident=" +
            Uri.EscapeDataString(session) + "&fileId=" + Uri.EscapeDataString(stageId));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await SendForHeaders(request, token);
            if (!response.IsSuccessStatusCode) return default;
            var status = ReadProviderJsonObject(await ReadText(response.Content, token));
            var delivery = DirectHttpAddress(Get(status, "downloadUrl"));
            if (Number(status, "status") != 3 || !IsGeneratedFile(delivery, FileBit)) return default;
            bool? resume = bool.TryParse(Get(status, "resume"), out bool canResume) ? canResume : null;
            return (delivery, resume, Number(status, "chunks"));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { return default; }
    }
}
