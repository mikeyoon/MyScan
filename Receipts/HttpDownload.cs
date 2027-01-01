using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace MyScan.Receipts;

/// <summary>
/// A file to download into <paramref name="Folder"/>: resumable and verified against its SHA-256.
/// Used for the vision and OCR models and the llama.cpp server.
/// </summary>
public sealed record HttpDownload(string Folder, string FileName, string Url, string Sha256, long Size)
{
    // No overall timeout, since a model can take hours; StallTimeout catches dead connections instead.
    // ModelScope (OCR models) answers 403 to requests without a User-Agent.
    private static readonly HttpClient Http = new()
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "MyScan" } },
    };

    /// <summary>A download that receives nothing for this long fails, so it can be resumed.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Where the finished file goes.</summary>
    public string FullPath => Path.Combine(Folder, FileName);
    private string PartialPath => FullPath + ".partial";
    private long PartialLength => File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : 0;

    /// <summary>Bytes still to fetch: none if the file exists, less what an earlier attempt saved.</summary>
    public long Remaining => File.Exists(FullPath) ? 0 : Size - PartialLength;

    /// <summary>e.g. "39 MB" or "12.9 GB".</summary>
    public static string FormatSize(long bytes) => bytes < 1e9 ? $"{bytes / 1e6:0} MB" : $"{bytes / 1e9:0.0} GB";

    /// <summary>Creates the folder, and throws IOException if its drive has less than <paramref name="needed"/> bytes free.</summary>
    public static void PrepareFolder(string folder, long needed)
    {
        Directory.CreateDirectory(folder);
        long free = new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace;
        if (free < needed) throw new IOException($"not enough disk space: {FormatSize(needed)} needed, {FormatSize(free)} free");
    }

    /// <summary>Downloads to a .partial file (resuming if it exists), verifies the hash, then renames it. Does nothing if the file exists.</summary>
    /// <param name="report">Called with each count of newly downloaded bytes.</param>
    /// <param name="ct">Cancels the download; what was saved stays in the .partial file for the next attempt.</param>
    public async Task FetchAsync(Action<long> report, CancellationToken ct = default)
    {
        if (File.Exists(FullPath)) return;

        var partial = PartialPath;
        long have = PartialLength;
        if (have < Size)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Url);
                if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.PartialContent) have = 0; // server ignored the range

                await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
                await using var target = new FileStream(partial, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await source.ReadAsync(buffer, stall.Token)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    report(read);
                    stall.CancelAfter(StallTimeout); // data arrived, so start the clock again
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"the download stalled: no data for {StallTimeout.TotalSeconds:0} seconds");
            }
        }

        string hash;
        await using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        if (hash != Sha256)
        {
            File.Delete(partial);
            throw new InvalidDataException($"{FileName} failed its checksum and was deleted");
        }
        File.Move(partial, FullPath);
    }
}
