using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string Oii = "oii.io";
    private static readonly Regex OiiAlias = new(@"\A/[a-z0-9]{2,100}/?\z", RegexOptions.IgnoreCase);
    private static readonly Regex OiiCountdown = new("""\bid\s*=\s*["']timer["'][^>]*>\s*(?<value>[0-9]{1,3})""", RegexOptions.IgnoreCase);

    private async Task<IReadOnlyList<Package>> DiscoverOii(Uri source, string destination, CancellationToken token)
    {
        if (!IsPostVideoAddress(source, Oii) || !OiiAlias.IsMatch(source.AbsolutePath)) return null;
        var (page, moved, html) = await ReadPublishedRelay(source, Oii, token);
        if (moved != null) return await DiscoverBundleTargets(new[] { moved }, destination, token);
        if (html == null) return null;
        Uri target = null;
        if (!ShareChallenge.IsMatch(html))
        {
            target = ReadLiteralRedirect(page, html);
            if (target == null)
                target = await ResolveOiiForm(page, token);
        }
        if (target == null && RequestBrowserLink != null)
        {
            var (selected, _) = await RequestBrowserLink(page, token);
            if (IsPublishedFileDelivery(selected)) target = selected;
        }
        if (target == null || IsPostVideoAddress(target, Oii)) return null;
        return await DiscoverBundleTargets(new[] { target }, destination, token);
    }

    private async Task<Uri> ResolveOiiForm(Uri address, CancellationToken token)
    {
        var origin = new Uri(address.GetLeftPart(UriPartial.Authority));
        var jar = new CookieContainer();
        var (page, html) = await ReadScopedMemberPage(origin, address, jar, token, siteName: Oii);
        var (action, fields) = ReadRegionalForm(origin, page, html, (endpoint, content) =>
            endpoint.AbsolutePath.StartsWith("/links/go", StringComparison.OrdinalIgnoreCase) &&
            content.IndexOf("ad_form_data", StringComparison.OrdinalIgnoreCase) >= 0);
        if (action == null || !fields.ContainsKey("ad_form_data")) return null;
        if (!int.TryParse(FilePageValue(OiiCountdown, html), out int delay)) delay = 15;
        if (delay > 120) return null;
        if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), token);
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Referrer = page;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
        string session = jar.GetCookieHeader(action);
        if (session.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", session);
        if (jar.GetCookies(action)["csrfToken"] is { Value.Length: > 0 } csrf)
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf.Value);
        using var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode == 429) throw new IOException("oii.io is limiting requests. Try again later.");
        if ((int)response.StatusCode is 301 or 302 or 303 && response.Headers.Location != null)
            return ReadMediaLink(page, response.Headers.Location.OriginalString);
        if (!response.IsSuccessStatusCode) return null;
        string body = await ReadText(response.Content, token);
        return ReadMediaLink(page, Get(ReadProviderJsonObject(body), "url"));
    }
}
