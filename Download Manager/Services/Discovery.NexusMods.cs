using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string NexusMods = "nexusmods.com";
    private static readonly Uri NexusApi = new("https://api.nexusmods.com/v1/");
    private static readonly Uri NexusSite = new("https://www.nexusmods.com/");
    private static readonly Regex NexusGame = new(@"\A[a-z0-9_-]+\z", RegexOptions.CultureInvariant);
    private const string NexusLegacyFilePath = "/Core/Libs/Common/Widgets/DownloadPopUp";
    private static readonly Regex NexusFileHeader = new("""<dt\b(?<attributes>[^>]*)>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly string NexusApplicationVersion = typeof(Discovery).Assembly.GetName().Version.ToString(3);

    private static string NexusNumber(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static bool TryNexusSource(Uri source, out string game, out long modId, out long? fileId)
    {
        game = null;
        modId = 0;
        fileId = null;
        if (source == null || !source.IsAbsoluteUri || source.UserInfo.Length != 0 || !source.IsDefaultPort)
            return false;
        bool ticket = source.Scheme == "nxm";
        if (!ticket && (!IsWeb(source) || source.Host is not (NexusMods or "www.nexusmods.com"))) return false;
        string[] path = source.AbsolutePath.Trim('/').Split('/');
        int modIndex = ticket ? 0 : 1;
        if (path.Length != (ticket ? 4 : 3) || path[modIndex] != "mods" ||
            !long.TryParse(path[modIndex + 1], NumberStyles.None, CultureInfo.InvariantCulture, out modId) || modId <= 0)
            return false;

        game = ticket ? source.Host : path[0];
        if (!NexusGame.IsMatch(game)) return false;
        string selected = ticket ? path[3] : HttpUtility.ParseQueryString(source.Query)["file_id"];
        if (ticket && path[2] != "files") return false;
        if (selected != null)
        {
            if (!long.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0) return false;
            fileId = id;
        }
        return true;
    }

    private static Uri NexusFilePage(string game, long modId, long? fileId = null) =>
        new(NexusSite, game + "/mods/" + NexusNumber(modId) + (fileId.HasValue ? "?tab=files&file_id=" + NexusNumber(fileId.Value) : ""));

    private static long? ReadNexusLegacyFileId(Uri address)
    {
        if (!IsPostVideoAddress(address, NexusMods) ||
            !address.AbsolutePath.TrimEnd('/').Equals(NexusLegacyFilePath, StringComparison.OrdinalIgnoreCase)) return null;
        string[] ids = HttpUtility.ParseQueryString(address.Query).GetValues("id");
        return ids?.Length == 1 && long.TryParse(ids[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
            ? id : null;
    }

    private static string NexusModApiPath(string game, long modId) => "games/" + game + "/mods/" + NexusNumber(modId);

    private static string NexusTicket(Uri source)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string item in source.Query.TrimStart('?').Split('&'))
        {
            int separator = item.IndexOf('=');
            if (separator <= 0) continue;
            string name = item.Substring(0, separator);
            if (name is not ("key" or "expires")) continue;
            if (parameters.ContainsKey(name)) throw new InvalidDataException("The Nexus Mods download ticket has duplicate fields.");
            parameters[name] = Uri.UnescapeDataString(item.Substring(separator + 1));
        }
        if (!parameters.TryGetValue("key", out string key) || key.Length == 0 || key.Length > 2048 ||
            !HttpToken68.IsMatch(key) || !parameters.TryGetValue("expires", out string expiry) ||
            !long.TryParse(expiry, NumberStyles.None, CultureInfo.InvariantCulture, out long expires))
            throw new InvalidDataException("The Nexus Mods manager link does not contain a valid download ticket.");
        if (expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new InvalidDataException("The Nexus Mods download ticket expired. Copy a new manager link from your browser.");
        return "?key=" + Uri.EscapeDataString(key) + "&expires=" + NexusNumber(expires);
    }

    private static string NexusKey(SavedAccount account)
    {
        if (account?.Provider != NexusMods || !account.Enabled || string.IsNullOrWhiteSpace(account.Name)) return null;
        string secret = account.Secret()?.Trim();
        return secret?.Length is >= 64 and <= 2048 && HttpToken68.IsMatch(secret) ? secret : null;
    }

    private async Task<object> ReadNexusApi(string resource, SavedAccount account, CancellationToken token)
    {
        string secret = NexusKey(account) ?? throw new InvalidDataException("Choose an enabled Nexus Mods account with a valid API key.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NexusApi, resource));
        request.Headers.Add("apikey", secret);
        request.Headers.Add("Application-Name", "Download Manager");
        request.Headers.Add("Application-Version", NexusApplicationVersion);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429)
            throw new InvalidDataException("Nexus Mods has reached its API request limit. Try again after it resets.");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidDataException("Nexus Mods rejected the saved API key.");
        if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.BadRequest &&
            resource.IndexOf("/download_link.json?", StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Nexus Mods did not authorize this download. Use a fresh manager link or an eligible account.");
        response.EnsureSuccessStatusCode();
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(await ReadText(response.Content, token));
    }

    private async Task CheckNexusAccount(SavedAccount account, CancellationToken token)
    {
        var profile = await ReadNexusApi("users/validate.json", account, token) as Dictionary<string, object>;
        if (Number(profile, "user_id") == null)
            throw new InvalidDataException("Nexus Mods did not identify the account.");
        bool premium = profile.TryGetValue("is_premium", out var premiumStatus) && premiumStatus is true;
        account.EngineStatus = premium ? "Premium" :
            profile.TryGetValue("is_supporter", out var supporter) && supporter is true ? "Supporter" : "Free account";
        account.EngineUnlimitedTraffic = false;
        account.EngineTraffic = null;
    }

    private async Task<Package> DiscoverNexusMods(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!TryNexusSource(source, out string game, out long modId, out long? selected))
        {
            if (source.Scheme == "nxm") throw new InvalidDataException("The Nexus Mods manager link is invalid.");
            return null;
        }
        if (NexusKey(account) == null)
        {
            if (source.Scheme == "nxm") throw new InvalidDataException("Add a Nexus Mods API key in Settings to use a manager link.");
            return await DiscoverNexusGuestFiles(source, game, modId, selected, destination, token);
        }

        string ticket = source.Scheme == "nxm" ? NexusTicket(source) : null;
        string resource = NexusModApiPath(game, modId);
        var package = new Package
        {
            Source = NexusFilePage(game, modId, selected), Destination = destination, Account = account, Name = game + " mod " + NexusNumber(modId)
        };
        if (selected.HasValue)
        {
            var metadata = await ReadNexusApi(resource + "/files/" + NexusNumber(selected.Value) + ".json", account, token);
            if (metadata is Dictionary<string, object> row && Number(row, "file_id") == selected)
                AddNexusFile(package, row, game, modId, selected.Value, account, ticket);
            if (package.Files.Count == 1) package.Name = package.Files[0].Name;
        }
        else
        {
            var details = await ReadNexusApi(resource + ".json", account, token) as Dictionary<string, object>;
            string name = Get(details, "name");
            if (!string.IsNullOrWhiteSpace(name)) package.Name = name;
            var listing = await ReadNexusApi(resource + "/files.json", account, token) as Dictionary<string, object>;
            if (listing?.TryGetValue("files", out var entries) == true && entries is IList files)
            {
                var seen = new HashSet<long>();
                foreach (var row in files.OfType<Dictionary<string, object>>())
                    if (Number(row, "file_id") is long id && id > 0 && seen.Add(id))
                        AddNexusFile(package, row, game, modId, id, account, null);
            }
        }

        if (package.Files.Count == 0) throw new InvalidDataException("Nexus Mods did not list an available file for this link.");
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private async Task<Package> DiscoverNexusGuestFiles(Uri source, string game, long modId, long? selected,
        string destination, CancellationToken token)
    {
        var listing = new UriBuilder(NexusFilePage(game, modId)) { Query = "tab=files" }.Uri;
        var (page, html) = await ReadPublicVideoPost(listing, NexusMods, token);
        if (html == null || !TryNexusSource(page, out string actualGame, out long actualMod, out _) ||
            !string.Equals(actualGame, game, StringComparison.OrdinalIgnoreCase) || modId != actualMod) return null;
        var package = new Package { Source = source, Destination = destination, Name = EGalleryTitle(page, html) };
        var seen = new HashSet<long>();
        foreach (Match entry in NexusFileHeader.Matches(html))
        {
            token.ThrowIfCancellationRequested();
            string attributes = entry.Groups["attributes"].Value;
            if (!ReadHtmlAttribute(attributes, "class").Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Contains("file-expander-header") ||
                !long.TryParse(ReadHtmlAttribute(attributes, "data-id"), NumberStyles.None, CultureInfo.InvariantCulture, out long id) ||
                id <= 0 || selected.HasValue && id != selected || !seen.Add(id)) continue;
            string name = WebUtility.HtmlDecode(ReadHtmlAttribute(attributes, "data-name")).Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;
            long? size = long.TryParse(ReadHtmlAttribute(attributes, "data-size"), NumberStyles.None, CultureInfo.InvariantCulture,
                out long kib) && kib > 0 && kib < long.MaxValue / 1024 ? kib * 1024 : null;
            package.Files.Add(new DownloadFile
            {
                Name = FileNames.Safe(name), Url = NexusFilePage(game, modId, id), Size = size, HasEstimatedSize = size.HasValue,
                Category = FileCategory.Archives, NexusMod = new NexusModDownload(game, modId, id, null, null)
            });
        }
        return package.Files.Count == 0 ? null : package;
    }

    private static void AddNexusFile(Package package, Dictionary<string, object> row, string game, long modId, long fileId,
        SavedAccount account, string ticket)
    {
        string name = Get(row, "file_name");
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
            name.Any(char.IsControl))
            return;
        string category = Get(row, "category_name");
        string checksum = ReadHexDigest(row, "sha256", 64);
        if (checksum == null && Uri.TryCreate(Get(row, "external_virus_scan_url"), UriKind.Absolute, out var scan) &&
            scan.Scheme == Uri.UriSchemeHttps && scan.Host is ("virustotal.com" or "www.virustotal.com"))
        {
            var path = scan.AbsolutePath.Trim('/').Split('/');
            int index = path[0] == "gui" ? 1 : 0;
            if (path.Length >= index + 2 && path[index] == "file" && path[index + 1].Length == 64 && path[index + 1].All(Uri.IsHexDigit))
                checksum = path[index + 1];
        }
        package.Files.Add(new DownloadFile
        {
            Name = name, Url = NexusFilePage(game, modId, fileId), Size = Number(row, "size_in_bytes"), Checksum = checksum,
            Category = FileNames.Category(name), RelativeFolder = string.IsNullOrWhiteSpace(category) ? null : FileNames.Safe(category),
            RequiresAccount = true, NexusMod = new NexusModDownload(game, modId, fileId, account.Name,
                ticket == null ? null : SavedAccount.ProtectValue(ticket))
        });
    }

    internal static bool MatchesNexusTicket(DownloadFile existing, DownloadFile incoming) =>
        existing.NexusMod is { } current && incoming.NexusMod is { ProtectedTicket: not null } replacement &&
        current.Game == replacement.Game && current.ModId == replacement.ModId && current.FileId == replacement.FileId &&
        string.Equals(current.AccountName, replacement.AccountName, StringComparison.OrdinalIgnoreCase) &&
        (existing.Size == null || incoming.Size == existing.Size) &&
        (existing.Checksum == null || string.Equals(existing.Checksum, incoming.Checksum, StringComparison.OrdinalIgnoreCase));

    private static bool NexusMirror(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (IsHost(uri, "nexus-cdn.com") || IsHost(uri, NexusMods) && uri.Host != NexusApi.Host);

    internal async Task<DownloadFile> ResolveNexusDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var mod = file.NexusMod;
        if (mod is { AccountName: null })
            return await ResolveNexusBrowserDownload(file, mod, token);
        if (mod == null || !NexusGame.IsMatch(mod.Game ?? "") || mod.ModId <= 0 || mod.FileId <= 0 ||
            account?.Provider != NexusMods || !string.Equals(mod.AccountName, account.Name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Enable the saved Nexus Mods account to download this file.");
        string ticket = mod.ProtectedTicket == null ? "" : NexusTicket(new Uri("nxm://" + mod.Game + "/mods/" +
            NexusNumber(mod.ModId) + "/files/" + NexusNumber(mod.FileId) + SavedAccount.ReadProtectedValue(mod.ProtectedTicket)));

        var links = await ReadNexusApi(NexusModApiPath(mod.Game, mod.ModId) + "/files/" + NexusNumber(mod.FileId) +
            "/download_link.json" + ticket, account, token) as IList;
        var address = links?.OfType<Dictionary<string, object>>()
            .Select(row => Uri.TryCreate(Get(row, "URI"), UriKind.Absolute, out var uri) ? uri : null)
            .FirstOrDefault(uri => uri != null && NexusMirror(uri));
        if (address == null) throw new InvalidDataException("Nexus Mods did not provide an available download server.");
        return new DownloadFile
        {
            Name = file.Name, Url = address, Size = file.Size, Checksum = file.Checksum, NexusMod = mod
        };
    }

    private async Task<DownloadFile> ResolveNexusBrowserDownload(DownloadFile file, NexusModDownload mod, CancellationToken token)
    {
        if (RequestBrowserLink == null || !TryNexusSource(file.Url, out string game, out long modId, out long? fileId) ||
            game != mod.Game || modId != mod.ModId || fileId != mod.FileId)
            throw new InvalidDataException("The saved Nexus Mods file page is invalid.");
        var (address, _) = await RequestBrowserLink(file.Url, token);
        if (address == null || !NexusMirror(address) || address == file.Url)
            throw new IOException("Paste the file download link provided by Nexus Mods.");
        var package = await DiscoverHttpAttachment(file.Url, address, null, token, NexusMirror, preferGet: true);
        var delivery = package?.Files.SingleOrDefault();
        if (delivery?.Size is not > 0 || file.Size is long expected &&
            (file.HasEstimatedSize ? Math.Abs(delivery.Size.Value - expected) > 1024 : delivery.Size != expected))
            throw new InvalidDataException("The Nexus Mods download does not match the selected file size.");
        delivery.NexusMod = mod;
        delivery.Checksum = file.Checksum;
        return delivery;
    }

    private async Task<DownloadFile> ResolveQueuedNexusMod(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        bool guest = NexusKey(account) == null;
        if (file.FileAccount?.Matches(account) == false || guest && file.RequiresAccount ||
            file.NexusMod is { AccountName: { } name } && !string.Equals(name, account?.Name, StringComparison.OrdinalIgnoreCase))
            return null;
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadSavedCrawlerValues(descriptor, properties, "URL", "url", "URL_CONTENT", "URL_ORIGIN",
            "URL_REFERRER", "URL_CONTAINER", "mainlink").Select(value =>
                Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null).Prepend(source).Prepend(file.Url).ToArray();
        var addresses = retained.Where(uri => TryNexusSource(uri, out _, out _, out _)).ToArray();
        if (guest && addresses.Any(uri => uri.Scheme == "nxm")) return null;
        var paths = addresses.Select(uri =>
        {
            TryNexusSource(uri, out string game, out long mod, out long? id);
            return (Game: game, Mod: (long?)mod, File: id);
        }).Concat(new[]
        {
            (Game: file.NexusMod?.Game, Mod: file.NexusMod?.ModId, File: file.NexusMod?.FileId),
            (Game: Get(properties, "game_domain_name"), Mod: Number(properties, "mod_id"), File: Number(properties, "file_id")),
            (Game: Get(descriptor, "game_domain_name"), Mod: Number(descriptor, "mod_id"), File: Number(descriptor, "file_id"))
        }).ToArray();
        var games = paths.Select(path => path.Game).Where(game => !string.IsNullOrWhiteSpace(game)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var mods = paths.Select(path => path.Mod).Where(mod => mod.HasValue).Distinct().Take(2).ToArray();
        var files = paths.Select(path => path.File).Concat(retained.Select(ReadNexusLegacyFileId))
            .Where(id => id.HasValue).Distinct().Take(2).ToArray();
        if (games.Length != 1 || !NexusGame.IsMatch(games[0]) || mods.Length != 1 || mods[0] is not > 0 ||
            files.Length != 1 || files[0] is not > 0) return null;
        var original = NexusFilePage(games[0], mods[0].Value, files[0]);

        try
        {
            var package = await DiscoverNexusMods(original, destination, account, token);
            var current = package?.Files.SingleOrDefault();
            if (current == null) return null;
            if (guest)
            {
                if (file.Size is long length && !file.HasEstimatedSize && current.Size.HasValue && Math.Abs(current.Size.Value - length) > 1024)
                    return null;
                current.Size = file.Size ?? current.Size;
                current.HasEstimatedSize = file.Size.HasValue ? file.HasEstimatedSize : current.HasEstimatedSize;
            }
            if (file.NexusMod?.ProtectedTicket != null && current.NexusMod.ProtectedTicket == null)
                current.NexusMod = current.NexusMod with { ProtectedTicket = file.NexusMod.ProtectedTicket };
            if (!guest)
                foreach (var address in addresses.Where(uri => uri.Scheme == "nxm"))
                {
                    try
                    {
                        string ticket = NexusTicket(address);
                        current.NexusMod = current.NexusMod with { ProtectedTicket = SavedAccount.ProtectValue(ticket) };
                        break;
                    }
                    catch (InvalidDataException) { }
                }
            current.RelativeFolder = file.RelativeFolder ?? current.RelativeFolder;
            return RestoreIdentifiedQueuedFile(file, current, ReadQueuedChecksum(file));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or TimeoutException)
        {
            return null;
        }
    }
}
