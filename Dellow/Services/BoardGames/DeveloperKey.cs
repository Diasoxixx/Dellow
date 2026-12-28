using System.Security.Cryptography;

namespace Dellow.Services.BoardGames;

/// <summary>
/// The developer tests board games for gil with two own characters on two computers. Nobody else should be able to turn this on, so
/// only a checksum of the key is known here. It is slow to calculate on purpose, because that makes guessing slow as well.
/// </summary>
public static class DeveloperKey
{
    private const int Rounds = 3_000_000;
    private const string Salt = "4F0F8AAAC5FCF22412D74A2438B4D6BA";
    private const string Checksum = "020D4B56B71088CF24E5AA824AF30BCFF77EDC7F690057B00FF0E98FB6E9F961";

    /// <summary> Takes about a second, so it should not run while the game waits. </summary>
    public static bool IsRight(string key)
        => key.Length > 0 && Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(key, Convert.FromHexString(Salt), Rounds,
            HashAlgorithmName.SHA256, Checksum.Length / 2)) == Checksum;
}
