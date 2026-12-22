using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace SPTInstaller.Helpers;

public sealed record DownloadSpec(
    HashAlgorithmName Algorithm,
    byte[] Digest,
    long? Size = null,
    int? ChunkSize = null,
    IReadOnlyList<byte[]>? ChunkDigests = null)
{
    public bool IsChunked => Size > 0 && ChunkSize > 0
                             && ChunkDigests?.Count == (int)((Size.Value + ChunkSize.Value - 1) / ChunkSize.Value);

    /// <param name="sha256">Hex SHA-256 of the whole file, preferred when published</param>
    /// <param name="md5">Base64 MD5, which older manifests carry alone</param>
    /// <param name="chunkHashes">Hex SHA-256 of each <paramref name="chunkSize"/> slice, the last one may be shorter</param>
    public static DownloadSpec From(string? sha256, string md5, long? size = null, int? chunkSize = null,
        IReadOnlyList<string>? chunkHashes = null)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return new DownloadSpec(HashAlgorithmName.MD5, Convert.FromBase64String(md5));
        }

        return new DownloadSpec(HashAlgorithmName.SHA256, Convert.FromHexString(sha256), size, chunkSize,
            chunkHashes?.Select(Convert.FromHexString).ToList());
    }
}

public enum DownloadOutcome
{
    Downloaded,
    Corrupted,
    Failed,
}

public record DownloadResult(DownloadOutcome Outcome, FileInfo? File = null);

/// <summary>
/// Downloads large files into the cache, resuming across runs and verifying what lands on disk
/// </summary>
public static class VerifiedDownloader
{
    public const int Parallelism = 4;
    private const int AttemptsPerChunk = 6;
    private const int VerifyRounds = 3;
    private const int BufferSize = 1024 * 1024;

