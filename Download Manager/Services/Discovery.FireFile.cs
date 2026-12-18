using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string FireFile = "firefile.cc";
    private static readonly Uri FireFileOrigin = new("https://firefile.cc/");
    private static readonly Regex FireFilePath = new(@"\A/drive/s/(?<id>[a-z0-9]{1,160})(?:!(?<key>[a-z0-9]{16}|[a-z0-9]{24}|[a-z0-9]{32}))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex FireFileEntry = new(@"\A[a-zA-Z0-9_-]{1,256}\z", RegexOptions.CultureInvariant);

    private async Task<Dictionary<string, object>> ReadFireFile(string route, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(FireFileOrigin, route));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await SendForHeaders(request, token);
        if (!response.IsSuccessStatusCode) return null;
        string json = (await ReadText(response.Content, token)).TrimStart();
        return json.StartsWith("{", StringComparison.Ordinal) ? Parse(json) : null;
    }

    private async Task<Package> DiscoverFireFile(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, FireFile) || !FireFilePath.IsMatch(source.AbsolutePath)) return null;
        var path = FireFilePath.Match(source.AbsolutePath);
        string id = path.Groups["id"].Value;
        string key = path.Groups["key"].Value;
        if (key.Length == 0) return null;
        var metadata = await ReadFireFile("secure/drive/shareable-links/" + id + "?withEntries=true", token);
        var link = Map(metadata, "link");
        var item = Map(link, "entry");
        string linkId = Get(link, "id"), hash = Get(item, "hash"), encodedName = Get(item, "name");
        if (hash == null || !FireFileEntry.IsMatch(hash) || linkId == null || !FireFileEntry.IsMatch(linkId) ||
            Number(item, "file_size") is not long size || size > long.MaxValue / 2 || string.IsNullOrEmpty(encodedName) ||
            encodedName.Length > 16384) return null;
        string filename = ReadFireFileName(encodedName, key);
        Uri share = new(FireFileOrigin, "drive/s/" + id);
        var package = new Package { Source = share, Destination = destination, Name = filename };
        AddEGalleryFile(package, share, filename, size);
        var file = package.Files[0];
        file.FireFile = new FireFileDownload(linkId, hash, SavedAccount.ProtectValue(key));
        file.HttpPolicy = new SavedHttpPolicy(true, false, 250, MaximumActiveFiles: 10, MaximumChunks: 1);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedFireFile(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        Match ReadLink(Uri uri) => IsPostVideoAddress(uri, FireFile) ? FireFilePath.Match(uri.AbsolutePath) : Match.Empty;
        if (saved.RequiresAccount) return null;
        var descriptor = ReadProviderJsonObject(saved.EngineLink);
        var properties = Map(descriptor, "properties");
        var retained = ReadQueuedStreamPages(saved, source, uri => ReadLink(uri).Success)
            .Concat(ReadQueuedDescriptorPages(saved, uri => ReadLink(uri).Success))
            .Append(DirectHttpAddress(Get(descriptor, "URL") ?? Get(descriptor, "url")))
            .Append(DirectHttpAddress(Get(properties, "mainlink") ?? Get(descriptor, "mainlink")))
            .Select(ReadLink).Where(match => match.Success).ToArray();
        var ids = retained.Select(item => item.Groups["id"].Value)
            .Append(Get(properties, "hash")).Append(Get(descriptor, "hash"))
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length != 1) return null;
        var keys = retained.Select(item => item.Groups["key"].Value).Where(key => key.Length > 0)
            .Append(SavedAccount.ReadProtectedValue(saved.FireFile?.ProtectedKey))
            .Where(key => !string.IsNullOrEmpty(key)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (keys.Length != 1 || !FireFilePath.IsMatch("/drive/s/" + ids[0] + "!" + keys[0])) return null;
        var address = new Uri(FireFileOrigin, "drive/s/" + ids[0] + "!" + keys[0]);
        var current = (await DiscoverFireFile(address, destination, token))?.Files.SingleOrDefault();
        if (current == null || !string.Equals(saved.Name, current.Name, StringComparison.OrdinalIgnoreCase) ||
            saved.FireFile is { } previous && (current.FireFile.Link != previous.Link || current.FireFile.Hash != previous.Hash))
            return null;
        current.RelativeFolder = saved.RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, current, ReadQueuedChecksum(saved));
    }

    private static string ReadFireFileName(string ciphertext, string key)
    {
        byte[] data = DecodeBundleBase64(ciphertext);
        if (data.Length < 32 || (data.Length & 15) != 0) throw new InvalidDataException("The Firefile metadata is invalid.");
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.Zeros;
        aes.Key = Encoding.ASCII.GetBytes(key);
        aes.IV = data.Take(16).ToArray();
        using var decryptor = aes.CreateDecryptor();
        byte[] plain = decryptor.TransformFinalBlock(data, 16, data.Length - 16);
        string name = new UTF8Encoding(false, true).GetString(plain).TrimEnd('\0').Trim();
        if (name.Length == 0) throw new InvalidDataException("The Firefile share key could not read the filename.");
        return FileNames.Safe(name);
    }

    private async Task<HttpResponseMessage> OpenFireFile(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selected = file.FireFile;
        if (selected == null || !FireFileEntry.IsMatch(selected.Link ?? "") || !FireFileEntry.IsMatch(selected.Hash ?? ""))
            throw new InvalidDataException("The saved Firefile identity is invalid.");
        var data = await ReadFireFile("secure/uploads/downloadChunk?hashes=" + Uri.EscapeDataString(selected.Hash) +
            "&shareable_link=" + Uri.EscapeDataString(selected.Link), token);
        if (!Uri.TryCreate(Get(data, "url"), UriKind.Absolute, out var address) || !IsPublishedFileDelivery(address))
            throw new IOException("Firefile did not return a downloadable share.");
        var response = await GetFollowing(address, token, (request, target) =>
        {
            if (!IsPublishedFileDelivery(target)) throw new InvalidDataException("Firefile redirected outside its download service.");
            range(request, target);
        });
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
        {
            using (response) throw new IOException("Firefile returned a page instead of the encrypted file.");
        }
        return response;
    }
}
