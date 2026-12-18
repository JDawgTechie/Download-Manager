using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static readonly Uri DropMbOrigin = new("https://dropmb.com/");
    private static readonly Uri DropdenOrigin = new("https://dropden.com/");
    private static readonly Uri DropmeafileOrigin = new("https://support2.lsdsoftware.com/dropmeafile/");
    private static readonly Regex DropCollectionId = new(@"\A[A-Za-z0-9]{1,128}\z", RegexOptions.CultureInvariant);

    private async Task<Package> DiscoverDropCollection(Uri source, string destination, CancellationToken token,
        bool allowPrompt = true, string password = null)
    {
        if (source == null || !IsWeb(source) || !source.IsDefaultPort || source.UserInfo.Length != 0) return null;
        string host = source.Host.StartsWith("www.", StringComparison.Ordinal) ? source.Host.Substring(4) : source.Host;
        string path = source.AbsolutePath.Trim('/');
        string fragment = source.Fragment.TrimStart('#');
        bool dropden = host == "dropden.com" && Regex.IsMatch(path, @"\A[a-z0-9]{10,128}\z");
        bool dropmb = host == "dropmb.com" && path.StartsWith("share/", StringComparison.Ordinal) && DropCollectionId.IsMatch(path.Substring(6));
        bool dropmeafile = host == "dropmeafile.com" && path.Length == 0 && DropCollectionId.IsMatch(fragment);
        if (!dropden && !dropmb && !dropmeafile) return null;

        string id = dropmb ? path.Substring(6) : dropmeafile ? fragment : path;
        var listing = dropmb ? new Uri(DropMbOrigin, "api/shares/" + id) :
            dropden ? new Uri(DropdenOrigin, id + ".json") : new Uri(DropmeafileOrigin, id);
        var cookies = new CookieContainer();
        if (dropmb)
        {
            if (!await AuthorizeDropMb(listing, cookies, password, token))
            {
                if (!allowPrompt) return null;
                password = await ReadDropCollectionPassword(id, token);
                if (!await AuthorizeDropMb(listing, cookies, password, token))
                    throw new IOException("DropMB did not accept the share password.");
            }
        }
        using var initial = await RequestDropCollection(listing, cookies, null, token);
        if (dropden && initial.StatusCode == HttpStatusCode.Unauthorized && password == null)
        {
            if (!allowPrompt) return null;
            password = await ReadDropCollectionPassword(id, token);
        }
        using var authorized = dropden && password != null ? await RequestDropCollection(listing, cookies, password, token) : null;
        var response = authorized ?? initial;
        if (!response.IsSuccessStatusCode) throw new IOException($"{host} returned HTTP {(int)response.StatusCode}.");
        var content = Parse(await ReadText(response.Content, token));
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(Get(content, "name") ?? id) };
        var seen = new HashSet<Uri>();
        foreach (var item in ArdObjects(content, dropden ? "items" : "files"))
        {
            string fileId = Get(item, "id");
            string name = Get(dropden ? Map(item, "metadata") : item, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            Uri address;
            if (dropden)
            {
                if (!Uri.TryCreate(listing, Get(item, "url"), out address) || address == listing || !IsDebridPublicLink(address)) continue;
            }
            else
            {
                if (!DropCollectionId.IsMatch(fileId ?? "")) continue;
                address = new Uri(listing.AbsoluteUri + (dropmb ? "/files/" : "/") + fileId);
            }
            if (!seen.Add(address)) continue;
            name = FileNames.Safe(name);
            package.Files.Add(new DownloadFile
            {
                Url = address, Name = name, Category = FileNames.Category(name),
                Size = (Number(item, "size") ?? Number(Map(item, "metadata"), "size")) is >= 0 and long bytes ? bytes : null,
                DropMbShare = dropmb ? id : null,
                ProtectedDropMbPassword = dropmb && password != null ? SavedAccount.ProtectValue(password) : null,
                HttpPolicy = dropmb ? new SavedHttpPolicy(Resume: true, Parallel: false, RequestIntervalMilliseconds: 0) : null
            });
        }
        return package.Files.Count == 0 ? null : package;
    }

    private async Task<DownloadFile> ResolveQueuedDropCollection(DownloadFile saved, Uri source, string destination,
        CancellationToken token)
    {
        if (source == null || saved.Url == null || saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize)
            return null;
        string password = SavedAccount.ReadProtectedValue(saved.ProtectedDropMbPassword) ??
            Get(ReadQueuedProperties(saved), "pass");
        var package = await DiscoverDropCollection(source, destination, token, allowPrompt: false, password: password);
        var entries = package?.Files.Where(current =>
            string.Equals(current.Url.GetLeftPart(UriPartial.Path), saved.Url.GetLeftPart(UriPartial.Path), StringComparison.Ordinal) &&
            string.Equals(current.Name, saved.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return entries?.Length == 1 ? RestoreIdentifiedQueuedFile(saved, entries[0], ReadQueuedChecksum(saved)) : null;
    }

    private async Task<string> ReadDropCollectionPassword(string id, CancellationToken token)
    {
        string password = RequestDaddyPassword == null ? null : await RequestDaddyPassword(id, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(password) || password.Contains('\r') || password.Contains('\n'))
            throw new IOException("This share requires its password.");
        return password;
    }

    private async Task<bool> AuthorizeDropMb(Uri listing, CookieContainer cookies, string password, CancellationToken token)
    {
        string json = password == null ? "{}" : new JavaScriptSerializer().Serialize(new { password });
        using var request = new HttpRequestMessage(HttpMethod.Post, listing.AbsoluteUri + "/token")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return false;
        if (!response.IsSuccessStatusCode) throw new IOException($"DropMB returned HTTP {(int)response.StatusCode}.");
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values) cookies.SetCookies(request.RequestUri, value);
        return true;
    }

    private async Task<HttpResponseMessage> RequestDropCollection(Uri address, CookieContainer cookies, string password, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        string cookie = cookies.GetCookieHeader(address);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (password != null) request.Headers.TryAddWithoutValidation("X-Download-Pass", password);
        return await SendForHeaders(request, token);
    }

    private async Task<HttpResponseMessage> OpenDropMb(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        if (!DropCollectionId.IsMatch(file.DropMbShare)) throw new InvalidDataException("The saved DropMB share is invalid.");
        var listing = new Uri(DropMbOrigin, "api/shares/" + file.DropMbShare);
        string prefix = listing.AbsoluteUri + "/files/";
        if (!file.Url.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal) || !DropCollectionId.IsMatch(file.Url.AbsoluteUri.Substring(prefix.Length)))
            throw new InvalidDataException("The saved DropMB file is invalid.");
        var cookies = new CookieContainer();
        string password = file.ProtectedDropMbPassword == null ? null : SavedAccount.ReadProtectedValue(file.ProtectedDropMbPassword);
        if (!await AuthorizeDropMb(listing, cookies, password, token)) throw new IOException("DropMB denied access to the share.");
        var response = await GetFollowing(file.Url, token, (request, target) =>
        {
            if (!IsDebridPublicLink(target)) throw new InvalidDataException("The DropMB file address is invalid.");
            if (target == file.Url)
            {
                string cookie = cookies.GetCookieHeader(target);
                if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            range(request, target);
        });
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("DropMB returned a page instead of the saved file.");
        }
        return RequireSavedDeliverySize(response, file, "DropMB");
    }
}