    // HttpClient's own timeout ends once the headers arrive, so a mirror that stops sending would hold the download forever
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);

    // A connection that trickles never trips StallTimeout, because every read restarts it
    private static readonly TimeSpan SlowWindow = TimeSpan.FromSeconds(30);
    private const int MinimumBytesPerSecond = 16 * 1024;

    private static int _preferredRoute;

    // Blobs download side by side, this keeps the connection count at Parallelism however many are in flight
    private static readonly SemaphoreSlim Connections = new(Parallelism, Parallelism);

    private sealed class ChunkCorruptedException(int index) : Exception($"Chunk {index} kept failing its hash");

    private sealed class MirrorStalledException(string message) : IOException(message);

    private sealed record DownloadAttempt(string Url, int RouteIndex);

    private sealed class AttemptQueue(IReadOnlyList<string> urls, int firstRoute)
    {
        private List<DownloadAttempt> _untried = [];

        public DownloadAttempt Next()
        {
            if (_untried.Count == 0)
            {
                var routeCount = DownloadCacheHelper.Routes.Length;

                _untried = [.. urls.SelectMany(url => Enumerable.Range(0, routeCount)
                    .Select(offset => new DownloadAttempt(url, (firstRoute + offset) % routeCount)))];
            }

            var next = _untried[0];
            _untried.RemoveAt(0);

            return next;
        }

        public void MoveToBack(string url) => _untried = [.. _untried.OrderBy(attempt => attempt.Url == url)];
    }

    private sealed class ConnectionGuard(bool allowSlow, CancellationToken cancellationToken) : IDisposable
    {
        private readonly CancellationTokenSource _timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Only runs while waiting on the network, so a slow disk doesn't count against the mirror
        private readonly Stopwatch _waiting = new();
        private long _received;

        public async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request)
        {
            _timeout.CancelAfter(StallTimeout);

            try
            {
                return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _timeout.Token);
            }
            catch (Exception) when (_timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"no response for {StallTimeout.TotalSeconds} s");
            }
            finally
            {
                _timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        public async Task<int> ReadAsync(Stream body, Memory<byte> buffer)
        {
            int read;

            _timeout.CancelAfter(StallTimeout);
            _waiting.Start();

            try
            {
                read = await body.ReadAsync(buffer, _timeout.Token);
            }
            catch (Exception) when (_timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new MirrorStalledException($"no data for {StallTimeout.TotalSeconds} s");
            }
            finally
            {
                _waiting.Stop();
                _timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            _received += read;

            if (read == 0 || _waiting.Elapsed < SlowWindow)
            {
                return read;
            }

            var speed = (long)(_received / _waiting.Elapsed.TotalSeconds);

            if (!allowSlow && speed < MinimumBytesPerSecond)
            {
                throw new MirrorStalledException($"only {DirectorySizeHelper.SizeSuffix(speed)}/s over {SlowWindow.TotalSeconds} s");
            }

            _received = 0;
            _waiting.Reset();

            return read;
        }

        public void Dispose() => _timeout.Dispose();
    }

    /// <summary>
    /// Reports progress on every byte count and a "3.2 GB of 7.6 GB · 18.4 MB/s · about 4 min left" line at most once a second
    /// </summary>
    internal sealed class TransferMeter(long total, long done, string? prefix, IProgress<double>? progress, Action<string>? status)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _done = done;
        private long _skipped;
        private long _lastReport;
        private int _lastPercent = -1;

        // Speed over the last few seconds, the same window DownloadSources uses for the per-mirror speeds
        private readonly Queue<(long Ms, long Done)> _samples = new([(0, done)]);

        /// <summary>
        ///     Count bytes that were already on disk, which move the bar but aren't download speed
        /// </summary>
        /// <param name="bytes">Bytes already on disk</param>
        public void Skip(long bytes)
        {
            Interlocked.Add(ref _skipped, bytes);
            Add(bytes);
        }

        public void Add(long bytes)
        {
            var now = Interlocked.Add(ref _done, bytes);
            var percent = 100.0 * now / total;

            // A read can be a few KB, so reporting each one floods the UI thread with updates the bar can't show
            if (Interlocked.Exchange(ref _lastPercent, (int)percent) != (int)percent)
            {
                progress?.Report(percent);
            }

            var elapsed = _clock.ElapsedMilliseconds;
            var last = Interlocked.Read(ref _lastReport);

            if (status == null || elapsed - last < 1000 || Interlocked.CompareExchange(ref _lastReport, elapsed, last) != last)
            {
                return;
            }

            double speed;

            lock (_samples)
            {
                while (_samples.Count > 1 && elapsed - _samples.Peek().Ms > DownloadSources.SpeedWindow.TotalMilliseconds)
                {
                    _samples.Dequeue();
                }

                var downloaded = now - Interlocked.Read(ref _skipped);
                var (oldestMs, oldestDone) = _samples.Peek();
                speed = (downloaded - oldestDone) / Math.Max((elapsed - oldestMs) / 1000.0, 0.001);
                _samples.Enqueue((elapsed, downloaded));
            }

            var text = $"{prefix}{DirectorySizeHelper.SizeSuffix(now)} of {DirectorySizeHelper.SizeSuffix(total)}";

            if (speed > 0)
            {
                text += $" · {DirectorySizeHelper.SizeSuffix((long)speed)}/s · {TimeLeft((total - now) / speed)}";
            }

            status(text);
        }

        private static string TimeLeft(double seconds) => seconds switch
        {
            < 60 => "under a minute left",
            < 3600 => $"about {Math.Ceiling(seconds / 60)} min left",
            _ => $"about {(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min left",
        };
    }

    public static async Task<DownloadResult> DownloadAsync(string fileName, IReadOnlyList<string> urls, DownloadSpec spec,
        IProgress<double>? progress, Action<string>? status = null, bool allowSlow = true,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(DownloadCacheHelper.DownloadPath);

        var output = new FileInfo(Path.Join(DownloadCacheHelper.DownloadPath, fileName));

        // The hash is in the name so a part file is never resumed against a different upload
        var part = new FileInfo($"{output.FullName}.{Convert.ToHexString(spec.Digest)[..12]}.part");

        foreach (var stale in output.Directory!.GetFiles($"{output.Name}.*.part").Where(file => file.Name != part.Name))
        {
            stale.Delete();
        }

        try
        {
            var outcome = spec.IsChunked
                ? await DownloadChunkedAsync(part, urls, spec, progress, status, cancellationToken)
                : await DownloadStreamAsync(part, urls, spec, progress, status, allowSlow, cancellationToken);

            if (outcome == DownloadOutcome.Corrupted)
            {
                part.Delete();
            }

            if (outcome != DownloadOutcome.Downloaded)
            {
                return new DownloadResult(outcome);
            }

            File.Move(part.FullName, output.FullName, true);
            output.Refresh();

            return new DownloadResult(DownloadOutcome.Downloaded, output);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to download {name} :: {urls}", fileName, string.Join(", ", urls));
            return new DownloadResult(DownloadOutcome.Failed);
        }
    }

    private static async Task<DownloadOutcome> DownloadChunkedAsync(FileInfo part, IReadOnlyList<string> urls,
        DownloadSpec spec, IProgress<double>? progress, Action<string>? status, CancellationToken cancellationToken)
    {
        var size = spec.Size!.Value;
        var resuming = part.Exists && part.Length == size;

        using var handle = File.OpenHandle(part.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            FileOptions.Asynchronous);

        List<int> pending;

        if (resuming)
        {
            status?.Invoke("Checking the partial download ...");
            pending = await FindBadChunksAsync(handle, spec, null, progress, cancellationToken);
            Log.Information("Resuming {name}, {done} of {count} chunks already downloaded", part.Name,
                spec.ChunkDigests!.Count - pending.Count, spec.ChunkDigests.Count);
            status?.Invoke($"Resuming: {spec.ChunkDigests.Count - pending.Count} of {spec.ChunkDigests.Count} chunks already downloaded");
        }
        else
        {
            RandomAccess.SetLength(handle, size);
            pending = [.. Enumerable.Range(0, spec.ChunkDigests!.Count)];
        }

        for (var round = 1;; round++)
        {
            if (pending.Count > 0)
            {
                var prefix = round > 1 ? $"Re-fetching {pending.Count} damaged chunk(s): " : null;

                try
                {
                    await FetchChunksAsync(handle, urls, spec, pending, progress, status, prefix, cancellationToken);
                }
                catch (ChunkCorruptedException ex)
                {
                    Log.Error(ex.Message);
                    return DownloadOutcome.Corrupted;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Log.Error(ex, "Download failed, the partial file is kept to resume later");
                    return DownloadOutcome.Failed;
                }
            }

            // Reading back from disk catches damage that happened after a chunk was checked in memory
            status?.Invoke("Verifying download ...");
            using var whole = IncrementalHash.CreateHash(spec.Algorithm);
            pending = await FindBadChunksAsync(handle, spec, whole, progress, cancellationToken);

            if (pending.Count == 0)
            {
                if (whole.GetHashAndReset().AsSpan().SequenceEqual(spec.Digest))
                {
                    return DownloadOutcome.Downloaded;
                }

                Log.Error("Every chunk matched but the whole file did not, the published hashes disagree");
                return DownloadOutcome.Corrupted;
            }

            Log.Warning("{count} chunk(s) were damaged on disk after downloading (round {round})", pending.Count, round);

            if (round == VerifyRounds)
            {
                return DownloadOutcome.Corrupted;
            }
        }
    }

    private static async Task<List<int>> FindBadChunksAsync(SafeFileHandle handle, DownloadSpec spec, IncrementalHash? whole,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var size = spec.Size!.Value;
        var chunkSize = spec.ChunkSize!.Value;
        var buffer = new byte[BufferSize];
        using var chunkHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        List<int> bad = [];

        for (var index = 0; index < spec.ChunkDigests!.Count; index++)
        {
            var offset = (long)index * chunkSize;
            var end = Math.Min(offset + chunkSize, size);

            while (offset < end)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, (int)Math.Min(BufferSize, end - offset)),
                    offset, cancellationToken);

                if (read == 0)
                {
                    break;
                }

                chunkHash.AppendData(buffer, 0, read);
                whole?.AppendData(buffer, 0, read);
                offset += read;
            }

            if (!chunkHash.GetHashAndReset().AsSpan().SequenceEqual(spec.ChunkDigests[index]))
            {
                bad.Add(index);
            }

            progress?.Report(100.0 * end / size);
        }

        return bad;
    }

    private static async Task FetchChunksAsync(SafeFileHandle handle, IReadOnlyList<string> urls, DownloadSpec spec,
        List<int> pending, IProgress<double>? progress, Action<string>? status, string? prefix,
        CancellationToken cancellationToken)
    {
        var size = spec.Size!.Value;
        var chunkSize = spec.ChunkSize!.Value;
        var received = size - pending.Sum(index => Math.Min(chunkSize, size - (long)index * chunkSize));
        var meter = new TransferMeter(size, received, prefix, progress, status);

        await Parallel.ForEachAsync(pending,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (index, token) => await FetchChunkAsync(handle, urls, spec, index, meter.Add, token));
    }

    private static async Task FetchChunkAsync(SafeFileHandle handle, IReadOnlyList<string> urls, DownloadSpec spec,
        int index, Action<long> count, CancellationToken cancellationToken)
    {
        var routes = DownloadCacheHelper.Routes;
        var start = (long)index * spec.ChunkSize!.Value;
        var length = Math.Min(spec.ChunkSize.Value, spec.Size!.Value - start);
        var buffer = new byte[BufferSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // Read per chunk, so a mirror chosen mid-download takes over from the next chunk
        var candidates = DownloadSources.Candidates(urls);
        var first = DownloadSources.Pick(candidates);
        var queue = new AttemptQueue([.. candidates.OrderByDescending(url => url == first)], Volatile.Read(ref _preferredRoute));

        for (var attempt = 0;; attempt++)
        {
            var next = queue.Next();
            var url = next.Url;
            var mode = routes[next.RouteIndex].Name;
            var watch = Stopwatch.StartNew();
            long written = 0;

            await Connections.WaitAsync(cancellationToken);

            try
            {
                // The last attempt has no speed limit, otherwise a slow internet connection could never finish
                using var guard = new ConnectionGuard(attempt == AttemptsPerChunk - 1, cancellationToken);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(start, start + length - 1);

                using var response = await guard.SendAsync(routes[next.RouteIndex].Client, request);
                response.EnsureSuccessStatusCode();

                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != start)
                {
                    throw new HttpRequestException($"{url} did not honour the range request");
                }

                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);

                while (written < length)
                {
                    var read = await guard.ReadAsync(body, buffer.AsMemory(0, (int)Math.Min(BufferSize, length - written)));

                    if (read == 0)
                    {
                        throw new IOException($"Chunk {index} ended after {written} of {length} bytes");
                    }

                    hash.AppendData(buffer, 0, read);
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), start + written, cancellationToken);
                    written += read;
                    count(read);
                    DownloadSources.Received(url, read);
                }

                if (hash.GetHashAndReset().AsSpan().SequenceEqual(spec.ChunkDigests![index]))
                {
                    Volatile.Write(ref _preferredRoute, next.RouteIndex);
                    DownloadSources.Report(url, length, watch.Elapsed);
                    return;
                }

                Log.Warning("Chunk {index} failed its hash ({mode}): {url}", index, mode, url);
                count(-written);

                if (attempt == AttemptsPerChunk - 1)
                {
                    throw new ChunkCorruptedException(index);
                }
            }
            catch (Exception ex) when (ex is not ChunkCorruptedException && attempt < AttemptsPerChunk - 1
                                       && !cancellationToken.IsCancellationRequested)
            {
                Log.Warning("Chunk {index} failed ({mode}), retrying: {url} :: {message}", index, mode, url, ex.Message);
                hash.GetHashAndReset();
                count(-written);
                DownloadSources.Received(url, -written);
                DownloadSources.Failed(url);

                if (ex is MirrorStalledException)
                {
                    queue.MoveToBack(url);
                }
            }
            finally
            {
                Connections.Release();
            }

            // Backs off a little each time, so a mirror having a moment gets a chance to recover
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 * (attempt + 1), 10)), cancellationToken);
        }
    }

    private static async Task<DownloadOutcome> DownloadStreamAsync(FileInfo part, IReadOnlyList<string> urls,
        DownloadSpec spec, IProgress<double>? progress, Action<string>? status, bool allowSlow,
        CancellationToken cancellationToken)
    {
        var routes = DownloadCacheHelper.Routes;
        var candidates = DownloadSources.Candidates(urls);
        var first = DownloadSources.Pick(candidates);
        var queue = new AttemptQueue([.. candidates.OrderByDescending(url => url == first)], 0);
        var attempts = candidates.Count * routes.Length;
        var buffer = new byte[BufferSize];

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var next = queue.Next();
            var url = next.Url;
            var mode = routes[next.RouteIndex].Name;

            await Connections.WaitAsync(cancellationToken);

            try
            {
                await using var file = new FileStream(part.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, BufferSize, true);
                using var hash = IncrementalHash.CreateHash(spec.Algorithm);

                // A resumed download is still hashed end to end, so the bytes already on disk go in first
                int read;
                while ((read = await file.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, url);

                if (file.Length > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(file.Length, null);
                }

                // The last attempt has no speed limit, otherwise a slow internet connection could never finish
                using var guard = new ConnectionGuard(allowSlow && attempt == attempts - 1, cancellationToken);
                using var response = await guard.SendAsync(routes[next.RouteIndex].Client, request);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    file.SetLength(0);
                    throw new IOException("The partial download is longer than the file, starting over");
                }

                response.EnsureSuccessStatusCode();

                if (file.Length > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    Log.Information("{url} does not resume downloads, starting over", url);
                    file.SetLength(0);
                    hash.GetHashAndReset();
                }

                var existing = file.Length;

                if (existing > 0)
                {
                    Log.Information("Resuming {name} from {size}", part.Name, DirectorySizeHelper.SizeSuffix(existing));
                }

                var remaining = response.Content.Headers.ContentLength;
                var meter = remaining.HasValue ? new TransferMeter(existing + remaining.Value, existing, null, progress, status) : null;
                long copied = 0;

                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);

                while ((read = await guard.ReadAsync(body, buffer)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    copied += read;
                    meter?.Add(read);
                    DownloadSources.Received(url, read);
                }

                if (remaining.HasValue && copied != remaining)
                {
                    throw new IOException($"Download ended after {copied} of {remaining} bytes");
                }

                if (hash.GetHashAndReset().AsSpan().SequenceEqual(spec.Digest))
                {
                    return DownloadOutcome.Downloaded;
                }

                Log.Error("{name} failed verification ({mode}): {url}", part.Name, mode, url);
                return DownloadOutcome.Corrupted;
            }
            catch (Exception ex) when (attempt < attempts - 1 && !cancellationToken.IsCancellationRequested)
            {
                Log.Warning("Download failed ({mode}), resuming: {url} :: {message}", mode, url, ex.Message);
                DownloadSources.Failed(url);

                if (ex is MirrorStalledException)
                {
                    queue.MoveToBack(url);
                }
            }
            finally
            {
                Connections.Release();
            }
        }

        return DownloadOutcome.Failed;
    }
}
