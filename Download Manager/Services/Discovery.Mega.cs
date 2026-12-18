using System.Collections;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri MegaApi = new("https://g.api.mega.co.nz/");
    internal const string Mega = "mega.nz";

    private async Task<Package> DiscoverMegaShare(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        if (!MegaPublicLink.IsShareSite(source) || account != null && account.Provider != Mega) return null;
        if (account is { Enabled: true, Provider: Mega } && IsMegaAccountPage(source))
            return await DiscoverMegaAccountFiles(source, destination, account, token);
        var package = await DiscoverMegaLockedLink(source, destination, token) ?? await DiscoverMegaFile(source, destination, token) ??
            await DiscoverMegaFolder(source, destination, token);
        if (package == null || account == null) return package;
        await GetMegaSession(account, null, token);
        package.Account = account;
        package.SetAccountStatus(AccountState.Connected);
        return package;
    }

    private async Task<Package> DiscoverMegaFile(Uri source, string destination, CancellationToken token)
    {
        var link = MegaPublicLink.Parse(source);
        if (link == null) return null;
        var file = await ReadMegaFile(source, link, false, token);
        var package = new Package { Source = source, Name = file.Name, Destination = destination };
        package.Files.Add(file);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedMegaFile(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        var descriptor = ReadProviderJsonObject(file.EngineLink);
        var stored = Map(descriptor, "properties");
        Uri ReadAddress(string raw) => raw != null && TryDecodeMegaLink(raw, out var decoded) ? decoded : DirectHttpAddress(raw);
        var address = ReadAddress(file.Url?.OriginalString);
        var originals = ReadSavedCrawlerValues(descriptor, stored, "URL", "url").Select(ReadAddress)
            .Prepend(address).Where(MegaPublicLink.IsShareSite).ToArray();
        if (file.RequiresAccount || file.CloudShareFile is { Provider: Mega, AccountName: not null })
        {
            if (account is not { Enabled: true, Provider: Mega } || file.FileAccount?.Matches(account) == false ||
                file.CloudShareFile is not { Provider: Mega, AccountName: { } name, MegaAccountUser: { } user, Identity: { } identity } ||
                !MegaPublicLink.IsHandle(identity) || MegaPublicLink.Decode(user)?.Length != 8 ||
                !string.Equals(name, account.Name, StringComparison.OrdinalIgnoreCase)) return null;
            address = new Uri("https://mega.nz/fm/" + identity);
            var drive = await DiscoverMegaAccountFiles(address, destination, account, token, user);
            var node = drive?.Files.SingleOrDefault(item =>
                item.CloudShareFile is { Provider: Mega } grant && grant.Identity == identity && grant.MegaAccountUser == user);
            return RestoreQueuedMegaMetadata(file, node);
        }
        var publicFiles = originals.Select(uri => (Address: uri, File: MegaPublicLink.Parse(uri)))
            .Where(item => item.File != null).GroupBy(item => item.File.TransferTag, StringComparer.Ordinal).Take(2).ToArray();
        if (publicFiles.Length > 1) return null;
        if (publicFiles.Length == 1)
        {
            var entry = publicFiles[0].First();
            if (file.MegaFolderEntry != null || ReadSavedCrawlerValues(descriptor, stored, "pn").Any() ||
                originals.Any(uri => ReadMegaFolderLink(uri) != null || ReadMegaLegacyFolderFile(uri) != null ||
                    ReadMegaLockedLink(uri) is { } locked && (locked.Folder || locked.Handle != entry.File.Handle || locked.Envelope != null)))
                return null;
            return RestoreQueuedMegaMetadata(file, await ReadMegaFile(entry.Address, entry.File, false, token));
        }
        var protectedLinks = originals.Select(uri => (Address: uri, Link: ReadMegaLockedLink(uri)))
            .Where(item => item.Link != null)
            .GroupBy(item => (item.Link.Handle, item.Link.Folder, Envelope: item.Link.Envelope == null
                ? null : MegaPublicLink.Encode(item.Link.Envelope))).Take(2).ToArray();
        if (protectedLinks.Length > 1) return null;
        var protectedAddress = protectedLinks.Length == 1 ? protectedLinks[0].First().Address :
            !originals.Any(uri => ReadMegaFolderLink(uri) != null || ReadMegaLegacyFolderFile(uri) != null) &&
            ReadMegaLockedLink(source) != null ? source : null;
        if (protectedAddress != null)
        {
            var locked = ReadMegaLockedLink(protectedAddress);
            if (!locked.Folder && (protectedLinks.Length == 1 || file.CloudShareFile?.Identity == locked.Handle))
            {
                if (locked.Envelope == null)
                {
                    var keys = ReadSavedCrawlerValues(descriptor, stored, "downloadPassword").Select(MegaPublicLink.Decode)
                        .Where(key => key?.Length == 32).ToArray();
                    if (keys.Length > 0)
                    {
                        if (keys.Any(key => !key.SequenceEqual(keys[0]))) return null;
                        var link = new Uri("https://mega.nz/file/" + locked.Handle + "#" + MegaPublicLink.Encode(keys[0]));
                        return RestoreQueuedMegaMetadata(file, await ReadMegaFile(link, MegaPublicLink.Parse(link), false, token));
                    }
                }
                return RestoreQueuedMegaMetadata(file,
                    (await DiscoverMegaLockedLink(protectedAddress, destination, token))?.Files.SingleOrDefault());
            }
            if (locked.Folder && (locked.Envelope != null || !ReadSavedCrawlerValues(descriptor, stored, "mk", "fk").Any() &&
                file.MegaFolderEntry == null && !originals.Any(uri => ReadMegaFolderLink(uri) != null || ReadMegaLegacyFolderFile(uri) != null)))
                return await ResolveQueuedMegaLockedFolder(file, protectedAddress, locked.Handle, destination, token);
        }
        var folderAddresses = originals.Concat(ReadSavedCrawlerValues(descriptor, stored, "mainlink", "URL_CONTAINER", "URL_ORIGIN")
            .Select(ReadAddress)).Append(source).Where(MegaPublicLink.IsShareSite).ToArray();
        var folders = folderAddresses
            .Select(uri => (Address: uri, Folder: ReadMegaFolderLink(uri))).Where(item => item.Folder != null).ToArray();
        var legacy = folderAddresses.Select(ReadMegaLegacyFolderFile).Where(item => item != null).ToArray();
        var keyless = folderAddresses.Select(uri => MegaKeylessFolderSelection.Match(MegaPublicLink.LinkRoute(uri)))
            .Where(match => match.Success).ToArray();
        var knownFolderIds = new[] { file.MegaFolderEntry?.FolderHandle, Get(stored, "pn"), Get(descriptor, "pn") }
            .Concat(folders.Select(item => item.Folder.Handle)).Concat(legacy.Select(item => item.FolderHandle))
            .Concat(keyless.Select(item => item.Groups["folder"].Value))
            .Append(protectedAddress != null && ReadMegaLockedLink(protectedAddress) is { Folder: true } lockedFolder ? lockedFolder.Handle : null)
            .Where(value => value != null)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (knownFolderIds.Length != 1 || !MegaPublicLink.IsHandle(knownFolderIds[0])) return null;
        string folderId = knownFolderIds[0];
        var folderKeys = new[] { Get(stored, "mk"), Get(descriptor, "mk") }.Where(value => value != null)
            .Select(MegaPublicLink.Decode).Concat(folders.Select(item => item.Folder.Key)).ToArray();
        if (folderKeys.Any(key => key?.Length != 16 || !key.SequenceEqual(folderKeys[0]))) return null;
        var selections = folders.Select(item => item.Folder)
            .Where(item => item.Selection.Length > 0 && item.SelectionType != "folder").Select(item => item.Selection)
            .Concat(legacy.Select(item => item.FileHandle))
            .Concat(keyless.Where(item => item.Groups["type"].Value == "file").Select(item => item.Groups["selection"].Value))
            .Append(file.MegaFolderEntry?.FileHandle).Where(value => value != null).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (selections.Length > 1) return null;
        string handle = selections.SingleOrDefault();
        var nodeKeys = new[] { file.MegaFolderEntry?.FileKey, Get(stored, "fk"), Get(descriptor, "fk") }
            .Concat(legacy.Select(item => item.FileKey)).Where(value => value != null).Select(MegaPublicLink.Decode).ToArray();
        if (nodeKeys.Any(key => key?.Length != 32 || !key.SequenceEqual(nodeKeys[0]))) return null;
        if (handle == null && nodeKeys.Length == 0) return null;
        byte[] key = nodeKeys.FirstOrDefault();
        if (folderKeys.Length == 0)
        {
            if (!MegaPublicLink.IsHandle(handle) || key == null) return null;
            var entry = new MegaFolderFile(folderId, handle, MegaPublicLink.Encode(key));
            var legacyAddress = new Uri($"https://mega.nz/#N!{handle}!{entry.FileKey}###n={folderId}");
            return RestoreQueuedMegaMetadata(file, await ReadMegaSelectedFolderFile(legacyAddress, entry, token));
        }
        var (folderAddress, folder) = folders.FirstOrDefault(item => handle == null || item.Folder.Selection == handle);
        if (folder == null || handle != null && folder.Selection != handle)
        {
            string suffix = handle == null ? "" : "/file/" + handle;
            folderAddress = new Uri($"https://mega.nz/folder/{folderId}#{MegaPublicLink.Encode(folderKeys[0])}{suffix}");
            folder = ReadMegaFolderLink(folderAddress);
        }
        if (folder == null) return null;
        var package = await DiscoverMegaFolderEntries(folderAddress, folder, destination, token);
        var candidates = package?.Files.Where(item => item.MegaFolderEntry is { } entry &&
            (handle != null ? entry.FileHandle == handle : key != null || entry.FileHandle == folder.Selection) &&
            (key == null || key.SequenceEqual(MegaPublicLink.Decode(entry.FileKey) ?? Array.Empty<byte>())) &&
            string.Equals(item.Name, file.Name, StringComparison.OrdinalIgnoreCase) && MatchesQueuedMetadata(file, item, null))
            .Take(2).ToArray();
        return candidates?.Length == 1 ? RestoreQueuedMegaMetadata(file, candidates[0]) : null;
    }

    private async Task<DownloadFile> ResolveQueuedMegaLockedFolder(DownloadFile saved, Uri source, string folder,
        string destination, CancellationToken token)
    {
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var oldFolders = new[] { saved.CloudShareFile?.MegaFolderHandle, saved.MegaFolderEntry?.FolderHandle,
            Get(properties, "pn"), Get(descriptor, "pn") }.Where(id => id != null).Distinct(StringComparer.Ordinal).ToArray();
        string handle = saved.CloudShareFile?.Identity ?? saved.MegaFolderEntry?.FileHandle;
        string key = SavedAccount.ReadProtectedValue(saved.CloudShareFile?.MegaProtectedNodeKey);
        if (string.IsNullOrEmpty(key)) key = saved.MegaFolderEntry?.FileKey ?? Get(properties, "fk") ?? Get(descriptor, "fk");
        byte[] stored = MegaPublicLink.Decode(key);
        if (oldFolders.Any(id => id != folder) || key != null && stored?.Length != 32 ||
            handle == null && stored == null)
            return null;
        var package = await DiscoverMegaLockedLink(source, destination, token);
        var candidates = package?.Files.Where(item => item.CloudShareFile is { Provider: Mega } grant &&
            (handle == null || handle == grant.Identity) &&
            (stored == null || stored.SequenceEqual(
                MegaPublicLink.Decode(SavedAccount.ReadProtectedValue(grant.MegaProtectedNodeKey)) ?? Array.Empty<byte>())) &&
            string.Equals(item.Name, saved.Name, StringComparison.OrdinalIgnoreCase) && MatchesQueuedMetadata(saved, item, null)).Take(2).ToArray();
        return candidates?.Length == 1 ? RestoreQueuedMegaMetadata(saved, candidates[0]) : null;
    }

    private static DownloadFile RestoreQueuedMegaMetadata(DownloadFile saved, DownloadFile current)
    {
        if (current == null || !string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)) return null;
        current.RelativeFolder = saved.RelativeFolder ?? current.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    internal async Task<DownloadFile> ResolveMegaDownload(DownloadFile file, SavedAccount account, CancellationToken token)
    {
        var link = MegaPublicLink.FromQueuedFile(file) ?? throw new InvalidDataException("The saved MEGA link is invalid.");
        var privateFile = file.CloudShareFile is { Provider: Mega } grant &&
            (grant.AccountName != null || grant.MegaAccountUser != null) ? grant : null;
        if (privateFile != null && (account is not { Enabled: true, Provider: Mega } ||
            !string.Equals(account.Name, privateFile.AccountName, StringComparison.OrdinalIgnoreCase) ||
            MegaPublicLink.Decode(privateFile.MegaAccountUser)?.Length != 8))
            throw new IOException("Select the MEGA account used to add this private file.");
        var current = await ReadMegaFile(file.Url, link, true, token, link.FolderHandle != null ? file.Name : null, account,
            privateFile?.MegaAccountUser);
        if (file.Size.HasValue && file.Size != current.Size)
            throw new InvalidDataException("The MEGA file size changed. Find the file again before resuming.");
        current.Name = file.Name;
        return current;
    }

    private async Task<DownloadFile> ReadMegaFile(Uri source, MegaPublicLink link, bool download, CancellationToken token,
        string knownName = null, SavedAccount account = null, string privateUser = null)
    {
        var command = new Dictionary<string, object>
        {
            ["a"] = "g", [link.FolderHandle == null && privateUser == null ? "p" : "n"] = link.Handle,
            ["g"] = download ? 1 : 0, ["ssl"] = 2, ["v"] = 2
        };
        var metadata = account?.Provider == Mega
            ? await SendSignedMegaCommand(account, command, link.FolderHandle, token, privateUser)
            : await SendMegaCommand(command, link.FolderHandle, token);
        if (Number(metadata, "s") is not long size)
            throw new InvalidDataException("MEGA did not return public file information.");
        string name = knownName ?? Get(Parse(link.ReadAttributes(Get(metadata, "at"))), "n");
        if (knownName == null && !IsMegaNodeName(name))
            throw new InvalidDataException("MEGA did not return a valid file name.");

        var file = new DownloadFile { Name = name, Url = source, Size = size, Category = FileNames.Category(name), MegaPublicFile = true };
        if (!download || size == 0) return file;
        if (metadata.TryGetValue("g", out object locations) && locations is IList { Count: 6 } shards)
        {
            file.MegaRaidServers = shards.Cast<object>().Select(ReadMegaContentAddress).ToArray();
        }
        else
            file.Url = ReadMegaContentAddress(locations);
        return file;
    }

    private static bool IsMegaNodeName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    private static int megaRequestId = new Random().Next();

    private async Task<Dictionary<string, object>> SendMegaCommand(object command, string folderHandle, CancellationToken token,
        string session = null)
    {
        string query = folderHandle == null ? "" : "&n=" + folderHandle;
        if (session != null) query += "&sid=" + Uri.EscapeDataString(session);
        var response = await PostMega("cs", query, new JavaScriptSerializer().Serialize(new[] { command }), token);
        if (response is object[] { Length: 1 } items) response = items[0];
        if (response is int error) throw new MegaApiException(error);
        if (response is not Dictionary<string, object> result)
            throw new InvalidDataException("MEGA did not return the requested content information.");
        return result;
    }

    private sealed class MegaApiException(int code) : IOException(code switch
    {
        -6 or -4 => "MEGA is limiting requests. Try again later.",
        -9 or -11 => "MEGA could not find the requested item or denied access.",
        -15 => "The MEGA session expired.",
        -16 => "MEGA blocked this operation.",
        -17 => "The MEGA account transfer quota has been reached.",
        -26 => "MEGA requires a two-factor authentication code.",
        _ => $"MEGA returned API error {code}."
    })
    {
        internal int Code { get; } = code;
    }

    private async Task<object> PostMega(string route, string query, string body, CancellationToken token)
    {
        string id = Interlocked.Increment(ref megaRequestId).ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(MegaApi, route + "?id=" + id + query));
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        response.EnsureSuccessStatusCode();
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(await ReadText(response.Content, token));
    }

    private static bool IsMegaContentServer(Uri address) =>
        address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort && address.UserInfo.Length == 0 &&
        (IsHost(address, "mega.co.nz") || IsHost(address, "mega.nz")) &&
        address.AbsolutePath.Length > 1 && address.Query.Length == 0 && address.Fragment.Length == 0;

    private static Uri ReadMegaContentAddress(object value)
    {
        if (value is not string text || !Uri.TryCreate(text, UriKind.Absolute, out var address) || !IsMegaContentServer(address))
            throw new InvalidDataException("MEGA did not provide a supported download server.");
        return address;
    }

    private async Task<HttpResponseMessage> OpenMegaContent(DownloadFile file, RangeHeaderValue range, CancellationToken token)
    {
        if (file.Size is not long size || size <= 0)
            throw new InvalidDataException("The MEGA transfer has no valid content address.");
        var requested = range?.Ranges.Single();
        long start = requested?.From ?? 0;
        long end = requested?.To ?? size - 1;
        if (start < 0 || end < start || end >= size)
            throw new InvalidDataException("The requested MEGA byte range is invalid.");

        if (file.MegaRaidServers != null)
            return OpenMegaRaidContent(file.MegaRaidServers, start, end, size, range != null);

        if (!IsMegaContentServer(file.Url))
            throw new InvalidDataException("The MEGA transfer has no valid content address.");
        string segment = start.ToString(CultureInfo.InvariantCulture) + "-" + end.ToString(CultureInfo.InvariantCulture);
        var address = new Uri(file.Url.AbsoluteUri.TrimEnd('/') + "/" + segment);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        var response = await SendForHeaders(request, token);
        response.Headers.ETag = null;
        if (response.StatusCode == HttpStatusCode.OK && range != null)
        {
            response.StatusCode = HttpStatusCode.PartialContent;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, size);
        }
        return response;
    }
}
