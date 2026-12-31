using System.Collections.Concurrent;
using System.IO;
using System.Runtime.ExceptionServices;

namespace DownloadManager;

internal sealed partial class Transfers
{
    private sealed class NewsArticleUnavailable(int status) :
        IOException($"The news server could not retrieve an NZB article (status {status}).");

    private static bool WithinNewsRetention(SavedAccount account, long postedAt)
    {
        int retention = account.NewsSettings?.RetentionDays ?? 0;
        return retention <= 0 || postedAt <= 0 ||
            postedAt >= DateTimeOffset.UtcNow.AddDays(-Math.Min(100000, retention)).ToUnixTimeSeconds();
    }

    private async Task ReceiveNewsArticles(SavedAccount account, UsenetFile manifest, string partial, int first, int end,
        Func<int, NewsArticleReader, Task> commit, IProgress<AccountTransferStatus> accountStatus, CancellationToken token, Work work)
    {
        int workers = Math.Min(Discovery.NewsConnectionLimit(account), end - first);
        int pipeline = Math.Max(1, Math.Min(100, account.NewsSettings?.ArticlesPerRequest ?? 1));
        TimeSpan readTimeout = Discovery.NewsTimeout(account);
        var session = await discovery.PrepareNewsSession(account, token).ConfigureAwait(false);
        void RecordIncoming(int bytes)
        {
            Interlocked.Add(ref payloadBytesReceived, bytes);
            account.NewsSettings?.Quota?.Record(bytes);
        }

        if (workers == 1 && (pipeline == 1 || first + 1 == end))
        {
            await discovery.WithNativeUsenetSession(account, session, async (stream, timeout) =>
            {
                using var connection = new Connection(this);
                accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                var reader = new NewsArticleReader(stream, timeout, readTimeout, RecordIncoming);
                for (int index = first; index < end; index++)
                {
                    await reader.BeginBody(manifest.Articles[index], manifest.Groups);
                    using var payload = work.ReadPayload();
                    await commit(index, reader);
                }
                return true;
            }, token).ConfigureAwait(false);
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var window = new SemaphoreSlim(Math.Max(workers * 2, pipeline));
        var pending = new ConcurrentDictionary<int, TaskCompletionSource<Stream>>();
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => failure.TrySetResult(new OperationCanceledException(token)));
        int next = first - 1;
        string directory = Path.GetDirectoryName(partial);

        TaskCompletionSource<Stream> Result(int index) =>
            pending.GetOrAdd(index, _ => new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously));

        async Task Stage(int index, NewsArticleReader reader)
        {
            Stream staged = new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".news"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            try
            {
                using var payload = work.ReadPayload();
                await reader.CopyRawBody(staged);
                staged.Position = 0;
                Result(index).SetResult(staged);
                staged = null;
            }
            finally { staged?.Dispose(); }
        }

        async Task Fetch()
        {
            int current = -1;
            try
            {
                await discovery.WithNativeUsenetSession(account, session, async (stream, timeout) =>
                {
                    using var connection = new Connection(this);
                    accountStatus.Report(new AccountTransferStatus(AccountState.Connected));
                    var reader = new NewsArticleReader(stream, timeout, readTimeout, RecordIncoming);
                    bool firstRequest = true;
                    var batch = new List<int>(pipeline);
                    while (true)
                    {
                        timeout.CancelAfter(Timeout.Infinite);
                        await window.WaitAsync(stop.Token).ConfigureAwait(false);
                        current = Interlocked.Increment(ref next);
                        if (current >= end)
                        {
                            window.Release();
                            return true;
                        }
                        if (firstRequest)
                        {
                            await reader.BeginBody(manifest.Articles[current], manifest.Groups);
                            await Stage(current, reader);
                            firstRequest = false;
                            continue;
                        }
                        batch.Clear();
                        batch.Add(current);
                        while (batch.Count < pipeline && window.Wait(0))
                        {
                            int index = Interlocked.Increment(ref next);
                            if (index >= end)
                            {
                                window.Release();
                                break;
                            }
                            batch.Add(index);
                        }
                        await reader.RequestBodies(batch.Select(index => manifest.Articles[index]));
                        foreach (int index in batch)
                        {
                            current = index;
                            await reader.BeginRequestedBody();
                            await Stage(index, reader);
                        }
                    }
                }, stop.Token).ConfigureAwait(false);
            }
            catch (NewsArticleUnavailable error) when (current >= first && current < end)
            {
                Result(current).TrySetException(error);
            }
            catch (Exception error)
            {
                failure.TrySetResult(error);
            }
        }

        var fetchers = Enumerable.Range(0, workers).Select(_ => Fetch()).ToArray();
        try
        {
            for (int index = first; index < end; index++)
            {
                var article = Result(index).Task;
                if (await Task.WhenAny(article, failure.Task).ConfigureAwait(false) == failure.Task)
                    ExceptionDispatchInfo.Capture(await failure.Task).Throw();
                using var staged = await article.ConfigureAwait(false);
                pending.TryRemove(index, out _);
                using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                await commit(index, new NewsArticleReader(staged, read, Timeout.InfiniteTimeSpan)).ConfigureAwait(false);
                window.Release();
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(fetchers).ConfigureAwait(false);
            foreach (var item in pending.Values)
            {
                if (item.Task.Status == TaskStatus.RanToCompletion) item.Task.Result.Dispose();
                else if (item.Task.IsFaulted) _ = item.Task.Exception;
            }
        }
    }
}
