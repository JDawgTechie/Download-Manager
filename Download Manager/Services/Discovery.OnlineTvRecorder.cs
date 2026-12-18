using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string OnlineTvRecorder = "onlinetvrecorder.com";
    private static readonly Uri OtrOrigin = new("https://www.onlinetvrecorder.com/");
    private static readonly Regex OtrRecording = new(@"\A/download/[0-9]+/[0-9]+/[0-9]+/[a-f0-9]{32}/de/[^/]+\z", RegexOptions.IgnoreCase);
    private static readonly Regex OtrApiLink = new("""\bapilink\s*=\s*["'](?<value>[^"'<>]+)["']""", RegexOptions.IgnoreCase);
    private static readonly Regex OtrAccountLinks = new("""\b(?:logout|abmelden|aktion=gwp)\b""", RegexOptions.IgnoreCase);
    private static readonly Regex OtrPoints = new("""aktion=gwp["'][^>]*>\s*(?<value>[0-9]+(?:\.[0-9]+)?)""", RegexOptions.IgnoreCase);
    private static readonly TimeZoneInfo OtrTimeZone = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    private static bool IsOtrHost(Uri uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo.Length: 0 } &&
        (IsPostVideoAddress(uri, OnlineTvRecorder) ||
         IsWeb(uri) && uri.Host.StartsWith("81.95.11.", StringComparison.Ordinal) &&
         byte.TryParse(uri.Host.Substring("81.95.11.".Length), out byte finalOctet) && finalOctet is > 0 and < 100);

    internal static bool IsOtrRecording(Uri uri) => IsOtrHost(uri) && OtrRecording.IsMatch(uri.AbsolutePath);

    private async Task<(CookieContainer Cookies, string Profile)> ReadOtrAccount(SavedAccount account, CancellationToken token)
    {
        var jar = new CookieContainer();
        string secret = account.Secret() ?? "";
        if (IsAbbyWintersCookie(secret) || secret.TrimStart().StartsWith("[", StringComparison.Ordinal))
            ImportTakefileSession(jar, OtrOrigin, secret, OnlineTvRecorder);
        else
        {
            if (string.IsNullOrWhiteSpace(account.Name) || secret.Length == 0)
                throw new IOException("Enter the OnlineTVRecorder email and password.");
            jar.Add(OtrOrigin, new Cookie("OTRCOUNTRY", "DE", "/"));
            await ReadScopedMemberPage(OtrOrigin, new Uri(OtrOrigin, "v2/?go=login"), jar, token, new()
            {
                ["rememberlogin"] = "on", ["btn_login"] = "Anmelden", ["backto"] = "?",
                ["email"] = account.Name, ["password"] = secret
            }, "OnlineTVRecorder");
        }
        var (_, profile) = await ReadScopedMemberPage(OtrOrigin, OtrOrigin, jar, token, siteName: "OnlineTVRecorder");
        if (!OtrAccountLinks.IsMatch(profile ?? "")) throw new IOException("OnlineTVRecorder did not accept the saved sign-in.");
        return (jar, profile);
    }

    private async Task CheckOtrAccount(SavedAccount account, CancellationToken token)
    {
        var (_, profile) = await ReadOtrAccount(account, token);
        string points = FilePageValue(OtrPoints, profile);
        account.EngineStatus = points.Length == 0 ? "Registered account" : $"Registered account · {points} points";
        account.EngineUnlimitedTraffic = true;
    }

    private static Package DiscoverOtr(Uri source, string destination, SavedAccount account)
    {
        if (!IsOtrRecording(source) || account != null && account.Provider != OnlineTvRecorder) return null;
        string name = FileNames.Safe(Uri.UnescapeDataString(source.Segments.Last()));
        var package = new Package { Source = source, Name = name, Destination = destination, Account = account };
        AddEGalleryFile(package, source, name);
        BindFileToAccount(package.Files[0], account);
        package.Files[0].HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: 2);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedOtr(DownloadFile saved, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        string provider = saved.EngineHost;
        if (saved.FileAccount?.Matches(account) == false || account != null && account.Provider != provider ||
            saved.RequiresAccount && account == null || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        bool IsRecording(Uri url) => provider == OnlineTvRecorder ? IsOtrRecording(url) :
            OtrMirrorProvider(url) == provider && OtrMirrorName(url) != null;
        var page = IsRecording(saved.Url) ? saved.Url : IsRecording(source) ? source : null;
        if (page == null) return null;
        var package = provider == OnlineTvRecorder ? DiscoverOtr(page, destination, account) :
            await DiscoverOtrMirror(page, destination, account, token);
        var file = package?.Files.SingleOrDefault();
        if (!string.Equals(file?.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (provider == OtrDatenkeller && file.Size != saved.Size) return null;
        file.Size ??= saved.Size;
        file.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, file, ReadQueuedChecksum(saved));
    }

    private Task<HttpResponseMessage> SendOtrFile(Uri address, CookieContainer jar, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowExternalDelivery)
    {
        return GetFollowing(address, token, (request, next) =>
        {
            bool provider = IsOtrHost(next) && (next.Scheme == "https" || next.Host == address.Host);
            if (!provider && !(allowExternalDelivery && IsPublishedFileDelivery(next)))
                throw new InvalidDataException("OnlineTVRecorder redirected outside its file service.");
            if (provider && next.Scheme == "https" && IsPostVideoAddress(next, OnlineTvRecorder))
            {
                string cookie = jar.GetCookieHeader(next);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range?.Invoke(request, next);
        });
    }

    private async Task<HttpResponseMessage> OpenOtr(DownloadFile file, SavedAccount account,
        Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        account = SelectBoundProviderAccount(file, account, OnlineTvRecorder);
        bool member = account is { Enabled: true, Provider: OnlineTvRecorder };
        if (file.RequiresAccount && !member) throw new IOException("Select the saved OnlineTVRecorder account for this recording.");
        if (!member && TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, OtrTimeZone).Hour >= 8)
            throw new IOException("OnlineTVRecorder free downloads begin at midnight Berlin time.");
        var jar = member ? (await ReadOtrAccount(account, token)).Cookies : new CookieContainer();

        var response = await SendOtrFile(file.Url, jar, range, token, allowExternalDelivery: true);
        if (!response.IsSuccessStatusCode || !IsUnexpectedHtml(response, file)) return response;
        Uri queue;
        using (response)
        {
            string html = await ReadText(response.Content, token);
            var page = response.RequestMessage?.RequestUri ?? file.Url;
            if (!IsOtrHost(page) || !Uri.TryCreate(page, FilePageValue(OtrApiLink, html), out queue) ||
                !IsOtrHost(queue) || queue.Host != page.Host && queue.Scheme != "https")
                throw new IOException("OnlineTVRecorder did not publish a recording or queue URL.");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(2));
        while (true)
        {
            using var status = await SendOtrFile(queue, jar, null, deadline.Token, allowExternalDelivery: false);
            if (!status.IsSuccessStatusCode) throw new IOException($"OnlineTVRecorder returned HTTP {(int)status.StatusCode} for the queue.");
            var data = ReadProviderJsonObject(await ReadText(status.Content, deadline.Token));
            string link = Get(data, "filedownloadlink");
            if (Uri.TryCreate(queue, link, out var delivery) && link is { Length: > 0 } &&
                (IsPublishedFileDelivery(delivery) || IsOtrHost(delivery) && delivery.Host == queue.Host))
                return await SendOtrFile(delivery, jar, range, token, allowExternalDelivery: true);
            if (Number(data, "queueposition") == null && Number(data, "refreshTime") == null)
                throw new IOException("OnlineTVRecorder did not return a valid queue position.");
            long delay = Number(data, "refreshTime") ?? 30;
            delay = Math.Max(5, delay);
            if (delay > 7200) throw new IOException($"OnlineTVRecorder requires a wait of {delay.ToString(CultureInfo.InvariantCulture)} seconds.");
            await Task.Delay(TimeSpan.FromSeconds(delay), deadline.Token);
        }
    }
}
