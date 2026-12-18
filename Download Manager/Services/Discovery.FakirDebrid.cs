using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FakirDebrid = "fakirdebrid.net";
    private static readonly Uri FakirOrigin = new("https://api.fakirdebrid.net/");

    private static string FakirKey(SavedAccount account)
    {
        string key = account.Secret()?.Trim();
        if (key is not { Length: > 0 and <= 512 } || key.Any(char.IsWhiteSpace))
            throw new IOException("Enter the API key from your FakirDebrid account.");
        return Uri.EscapeDataString(key);
    }

    private async Task<Dictionary<string, object>> ReadFakir(Uri address, Dictionary<string, string> fields, CancellationToken token,
        bool allowExpiredStage = false)
    {
        if (!IsTakefileOrigin(FakirOrigin, address)) throw new InvalidDataException("The FakirDebrid API returned an invalid stage address.");
        using var request = new HttpRequestMessage(fields == null ? HttpMethod.Get : HttpMethod.Post, address);
        if (fields != null) request.Content = new FormUrlEncodedContent(fields);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (allowExpiredStage && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        if (!response.IsSuccessStatusCode) throw new IOException($"FakirDebrid returned HTTP {(int)response.StatusCode}.");
        return Parse(await ReadText(response.Content, token));
    }

    private static void RequireFakirSuccess(Dictionary<string, object> response)
    {
        if (response == null || response.TryGetValue("success", out var success) && success is false)
            throw new IOException("FakirDebrid did not complete the request.");
    }

    private async Task CheckFakirAccount(SavedAccount account, CancellationToken token)
    {
        string key = FakirKey(account);
        var result = await ReadFakir(new Uri(FakirOrigin, "account/" + key), null, token);
        RequireFakirSuccess(result);
        var profile = Map(result, "account");
        if (string.IsNullOrWhiteSpace(Get(profile, "username"))) throw new IOException("FakirDebrid did not identify the saved account.");
        account.EngineTraffic = Number(Map(profile, "traffic"), "left");
        account.EngineStatus = Get(profile, "plan") ?? "Link generator available";
    }

    private async Task<(Uri Address, SavedHttpPolicy Policy, string Password)> RequestFakir(SavedAccount account, Uri source,
        string password, bool allowPrompt, CancellationToken token, DownloadFile queued = null)
    {
        if (account is not { Enabled: true, Provider: FakirDebrid } || !IsDebridPublicLink(source))
            throw new IOException("Select an enabled FakirDebrid account and enter a public file URL.");
        if (ReadFakirStage(queued?.FakirProtectedStage ?? queued?.GeneratedLinkProtectedDelivery) is { } savedStage)
        {
            var savedAddress = await WaitForFakirStage(savedStage, true, token);
            if (savedAddress != null) return (savedAddress, queued.HttpPolicy, password);
            queued.FakirProtectedStage = null;
        }
        if (source == FakirOrigin) throw new IOException("The saved download link expired. Add the original link to start a new delivery.");
        string key = FakirKey(account);
        var route = new Uri(FakirOrigin, "generate/" + key);
        var fields = new Dictionary<string, string> { ["url"] = source.AbsoluteUri + (password == null ? "" : "|" + password) };
        if (queued != null)
        {
            if (!string.IsNullOrWhiteSpace(queued.Name)) fields["filename"] = queued.Name;
            if (queued.Size is > 0 && !queued.HasEstimatedSize)
                fields["filesize"] = queued.Size.Value.ToString(CultureInfo.InvariantCulture);
            if (ReadQueuedChecksum(queued) is { Length: 32 or 40 or 64 } checksum) fields["hash"] = checksum;
        }
        var prepared = await ReadFakir(route, fields, token);
        if (allowPrompt && Get(prepared, "code") is ("Password_Required" or "Wrong_Password"))
        {
            password = await ReadDropCollectionPassword(source.Host, token);
            fields["url"] = source.AbsoluteUri + "|" + password;
            prepared = await ReadFakir(route, fields, token);
        }
        RequireFakirSuccess(prepared);
        var data = Map(prepared, "data");
        if (!Uri.TryCreate(FakirOrigin, Get(data, "link"), out var stage) || stage == FakirOrigin || !IsTakefileOrigin(FakirOrigin, stage))
            throw new IOException("FakirDebrid did not return a file stage.");
        bool resume = ArdFlag(data, "resumable");
        int chunks = (int)Math.Min(64, Math.Max(0, Number(data, "maxchunks") ?? 1));
        var policy = new SavedHttpPolicy(resume, resume && chunks != 1, 0, MaximumActiveFiles: 2, MaximumChunks: chunks);
        if (queued != null)
        {
            queued.HttpPolicy = policy;
            queued.FakirProtectedStage = ProtectFakirStage(stage, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        return (await WaitForFakirStage(stage, false, token), policy, password);
    }

    private static string ProtectFakirStage(Uri stage, long started) =>
        SavedAccount.ProtectValue(started.ToString(CultureInfo.InvariantCulture) + "|" + stage.AbsoluteUri);

    private static Uri ReadFakirStage(string protectedStage)
    {
        var parts = SavedAccount.ReadProtectedValue(protectedStage)?.Split(new[] { '|' }, 2);
        return parts?.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long started) &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - started is >= 0 and < 21600000 &&
            Uri.TryCreate(parts[1], UriKind.Absolute, out var stage) && stage != FakirOrigin && IsTakefileOrigin(FakirOrigin, stage)
            ? stage : null;
    }

    private async Task<Uri> WaitForFakirStage(Uri stage, bool saved, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        for (int attempt = 0; ; attempt++)
        {
            Dictionary<string, object> status;
            try
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
                status = await ReadFakir(stage, null, timeout.Token, allowExpiredStage: saved && attempt == 0);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new IOException("FakirDebrid is still preparing the file.");
            }
            if (saved && attempt == 0 && (status == null || status.TryGetValue("success", out var success) && success is false))
                return null;
            RequireFakirSuccess(status);
            var delivery = Map(status, "data");
            string state = Get(delivery, "state");
            if (string.Equals(state, "processing", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(Get(delivery, "link"), UriKind.Absolute, out var file) && IsGeneratedFile(file, FakirDebrid))
                return file;
            throw new IOException("FakirDebrid did not return a downloadable file.");
        }
    }

    private async Task<HttpResponseMessage> OpenFakirDelivery(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var cached = DirectHttpAddress(SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedDelivery));
        if (IsGeneratedFile(cached, FakirDebrid) && !IsTakefileOrigin(FakirOrigin, cached))
        {
            var response = await OpenGeneratedDelivery(file, cached, FakirDebrid, range, token);
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone or HttpStatusCode.NotFound))
                return RequireSavedDeliverySize(response, file, FakirDebrid);
            response.Dispose();
            file.GeneratedLinkProtectedDelivery = null;
        }
        var (address, _, _) = await RequestFakir(account, file.Url,
            SavedAccount.ReadProtectedValue(file.GeneratedLinkProtectedPassword), false, token, file);
        var renewed = RequireSavedDeliverySize(await OpenGeneratedDelivery(file, address, FakirDebrid, range, token), file, FakirDebrid);
        if (renewed.IsSuccessStatusCode) file.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(address.AbsoluteUri);
        return renewed;
    }

    private async Task<DownloadFile> ResolveQueuedFakir(DownloadFile saved, Uri source, string destination,
        SavedAccount account, CancellationToken token)
    {
        if (account is not { Enabled: true, Provider: FakirDebrid } || saved.FileAccount?.Matches(account) == false ||
            saved.GeneratedLinkAccountName != null && !string.Equals(saved.GeneratedLinkAccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        if (saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        string historicalDelivery = Get(properties, "fakirdebrid.netdirectlink") ?? Get(descriptor, "fakirdebrid.netdirectlink");
        var deliveries = new[] { DirectHttpAddress(SavedAccount.ReadProtectedValue(saved.GeneratedLinkProtectedDelivery)),
            DirectHttpAddress(historicalDelivery) }.Where(address => IsGeneratedFile(address, FakirDebrid) &&
                !IsTakefileOrigin(FakirOrigin, address)).Distinct().ToArray();
        bool IsOriginal(Uri address) => IsDebridPublicLink(address) && !IsHost(address, FakirDebrid) &&
            !deliveries.Contains(address) && (address != saved.Url || saved.GeneratedLinkProvider == FakirDebrid);
        var original = DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink"));
        if (!IsOriginal(original))
        {
            var known = ReadQueuedStreamPages(saved, source, IsOriginal)
                .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
                .Where(IsOriginal).Distinct().Take(2).ToArray();
            original = known.Length == 1 ? known[0] : null;
        }
        var stage = DirectHttpAddress(Get(properties, "fakirdebrid_apilink") ?? Get(descriptor, "fakirdebrid_apilink"));
        long started = Number(properties, "fakirdebrid_apilink_timestamp") ?? Number(descriptor, "fakirdebrid_apilink_timestamp") ?? 0;
        string protectedStage = stage != null && IsTakefileOrigin(FakirOrigin, stage)
            ? ProtectFakirStage(stage, started) : null;
        protectedStage = new[] { saved.FakirProtectedStage, saved.GeneratedLinkProtectedDelivery, protectedStage }
            .FirstOrDefault(value => ReadFakirStage(value) != null);
        var retained = ReadFakirStage(protectedStage);
        async Task<DownloadFile> ReadAttachment(Uri address)
        {
            if (!IsGeneratedFile(address, FakirDebrid) || IsTakefileOrigin(FakirOrigin, address)) return null;
            try
            {
                var package = await DiscoverHttpAttachment(original ?? FakirOrigin, address, destination, token,
                    candidate => IsGeneratedFile(candidate, FakirDebrid), getOnUnsupportedHead: true, allowInline: true);
                var match = package?.Files.SingleOrDefault();
                return match?.Size == saved.Size && string.Equals(match.Name, saved.Name, StringComparison.OrdinalIgnoreCase) ? match : null;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or HttpRequestException or InvalidDataException or TimeoutException) { return null; }
        }
        Uri delivery = null;
        DownloadFile current = null;
        foreach (var cached in deliveries)
        {
            current = await ReadAttachment(cached);
            if (current == null) continue;
            delivery = cached;
            break;
        }
        if (current == null && retained != null)
        {
            delivery = await WaitForFakirStage(retained, true, token);
            if (!deliveries.Contains(delivery)) current = await ReadAttachment(delivery);
            if (delivery != null && current == null) return null;
        }
        if (current == null)
            return original == null ? null : await ResolveQueuedGeneratedLink(saved, original, destination, account, token);
        long oldChunks = Number(properties, "fakirdebrid_maxchunks") ?? Number(descriptor, "fakirdebrid_maxchunks") ?? -10;
        int chunks = (int)Math.Abs(Math.Max(-64, Math.Min(64, oldChunks)));
        bool resume = !bool.TryParse(Get(properties, "fakirdebrid_resume") ?? Get(descriptor, "fakirdebrid_resume"), out bool savedResume) || savedResume;
        current.Url = original ?? FakirOrigin;
        current.GeneratedLinkProvider = FakirDebrid;
        current.GeneratedLinkAccountName = account.Name;
        current.GeneratedLinkProtectedDelivery = SavedAccount.ProtectValue(delivery.AbsoluteUri);
        current.FakirProtectedStage = retained == null ? null : protectedStage;
        current.GeneratedLinkProtectedPassword = saved.GeneratedLinkProtectedPassword;
        current.RequiresAccount = true;
        current.HttpPolicy = saved.HttpPolicy ??
            new SavedHttpPolicy(resume, resume && chunks != 1, 0, MaximumActiveFiles: 2, MaximumChunks: chunks);
        current.RelativeFolder = saved.RelativeFolder;
        BindFileToAccount(current, account);
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }
}
