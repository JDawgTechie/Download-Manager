using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace DownloadManager;

internal sealed partial class Discovery
{
    internal const string Windfiles = "windfiles.com";
    private const string WikiFortio = "wikifortio.com";
    private static readonly Regex WindfilesId = new(@"\A[a-z0-9]{14}\z", RegexOptions.CultureInvariant);
    private static readonly Uri WindfilesOrigin = new("https://windfiles.com/");
    private static readonly Uri WikiFortioOrigin = new("https://wikifortio.com/");
    private static readonly Regex WikiFortioPath = Route(@"/(?<value>[0-9]{1,18})");
    private static readonly Regex WikiFortioName = new("""\bclass\s*=\s*["'][^"']*\bfilename\b[^"']*["'][^>]*>\s*File name:\s*<strong>(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WikiFortioSize = new("""<td>\s*Size:\s*</td>\s*<td>(?<value>[^<&]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WindName = new("""(?:File Name|文件名称)\s*</th>\s*<th\b(?<attrs>[^>]*)>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WindSize = new("""(?:File Size|文件大小)\s*</th>\s*<th\b[^>]*>\s*(?<value>[^<]+)""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex WindWait = new(@"\bcounterTime\s*=\s*(?<value>[0-9]+)", RegexOptions.CultureInvariant);
    private static readonly Regex WindSlowStep = new("""["'](?<value>/download/slow/[^"'<>\s]+)["']""", RegexOptions.CultureInvariant);
    private static readonly Regex WindSignOut = new("""\bhref\s*=\s*["'](?:https://windfiles\.com)?/user/logout/?["']""",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static string WindShareId(Uri source)
    {
        if (!IsPostVideoAddress(source, Windfiles)) return null;
        string path = source.AbsolutePath.TrimEnd('/');
        string id = path == "/share/pwd" ? HttpUtility.ParseQueryString(source.Query)["shareId"] :
            path.StartsWith("/share/", StringComparison.Ordinal) ? path.Substring(7) : null;
        return WindfilesId.IsMatch(id ?? "") ? id : null;
    }

    internal static bool IsWindShare(Uri source) => WindShareId(source) != null;

    private static bool IsWikiFortio(Uri source) => IsPostVideoAddress(source, WikiFortio) && WikiFortioPath.IsMatch(source.AbsolutePath);

    private static (Uri Action, Dictionary<string, string> Fields, string PasswordField) ReadWikiFortioPasswordForm(Uri page, string html, string id)
    {
        foreach (Match form in TakefileForms.Matches(html))
        {
            string body = form.Groups["body"].Value;
            string password = TakefileInputs.Matches(body).Cast<Match>().Select(input => input.Groups["attributes"].Value)
                .Where(attrs => string.Equals(ReadHtmlAttribute(attrs, "type"), "password", StringComparison.OrdinalIgnoreCase))
                .Select(attrs => ReadHtmlAttribute(attrs, "name")).FirstOrDefault(name => name is "password" or "pwd" or "pass");
            if (password == null) continue;
            var (action, fields) = ReadRegionalForm(WikiFortioOrigin, page, form.Value, (target, _) =>
                IsWikiFortio(target) && FilePageValue(WikiFortioPath, target.AbsolutePath) == id);
            if (action == null || fields.TryGetValue("fid", out string fid) && fid != id) continue;
            return (action, fields, password);
        }
        return default;
    }

    private async Task<CookieContainer> OpenWindfilesAccount(SavedAccount account, CancellationToken token)
    {
        var jar = SCookies(account, WindfilesOrigin, Windfiles);
        if (jar.Count == 0)
        {
            var (page, markup) = await ReadScopedMemberPage(WindfilesOrigin, new Uri(WindfilesOrigin, "user/login"), jar, token, siteName: Windfiles);
            var (action, fields) = ReadRegionalForm(WindfilesOrigin, page, markup, (target, form) => target.AbsolutePath.TrimEnd('/') == "/user/login" &&
                HasPublishedFormField(form, "email") && HasPublishedFormField(form, "password"));
            if (action == null) throw new IOException("Sign in to Windfiles in your browser and provide the saved session cookies.");
            fields["email"] = account.Name;
            fields["password"] = account.Secret();
            await ReadScopedMemberPage(WindfilesOrigin, action, jar, token, fields, Windfiles);
        }
        var (_, profile) = await ReadScopedMemberPage(WindfilesOrigin, new Uri(WindfilesOrigin, "user/my"), jar, token, siteName: Windfiles);
        if (!WindSignOut.IsMatch(profile)) throw new IOException("Windfiles did not confirm the saved account.");
        account.EngineStatus = ShareAccountStatus(profile);
        return jar;
    }

    private static (string Name, long? Size) WFormFileMetadata(string html, bool wind)
    {
        if (!wind)
        {
            string name = FilePageValue(WikiFortioName, html);
            if (name.Length == 0)
                name = TakefileInputs.Matches(html).Cast<Match>().Select(match => match.Groups["attributes"].Value)
                    .Where(attrs => ReadHtmlAttribute(attrs, "name") == "fileName")
                    .Select(attrs => WebUtility.HtmlDecode(ReadHtmlAttribute(attrs, "value")).Trim()).FirstOrDefault();
            return (name, ParseDataHuSize(FilePageValue(WikiFortioSize, html).Replace(',', '.')));
        }
        var field = WindName.Match(html);
        string text = WebUtility.HtmlDecode(field.Groups["value"].Value).Trim();
        if (text.Length > 0 && ReadHtmlAttribute(field.Groups["attrs"].Value, "class").Split(' ').Contains("encn"))
        {
            try
            {
                string shifted = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(text));
                if (shifted.Length > 0 && shifted.All(character => character >= 35))
                    text = new string(shifted.Select(character => (char)(character - 3)).ToArray());
            }
            catch (Exception error) when (error is FormatException or DecoderFallbackException) { }
        }
        return (text, ParseDataHuSize(FilePageValue(WindSize, html).Replace(',', '.')));
    }

    private async Task<Package> DiscoverWFormFile(Uri source, string destination, SavedAccount account, CancellationToken token)
    {
        bool wind = IsWindShare(source);
        if (!wind && !IsWikiFortio(source) || account != null && (!wind || account is not { Enabled: true, Provider: Windfiles }))
            return null;
        var origin = wind ? WindfilesOrigin : WikiFortioOrigin;
        string provider = wind ? Windfiles : WikiFortio;
        string path = wind ? "share/" + WindShareId(source) : FilePageValue(WikiFortioPath, source.AbsolutePath) + "/";
        var jar = account == null ? new CookieContainer() : await OpenWindfilesAccount(account, token);
        var (page, html) = await ReadScopedMemberPage(origin, new Uri(origin, path), jar, token, siteName: provider);
        if (!wind && (!IsWikiFortio(page) ||
            FilePageValue(WikiFortioPath, page.AbsolutePath) != FilePageValue(WikiFortioPath, source.AbsolutePath))) return null;
        var (name, size) = WFormFileMetadata(html, wind);
        if (string.IsNullOrWhiteSpace(name) && (!wind || !IsWindShare(page))) return null;
        var package = new Package { Source = new Uri(origin, path), Destination = destination, Account = account,
            Name = FileNames.Safe(string.IsNullOrWhiteSpace(name) ? WindShareId(source) : name) };
        AddEGalleryFile(package, package.Source, package.Name, size);
        var file = package.Files.Last();
        file.RequiresAccount = account != null;
        file.HasEstimatedSize = size.HasValue;
        file.HttpPolicy = new SavedHttpPolicy(true, true, 0, MaximumChunks: wind ? 0 : 2);
        file.FFilePage = new PublishedFilePage(provider, package.Source, account?.Name, null);
        return package;
    }

    private async Task<DownloadFile> ResolveQueuedWFormFile(DownloadFile file, Uri source, string destination, SavedAccount account,
        CancellationToken token)
    {
        if (file.HasSegmentedMedia || file.FileAccount?.Matches(account) == false ||
            file.RequiresAccount && account is not { Enabled: true, Provider: Windfiles } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(owner, account?.Name, StringComparison.OrdinalIgnoreCase)) return null;
        Func<Uri, bool> isItem = file.EngineHost == Windfiles ? IsWindShare : IsWikiFortio;
        var page = isItem(file.Url) ? file.Url : isItem(source) ? source : null;
        if (file.EngineHost != Windfiles)
        {
            var pages = ReadQueuedStreamPages(file, source, IsWikiFortio)
                .Concat(ReadQueuedDescriptorPages(file, IsWikiFortio)).Append(file.FFilePage?.Page)
                .Where(IsWikiFortio).GroupBy(address => FilePageValue(WikiFortioPath, address.AbsolutePath), StringComparer.Ordinal)
                .Take(2).ToArray();
            if (pages.Length != 1) return null;
            page = pages[0].First();
        }
        if (page == null) return null;
        var package = await DiscoverWFormFile(page, destination, account, token);
        var current = package?.Files.SingleOrDefault();
        if (current == null) return null;
        var properties = ReadQueuedProperties(file);
        if (IsWindShare(page) || IsWikiFortio(page))
        {
            string protectedPassword = file.FFilePage?.ProtectedPassword;
            if (IsWikiFortio(page) && file.FFilePage?.Page is { } stored && (!IsWikiFortio(stored) ||
                FilePageValue(WikiFortioPath, stored.AbsolutePath) != FilePageValue(WikiFortioPath, page.AbsolutePath))) return null;
            string legacy = Get(properties, "pass") ?? Get(ReadProviderJsonObject(file.EngineLink), "pass");
            if (string.IsNullOrEmpty(protectedPassword) && legacy is { Length: > 0 and <= 4096 } password)
                protectedPassword = SavedAccount.ProtectValue(password);
            current.FFilePage = current.FFilePage with { ProtectedPassword = protectedPassword };
            if (protectedPassword != null && IsWindShare(page) && current.Name == WindShareId(page)) current.Name = file.Name;
        }
        current.RelativeFolder = file.RelativeFolder;
        if (page == file.Url && !current.HasEstimatedSize && string.Equals(current.Name, file.Name, StringComparison.OrdinalIgnoreCase) &&
            RestoreIdentifiedQueuedFile(file, current, QueuedChecksum(file, properties)) is { } restored) return restored;
        return await ProbeQueuedFile(file, current,
            (item, range, cancel) => OpenWFormFile(item, account, range, cancel, allowPrompt: false), token,
            page != file.Url && IsPublishedFileDelivery(file.Url) ? file.Url : null);
    }

    private async Task<HttpResponseMessage> OpenWFormFile(DownloadFile file, SavedAccount account, Action<HttpRequestMessage, Uri> range,
        CancellationToken token, bool allowPrompt = true)
    {
        bool wind = IsWindShare(file.Url);
        string provider = wind ? Windfiles : WikiFortio;
        var origin = wind ? WindfilesOrigin : WikiFortioOrigin;
        if (file.RequiresAccount && (account is not { Enabled: true, Provider: Windfiles } ||
            file.FFilePage?.AccountName is { } owner && !string.Equals(account.Name, owner, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the saved Windfiles account.");
        var jar = file.RequiresAccount ? await OpenWindfilesAccount(account, token) : new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, file.Url, jar, token, siteName: provider);
        var saved = file.FFilePage;
        string entered = null;
        Uri action;
        Dictionary<string, string> fields;
        if (wind)
        {
            var (passwordPage, passwordFields) = ReadRegionalForm(origin, page, html, (target, _) =>
                target.AbsolutePath.TrimEnd('/') == "/share/pwd" && WindShareId(target) == WindShareId(file.Url));
            if (passwordPage != null)
            {
                entered = SavedAccount.ReadProtectedValue(saved?.ProtectedPassword);
                if (entered.Length == 0 && allowPrompt && RequestPastePassword != null)
                    entered = await RequestPastePassword(provider, token);
                if (string.IsNullOrEmpty(entered)) throw new IOException("The Windfiles share needs a password.");
                passwordFields["pwd"] = entered;
                (page, html) = await ReadScopedMemberPage(origin, passwordPage, jar, token, passwordFields, provider);
                if (ReadRegionalForm(origin, page, html, (target, _) => target.AbsolutePath.TrimEnd('/') == "/share/pwd").Address != null)
                {
                    if (saved != null) file.FFilePage = saved with { ProtectedPassword = null };
                    throw new IOException("Windfiles rejected the share password.");
                }
            }
            var (name, _) = WFormFileMetadata(html, true);
            if (!string.IsNullOrWhiteSpace(name) && file.Name != WindShareId(file.Url) && FileNames.Safe(name) != file.Name)
                throw new IOException("Windfiles did not return the matching file.");
            var wait = WindWait.Match(html);
            if (wait.Success)
            {
                if (!int.TryParse(wait.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds > 180)
                    throw new IOException("Windfiles requested a longer wait. Try the download again later.");
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
            var slow = ReadMediaLink(page, FilePageValue(WindSlowStep, html));
            if (IsTakefileOrigin(origin, slow) && slow.AbsolutePath.StartsWith("/download/slow/", StringComparison.Ordinal))
                (page, html) = await ReadScopedMemberPage(origin, slow, jar, token, siteName: provider);
            (action, fields) = ReadRegionalForm(origin, page, html, (target, _) => target.AbsolutePath.TrimEnd('/') == "/download/jump");
            if (action == null) throw new IOException("Windfiles did not publish a ready download form.");
        }
        else
        {
            string id = FilePageValue(WikiFortioPath, file.Url.AbsolutePath);
            var (name, _) = WFormFileMetadata(html, false);
            if (!IsWikiFortio(page) || FilePageValue(WikiFortioPath, page.AbsolutePath) != id ||
                string.IsNullOrWhiteSpace(name) || FileNames.Safe(name) != file.Name)
                throw new IOException("WikiFortio did not return the matching file.");
            var passwordForm = ReadWikiFortioPasswordForm(page, html, id);
            if (passwordForm.Action != null)
            {
                entered = SavedAccount.ReadProtectedValue(saved?.ProtectedPassword);
                if (entered.Length == 0 && allowPrompt && RequestPastePassword != null)
                    entered = await RequestPastePassword(provider, token);
                if (string.IsNullOrEmpty(entered)) throw new IOException("The WikiFortio file needs a password.");
                passwordForm.Fields[passwordForm.PasswordField] = entered;
                if (!passwordForm.Fields.TryGetValue("act", out string operation) || operation == "download")
                {
                    action = passwordForm.Action;
                    fields = passwordForm.Fields;
                    if (!fields.ContainsKey("act")) fields["act"] = "download";
                    if (!fields.ContainsKey("fid")) fields["fid"] = id;
                    if (!fields.ContainsKey("fileName")) fields["fileName"] = name;
                }
                else
                {
                    (page, html) = await ReadScopedMemberPage(origin, passwordForm.Action, jar, token, passwordForm.Fields, provider,
                        request => request.Headers.Referrer = file.Url);
                    if (!IsWikiFortio(page) || FilePageValue(WikiFortioPath, page.AbsolutePath) != id ||
                        ReadWikiFortioPasswordForm(page, html, id).Action != null ||
                        !string.Equals(FileNames.Safe(WFormFileMetadata(html, false).Name ?? ""), file.Name, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("WikiFortio did not unlock the selected file.");
                    action = page;
                    fields = new Dictionary<string, string> { ["act"] = "download", ["fid"] = id, ["fileName"] = name };
                }
            }
            else
            {
                if (html.IndexOf("Enter password", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new IOException("WikiFortio did not publish a supported password form.");
                action = page;
                fields = new Dictionary<string, string> { ["act"] = "download", ["fid"] = id, ["fileName"] = name };
            }
        }
        var response = await SendWDownloadForm(file, action, page, fields, jar, range, token);
        if (response.IsSuccessStatusCode && entered != null && saved != null)
            file.FFilePage = saved with { ProtectedPassword = SavedAccount.ProtectValue(entered) };
        return response;
    }

    private async Task<HttpResponseMessage> SendWDownloadForm(DownloadFile file, Uri action, Uri page,
        Dictionary<string, string> fields, CookieContainer jar, Action<HttpRequestMessage, Uri> range, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
        string cookie = jar.GetCookieHeader(action);
        if (cookie.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.Referrer = page;
        range?.Invoke(request, action);
        var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is 301 or 302 or 303)
        {
            using var redirect = response;
            var next = ReadMediaLink(action, redirect.Headers.Location?.OriginalString);
            if (!IsPublishedFileDelivery(next)) throw new IOException("The file service did not authorize a download.");
            response = await OpenKFileDelivery(file, next, range, token, new Uri(page.GetLeftPart(UriPartial.Authority)));
        }
        if (response.IsSuccessStatusCode && IsUnexpectedHtml(response, file))
        {
            using (response) throw new IOException("The file service returned a page instead of the downloaded file.");
        }
        return response;
    }
}
