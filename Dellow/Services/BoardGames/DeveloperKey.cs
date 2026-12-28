using System.Security.Cryptography;

namespace Dellow.Services.BoardGames;

/// <summary>
/// The developer tests board games for gil with two own characters on two computers. Nobody else should be able to turn this on, so
/// only a checksum of the key is known here. It is slow to calculate on purpose, because that makes guessing slow as well.
/// </summary>
public static class DeveloperKey
{
    private const int Rounds = 3_000_000;
    private const string Salt = "6E99D3AF9BD6F6FB7AA697A6E2F577B6";
    private const string Checksum = "641493FD5E84EF1F796274AE401EBEDA9B8335CE1282BA1A342F7F11289C708C";

    /// <summary> Takes about a second, so it should not run while the game waits. </summary>
    public static bool IsRight(string key)
        => key.Length > 0 && Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(key, Convert.FromHexString(Salt), Rounds,
            HashAlgorithmName.SHA256, Checksum.Length / 2)) == Checksum;
}
