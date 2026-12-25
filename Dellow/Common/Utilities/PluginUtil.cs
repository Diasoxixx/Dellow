using System.Buffers;
using System.Security.Cryptography;
using Penumbra.GameData.Structs;

namespace Dellow.Common.Utilities;

public static class PluginUtil
{
    /// <summary>Computes the SHA-1 identifier expected by Mare.</summary>
    public static string GetFileHash(string filePath)
    {
        // Small steps would take several times as long for the large files of mods.
        const int bufferSize = 1 << 18;
        using var file = File.OpenHandle(filePath, options: FileOptions.SequentialScan);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            var offset = 0L;
            while (RandomAccess.Read(file, buffer.AsSpan(0, bufferSize), offset) is var count and > 0)
            {
                sha1.AppendData(buffer, 0, count);
                offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexString(sha1.GetHashAndReset());
    }

    /// <summary>Computes the SHA-1 identifier expected by Mare.</summary>
    public static string GetFileHash(byte[] bytes)
    {
        using var sha1 = SHA1.Create();
        return Convert.ToHexString(sha1.ComputeHash(bytes));
    }

    public static bool IsInGpose()
    {
        return Svc.Objects[ObjectIndex.GPosePlayer.Index] != null;
    }
}
