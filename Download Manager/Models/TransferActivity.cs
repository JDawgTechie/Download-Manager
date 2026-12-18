using System.Net;
using System.Net.Http;

namespace DownloadManager;

internal sealed class TransferActivity
{
    private const int MaximumEntries = 160;
    private readonly Queue<string> entries = new();
    private long version;

    public static string HttpResponse(int status, string reason = null)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            using var response = new HttpResponseMessage((HttpStatusCode)status);
            reason = status == 429 ? "Too Many Requests" : response.ReasonPhrase;
        }
        return string.IsNullOrWhiteSpace(reason) ? $"HTTP {status}" : $"HTTP {status} {reason.Trim()}";
    }

    public void Add(string message)
    {
        lock (entries)
        {
            if (entries.Count == MaximumEntries) entries.Dequeue();
            entries.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");
            version++;
        }
    }

    public bool Read(ref long knownVersion, out string text)
    {
        lock (entries)
        {
            text = null;
            if (knownVersion == version) return false;
            knownVersion = version;
            text = string.Join(Environment.NewLine, entries);
            return true;
        }
    }
}
