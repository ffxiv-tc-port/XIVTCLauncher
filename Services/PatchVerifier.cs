using System.IO;
using System.Security.Cryptography;
using FFXIVSimpleLauncher.Models;

namespace FFXIVSimpleLauncher.Services;

/// <summary>
/// Checks a downloaded game patch against the hashes in the official patch list: the file is cut into blocks of
/// <see cref="PatchInfo.BlockSize"/> bytes (the last one may be shorter) and every block has its own SHA-1.
/// </summary>
internal static class PatchVerifier
{
    /// <summary>False when the list has no hashes we understand; such a patch can only be checked by size.</summary>
    internal static bool CanVerify(PatchInfo patch) => ReadHashes(patch) != null;

    /// <returns>Null when the file matches (or has no usable hashes), otherwise what is wrong with it.</returns>
    internal static string? FindProblem(PatchInfo patch, string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        if (stream.Length != patch.Size)
            return $"大小不符（{stream.Length}/{patch.Size} 位元組）";

        if (ReadHashes(patch) is not { } hashes)
            return null;

        var buffer = new byte[1 << 20];
        for (var block = 0; block < hashes.Length; block++)
        {
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var remaining = Math.Min(patch.BlockSize, stream.Length - stream.Position);
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0)
                    return "檔案讀到一半就結束了";
                sha1.AppendData(buffer, 0, read);
                remaining -= read;
            }

            if (!Convert.ToHexString(sha1.GetHashAndReset()).Equals(hashes[block], StringComparison.OrdinalIgnoreCase))
                return $"內容損壞（第 {block + 1}/{hashes.Length} 區塊）";
        }

        return null;
    }

    private static string[]? ReadHashes(PatchInfo patch)
    {
        if (!patch.HashType.Equals("sha1", StringComparison.OrdinalIgnoreCase) || patch.BlockSize <= 0 || patch.Size <= 0)
            return null;

        var hashes = patch.Hash.Split(',', StringSplitOptions.TrimEntries);
        var blocks = (patch.Size + patch.BlockSize - 1) / patch.BlockSize;
        return hashes.Length == blocks && hashes.All(hash => hash.Length == 40 && hash.All(Uri.IsHexDigit))
            ? hashes
            : null;
    }
}
