using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Mocha = "mocha.my";
    private static readonly Uri MochaOrigin = new("https://mocha.my/");
    private static readonly Uri MochaApi = new("https://api.mocha.my/api/shares/");
    private static readonly Regex MochaRoute = new(
        @"\A/(?:share|dl)/(?<share>[a-z0-9_-]{1,160})(?:/(?<file>[a-f0-9-]{36}))?/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex MochaFolderId = new(@"\A[a-f0-9-]{36}\z", RegexOptions.IgnoreCase);

    private static Match MochaSelection(Uri address) =>
        IsPostVideoAddress(address, Mocha) ? MochaRoute.Match(address.AbsolutePath) : null;

    private async Task<Dictionary<string, object>> RequestMocha(string route, CancellationToken token, object values = null)
    {
        using var request = new HttpRequestMessage(values == null ? HttpMethod.Get : HttpMethod.Post, new Uri(MochaApi, route));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Referrer = MochaOrigin;
        if (values != null)
            request.Content = new StringContent(new JavaScriptSerializer().Serialize(values), Encoding.UTF8, "application/json");
        using var response = await SendForHeaders(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FileNotFoundException("Mocha removed this share.");
        if ((int)response.StatusCode == 429) throw new IOException("Mocha is limiting requests. Try again later.");
        if (!response.IsSuccessStatusCode) return null;
        return Parse(await ReadText(response.Content, token));
    }

    private async Task<(string Access, string Password)> MochaShareAccess(string share, Dictionary<string, object> details,
        string password, CancellationToken token, bool allowPrompt = true)
    {
        if (!ArdFlag(details, "passwordProtected")) return default;
        if (password == null && allowPrompt && RequestAllsyncPassword != null) password = await RequestAllsyncPassword(Mocha, token);
        if (string.IsNullOrEmpty(password)) throw new IOException("Enter the password for this Mocha share.");
        string access = Get(await RequestMocha(share + "/verify-password", token, new { password }), "accessToken");
        if (string.IsNullOrEmpty(access)) throw new IOException("Mocha did not accept the share password.");
        return (access, password);
    }

    private async Task<DownloadFile> ResolveQueuedMocha(DownloadFile saved, Uri source, string destination, CancellationToken token)
    {
        if (saved.RequiresAccount || saved.Size is not > 0 || saved.HasEstimatedSize) return null;
        var page = MochaSelection(saved.Url) is { Success: true } ? saved.Url :
            MochaSelection(source) is { Success: true } ? source : null;
        if (page == null) return null;
        var package = await DiscoverMocha(page, destination, token, SavedAccount.ReadProtectedValue(saved.ProtectedMochaPassword),
            allowPrompt: false);
        var matches = package?.Files.Where(file => file.Size == saved.Size &&
            string.Equals(file.Name, saved.Name, StringComparison.OrdinalIgnoreCase) &&
            (saved.RelativeFolder == null || package.Files.Count == 1 || file.RelativeFolder == saved.RelativeFolder))
            .Take(2).ToArray();
        if (matches?.Length != 1) return null;
        matches[0].RelativeFolder = saved.RelativeFolder ?? matches[0].RelativeFolder;
        return RestoreIdentifiedQueuedFile(saved, matches[0], ReadQueuedChecksum(saved));
    }

    private async Task<Package> DiscoverMocha(Uri source, string destination, CancellationToken token, string storedPassword = null,
        bool allowPrompt = true)
    {
        if (MochaSelection(source) is not { Success: true } selection) return null;
        string share = selection.Groups["share"].Value;
        string selected = selection.Groups["file"].Value;
        var details = Map(await RequestMocha(share, token), "share");
        if (!ArdFlag(details, "isActive")) throw new FileNotFoundException("Mocha removed this share.");
        var (access, password) = await MochaShareAccess(share, details, storedPassword, token, allowPrompt);
        bool folder = ArdFlag(details, "isFolder");
        string name = Get(details, folder ? "folderName" : "originalName");
        var package = new Package { Source = source, Destination = destination, Name = FileNames.Safe(name ?? share) };
        string protectedPassword = password == null ? null : SavedAccount.ProtectValue(password);
        if (folder)
        {
            string query = access == null ? "" : "?accessToken=" + Uri.EscapeDataString(access);
            var data = await RequestMocha(share + "/folder" + query, token);
            foreach (var item in ArdObjects(data, "entries"))
            {
                string id = Get(item, "id");
                string fileName = Get(item, "fileName");
                if (string.IsNullOrEmpty(id) || !MochaFolderId.IsMatch(id) || string.IsNullOrWhiteSpace(fileName) ||
                    selected.Length > 0 && !selected.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
                string[] path = (Get(item, "path") ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
                string relative = selected.Length > 0 || path.Length < 2 ? null :
                    Path.Combine(path.Take(path.Length - 1).Select(FileNames.Safe).ToArray());
                AddMochaFile(package, share + "/" + id, fileName, Number(item, "fileSize"), relative, protectedPassword);
            }
        }
        else if (selected.Length == 0)
            AddMochaFile(package, share, name ?? share, Number(details, "fileSize"), null, protectedPassword);
        return package.Files.Count > 0 ? package : null;
    }

    private static void AddMochaFile(Package package, string path, string name, long? size, string relative, string password)
    {
        AddEGalleryFile(package, new Uri(MochaOrigin, "dl/" + path), name, size);
        var file = package.Files.Last();
        file.RelativeFolder = relative;
        file.ProtectedMochaPassword = password;
        file.HttpPolicy = new SavedHttpPolicy(true, false, 0, MaximumActiveFiles: 20);
    }

    private static bool IsMochaDelivery(Uri address, string share, string file)
    {
        if (!IsPublishedFileDelivery(address) || address.Host != MochaApi.Host) return false;
        string path = MochaApi.AbsolutePath + share + (file.Length == 0 ? "/download" : "/folder/download");
        if (!address.AbsolutePath.Equals(path, StringComparison.Ordinal)) return false;
        var parameters = System.Web.HttpUtility.ParseQueryString(address.Query);
        return !string.IsNullOrWhiteSpace(parameters["ticket"]) && (file.Length == 0 || parameters["fileId"] == file);
    }

    private async Task<HttpResponseMessage> OpenMocha(DownloadFile file, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        var selection = MochaSelection(file.Url);
        string share = selection.Groups["share"].Value;
        string id = selection.Groups["file"].Value;
        var details = Map(await RequestMocha(share, token), "share");
        if (!ArdFlag(details, "isActive")) throw new FileNotFoundException("Mocha removed this share.");
        var (access, _) = await MochaShareAccess(share, details, SavedAccount.ReadProtectedValue(file.ProtectedMochaPassword), token);
        var page = new Uri(MochaOrigin, "share/" + share);
        if (RequestBrowserLink == null) throw new IOException("Open the Mocha share in your browser to obtain its download link.");
        var browser = await RequestBrowserLink(page, token);
        if (!IsMochaDelivery(browser.Address, share, id))
            throw new IOException("Mocha did not return a download ticket for this file.");
        var delivery = browser.Address;
        if (access != null)
        {
            var builder = new UriBuilder(delivery);
            var parameters = System.Web.HttpUtility.ParseQueryString(builder.Query);
            parameters["accessToken"] = access;
            builder.Query = parameters.ToString();
            delivery = builder.Uri;
        }
        return await OpenKFileDelivery(file, delivery, range, token, page);
    }
}
