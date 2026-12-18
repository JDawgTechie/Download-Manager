using System.Collections;
using System.IO;

namespace DownloadManager;

internal sealed partial class Discovery
{
    private static bool IsAllDebridStreamId(string id) => !string.IsNullOrEmpty(id) && id.Length <= 128 &&
        id.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '+' or '-' or '_');

    private static IEnumerable<(AllDebridStream Stream, long? Size)> ReadAllDebridStreams(Dictionary<string, object> reply)
    {
        if (!reply.TryGetValue("streams", out var value) || value is not IList rows) yield break;
        foreach (var row in rows.OfType<Dictionary<string, object>>())
        {
            string id = Get(row, "id");
            string extension = Get(row, "ext")?.ToLowerInvariant();
            string quality = Get(row, "quality")?.Trim();
            if (!IsAllDebridStreamId(id) || extension == null || extension.Length is < 2 or > 8 ||
                !extension.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9') ||
                string.IsNullOrEmpty(quality) || quality.Length > 40 || !IsAllDebridName(quality))
                continue;
            long? size = Number(row, "filesize");
            yield return (new AllDebridStream(id, extension, quality), size > 0 ? size : null);
        }
    }

    private static void AddAllDebridStreams(Package package, Dictionary<string, object> reply, string protectedPassword, string key)
    {
        string generation = Get(reply, "id");
        string title = Get(reply, "filename");
        if (!IsAllDebridStreamId(generation) || !IsAllDebridName(title) ||
            package.Source.AbsoluteUri.IndexOf(key, StringComparison.Ordinal) >= 0)
            return;
        var variants = ReadAllDebridStreams(reply).GroupBy(variant => variant.Stream.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
        var names = new HashSet<string>(package.Files.Select(file => file.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var variant in variants)
        {
            var stream = variant.Stream;
            string quality = stream.Quality.All(character => character is >= '0' and <= '9') ? stream.Quality + "p" : stream.Quality;
            string name = title + " (" + quality + ")." + stream.Extension;
            if (!names.Add(name))
            {
                name = title + " (" + quality + " " + stream.Id + ")." + stream.Extension;
                if (!names.Add(name)) continue;
            }
            package.Files.Add(new DownloadFile
            {
                Url = package.Source, Name = name, Category = FileNames.Category(name), Size = variant.Size,
                HasEstimatedSize = true, RequiresAccount = true,
                AllDebridFile = new AllDebridDownload(package.Account.Name, name, null,
                    ProtectedPassword: protectedPassword, Stream: stream)
            });
        }
    }

    private async Task<DownloadFile> PrepareAllDebridFile(DownloadFile file, SavedAccount account,
        CancellationToken token, bool allowPrompt)
    {
        string key = AllDebridKey(account);
        var saved = file.AllDebridFile;
        var (reply, protectedPassword) = await ReadAllDebridUnlock(file.Url, key, token, allowPrompt, saved.ProtectedPassword);
        if (saved.Stream is { } stream)
        {
            string generation = Get(reply, "id");
            var matches = ReadAllDebridStreams(reply).Where(variant => variant.Stream.Id == stream.Id).Take(2).ToArray();
            if (!IsAllDebridStreamId(generation) || matches.Length != 1 || matches[0].Stream != stream)
                throw new InvalidDataException("AllDebrid no longer lists the selected stream quality.");

            reply = await ReadAllDebridApi("link/streaming", key, token, new Dictionary<string, string>
            {
                ["id"] = generation, ["stream"] = stream.Id
            });
            string name = Get(reply, "filename");
            if (!IsAllDebridName(name) || !FileNames.Extension(name).Equals("." + stream.Extension, StringComparison.OrdinalIgnoreCase) ||
                Number(reply, "filesize") is not > 0)
                throw new InvalidDataException("AllDebrid returned incomplete metadata or a different stream format.");
        }

        var address = ReadAllDebridAddress(Get(reply, "link"), key);
        return BuildAllDebridFile(file.Url, account, reply, address, protectedPassword, saved.Stream);
    }
}
