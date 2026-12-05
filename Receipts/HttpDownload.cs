using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace MyScan.Receipts;

/// <summary>Resumable downloads verified against a SHA-256, for the vision models and the llama.cpp server.</summary>
public static class HttpDownload
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Bytes still to fetch for <paramref name="path"/>: none if it exists, less what an earlier attempt saved.</summary>
    public static long Remaining(string path, long size) => File.Exists(path) ? 0
        : size - (File.Exists(path + ".partial") ? new FileInfo(path + ".partial").Length : 0);

    /// <summary>Downloads to path.partial (resuming if it exists), verifies the hash, then renames to path.</summary>
    /// <param name="report">Called with each count of newly downloaded bytes.</param>
    /// <param name="ct">Cancels the download; what was saved stays in path.partial for the next attempt.</param>
    public static async Task FileAsync(string url, string path, string sha256, long size, Action<long> report, CancellationToken ct = default)
    {
        if (File.Exists(path)) return;

        var partial = path + ".partial";
        long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have < size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent) have = 0; // server ignored the range

            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(partial, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            var buffer = new byte[1 << 20];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                report(read);
            }
        }

        string hash;
        await using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        if (hash != sha256)
        {
            File.Delete(partial);
            throw new InvalidDataException($"{Path.GetFileName(path)} failed its checksum and was deleted");
        }
        File.Move(partial, path);
    }
}
