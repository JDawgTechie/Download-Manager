using System.Collections;
using System.IO;
using System.Text;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private const string CookieOctet = @"[\x21\x23-\x2B\x2D-\x3A\x3C-\x5B\x5D-\x7E]";
    private const string CookiePair = @"[!#$%&'*+.^_\x60|~0-9A-Za-z-]+=(?:""" + CookieOctet + @"*""|" + CookieOctet + "*)";
    private static readonly Regex SavedCookiePairs = new(@"\A" + CookiePair + "(?:; *" + CookiePair + @")*\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex HttpToken68 = new(@"\A[A-Za-z0-9._~+/\-]+=*\z", RegexOptions.CultureInvariant);

    private static bool HasSavedHttpCredentials(Dictionary<string, string> headers) =>
        headers.ContainsKey("Cookie") || headers.ContainsKey("Authorization");

    private static bool TryReadSavedHttpHeaders(Dictionary<string, object> descriptor, Dictionary<string, object> properties,
        bool useAutoReferer, out Dictionary<string, string> headers)
    {
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (properties?.TryGetValue("customHeader", out var raw) == true)
        {
            if (raw is not IList entries || entries.Count > 16) return false;
            foreach (object item in entries)
            {
                if (item is not IList { Count: 2 } entry || entry[0] is not string name || entry[1] is not string value ||
                    !IsSupportedSavedHttpHeader(name, value, allowCredentials: true))
                    return false;
                headers[name] = value;
            }
        }

        if (properties?.TryGetValue("COOKIES", out var cookies) == true)
        {
            if (cookies is not string cookieHeader || !IsSupportedSavedHttpHeader("Cookie", cookieHeader, allowCredentials: true) ||
                headers.TryGetValue("Cookie", out var existing) && existing != cookieHeader)
                return false;
            headers["Cookie"] = cookieHeader;
        }

        string referer = new[] { Get(properties, "lastRefURL"), Get(properties, "Referer"), Get(properties, "referer"),
            Get(properties, "refURL"), Get(descriptor, "referrerUrl"), useAutoReferer ? Get(properties, "autoReferer") : null }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (referer == null) return true;
        if (!IsSupportedSavedHttpHeader("Referer", referer)) return false;
        headers["Referer"] = referer;
        return true;
    }

    private static bool IsSupportedSavedHttpHeader(string name, string value, bool allowCredentials = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(c => c < ' ' || c > '~'))
            return false;

        switch (name.ToUpperInvariant())
        {
            case "USER-AGENT" or "ACCEPT" or "ACCEPT-LANGUAGE" or "CACHE-CONTROL" or "PRAGMA":
                return true;
            case "COOKIE":
                return allowCredentials && SavedCookiePairs.IsMatch(value);
            case "AUTHORIZATION":
                return allowCredentials && AuthenticationHeaderValue.TryParse(value, out var authorization) &&
                    !string.IsNullOrEmpty(authorization.Parameter) && HttpToken68.IsMatch(authorization.Parameter) &&
                    (authorization.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) ||
                     authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase));
            case "REFERER" or "ORIGIN":
                return Uri.TryCreate(value, UriKind.Absolute, out var address) && IsWeb(address) &&
                    address.UserInfo.Length == 0 && address.Fragment.Length == 0 &&
                    (!name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                     address.AbsolutePath == "/" && address.Query.Length == 0);
            default:
                return false;
        }
    }

    private static readonly Regex FormField = new(@"\A(?:[a-zA-Z0-9._~*+!\-]|%[0-9a-fA-F]{2})*\z",
        RegexOptions.CultureInvariant);

    private static bool IsSavedHttpForm(string value)
    {
        if (value.Length > 65536) return false;
        if (value.Length == 0) return true;
        foreach (string field in value.Split('&'))
        {
            int separator = field.IndexOf('=');
            if (separator < 1 || !FormField.IsMatch(field.Substring(0, separator)) ||
                !FormField.IsMatch(field.Substring(separator + 1)))
                return false;
        }
        return true;
    }

    private static string ProtectSavedHttpRequest(Uri address, Dictionary<string, string> headers, string form) =>
        SavedAccount.ProtectValue(new JavaScriptSerializer().Serialize(new
        {
            origin = address.GetLeftPart(UriPartial.Authority),
            target = form == null ? null : address.AbsoluteUri,
            headers,
            form
        }));

    private static (Dictionary<string, string> Headers, string Form) ReadSavedHttpRequest(DownloadFile file)
    {
        if (file.ProtectedHttpHeaders == null)
        {
            if (file.HttpPolicy?.UsePost == true)
                throw new InvalidDataException("The protected form for this download is missing.");
            return (file.SavedHttpHeaders, null);
        }
        try
        {
            var saved = Parse(SavedAccount.ReadProtectedValue(file.ProtectedHttpHeaders));
            if (Get(saved, "origin") != file.Url.GetLeftPart(UriPartial.Authority) || Map(saved, "headers") is not { } pairs)
                throw new InvalidDataException("The saved download credentials belong to a different address.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in pairs)
            {
                if (pair.Value is not string value || !IsSupportedSavedHttpHeader(pair.Key, value, allowCredentials: true))
                    throw new InvalidDataException("The saved download credentials contain an invalid header.");
                headers[pair.Key] = value;
            }
            string form = saved.TryGetValue("form", out var data) ? data as string : null;
            if (file.HttpPolicy?.UsePost == true)
            {
                if (form == null || !IsSavedHttpForm(form) || Get(saved, "target") != file.Url.AbsoluteUri)
                    throw new InvalidDataException("The saved form does not match this download address.");
            }
            else if (form != null)
                throw new InvalidDataException("The saved form requires a POST download.");
            return (headers, form);
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Windows could not read the credentials for this saved download.");
        }
    }

    private async Task<HttpResponseMessage> OpenSavedHttpForm(Uri address, Dictionary<string, string> headers, string form,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes(form))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        request.Headers.ConnectionClose = true;
        ApplySavedHttpHeaders(request, address, address, headers, allowCredentials: true);
        var response = await SendForHeaders(request, token);
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;

        using (response)
        {
            if ((int)response.StatusCode is 307 or 308)
                throw new InvalidDataException("The server requested that the download form be submitted again at another address.");
            if (response.Headers.Location == null)
                throw new InvalidDataException("The server redirected the download without a file address.");
            var target = new Uri(address, response.Headers.Location);
            return await GetFollowing(target, token, (redirect, uri) =>
                ApplySavedHttpHeaders(redirect, uri, address, headers, allowCredentials: true));
        }
    }

    private static void ApplySavedHttpHeaders(HttpRequestMessage request, Uri address, Uri original,
        Dictionary<string, string> headers, bool allowCredentials)
    {
        if (address.UserInfo.Length != 0 || address.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("The saved attachment redirected to an insecure address.");
        if (address.Host != original.Host || address.Port != original.Port) return;

        foreach (var entry in headers)
        {
            if (!IsSupportedSavedHttpHeader(entry.Key, entry.Value, allowCredentials) ||
                !request.Headers.TryAddWithoutValidation(entry.Key, entry.Value))
                throw new InvalidDataException("The saved attachment contains an unsupported request header.");
        }
    }
}
