using System.Security.Cryptography;
using System.Text;

namespace Dellow.Services.BoardGames;

/// <summary>
/// The developer tests board games for gil with two own characters on two computers. Nobody else can turn this on: only the
/// checksum of the key is known here, and the key can't be found out from it.
/// </summary>
public static class DeveloperKey
{
    private const string Checksum = "CF122BB27ECF970F19BBB4CA613C4EE4D610F235E491D6E4E9E98DEBFB97264F";

    public static bool IsRight(string key)
        => key.Length > 0 && Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) == Checksum;
}
