using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private readonly ConcurrentDictionary<string, SavedHttpSpacing> savedHttpSpacing = new(StringComparer.OrdinalIgnoreCase);

    private void RegisterHttpSpacing(Uri address, SavedHttpPolicy policy)
    {
        if (policy?.RequestIntervalMilliseconds is > 0)
            savedHttpSpacing.GetOrAdd(address.IdnHost.TrimEnd('.'), _ => new SavedHttpSpacing()).IncreaseInterval(policy.RequestIntervalMilliseconds);
    }

    private bool HasHttpSpacing(Uri address) => savedHttpSpacing.ContainsKey(address.IdnHost.TrimEnd('.'));

    private sealed class SavedHttpSpacing
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private int intervalMilliseconds;
        private long lastStart;

        internal void IncreaseInterval(int requested)
        {
            int current;
            do
            {
                current = Volatile.Read(ref intervalMilliseconds);
                if (current >= requested) return;
            }
            while (Interlocked.CompareExchange(ref intervalMilliseconds, requested, current) != current);
        }

        private double Remaining(long now) => lastStart == 0 ? 0 :
            Volatile.Read(ref intervalMilliseconds) - (now - lastStart) * 1000d / Stopwatch.Frequency;

        internal async Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> send, CancellationToken token)
        {
            Task<HttpResponseMessage> request;
            await gate.WaitAsync(token);
            try
            {
                while (true)
                {
                    double remaining = Remaining(Stopwatch.GetTimestamp());
                    if (remaining <= 0) break;
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining)), token);
                }
                token.ThrowIfCancellationRequested();
                lastStart = Stopwatch.GetTimestamp();
                request = send();
            }
            finally { gate.Release(); }
            return await request;
        }
    }
}
