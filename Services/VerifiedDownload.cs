using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace FFXIVSimpleLauncher.Services;

/// <summary>Shared building blocks for "download next to the target, check it, then rename it into place".</summary>
internal static class VerifiedDownload
{
    // HttpClient.Timeout 只管到收到標頭為止；內文停住時要靠這個上限才會醒來重試。
    internal static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Download to <paramref name="destination"/>. Throws when the server stops sending or the body is shorter than
    /// announced; <see cref="OperationCanceledException"/> is only thrown for <paramref name="ct"/>.
    /// </summary>
    /// <param name="onRead">Receives the size of each block and the announced total (-1 when unknown).</param>
    /// <returns>The response media type.</returns>
    internal static async Task<string?> DownloadAsync(
        HttpClient client,
        string url,
        string destination,
        Action<int, long>? onRead = null,
        TimeSpan? readTimeout = null,
        CancellationToken ct = default)
    {
        var limit = readTimeout ?? DefaultReadTimeout;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            stall.CancelAfter(limit);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? -1;
            var received = 0L;
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var target = new FileStream(
                destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            while (true)
            {
                stall.CancelAfter(limit);
                var read = await source.ReadAsync(buffer, stall.Token);
                if (read == 0)
                    break;

                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                onRead?.Invoke(read, total);
            }

            if (total >= 0 && received != total)
                throw new IOException($"只收到 {received}/{total} 位元組");
            return response.Content.Headers.ContentType?.MediaType;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"伺服器超過 {limit.TotalSeconds:0} 秒沒有回應");
        }
    }

    internal static string HashFile(string path, HashAlgorithmName algorithm)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Combine a path from a downloaded list or archive with its root, refusing to leave the root.</summary>
    internal static string ResolveInside(string root, string relativePath)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"檔案清單包含不安全的路徑：{relativePath}");
        return fullPath;
    }

    /// <summary>Replace a small text file without ever leaving a half-written one behind.</summary>
    internal static void WriteTextAtomically(string path, string text)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}
