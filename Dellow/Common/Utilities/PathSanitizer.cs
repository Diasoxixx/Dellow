using System.Text.RegularExpressions;

namespace Dellow.Common.Utilities;

public static partial class PathSanitizer
{
    public static string SanitizeFileSystemName(string? value, string fallback)
    {
        var sanitized = value ?? string.Empty;
        foreach (var invalidChar in Path.GetInvalidFileNameChars())
            sanitized = sanitized.Replace(invalidChar, '_');

        sanitized = sanitized.Replace(':', '_');
        sanitized = sanitized.TrimEnd(' ', '.');

        if (string.IsNullOrWhiteSpace(sanitized))
            sanitized = string.IsNullOrWhiteSpace(fallback) ? "entry" : fallback;

        return DeviceRegex().IsMatch(sanitized) ? $"_{sanitized}" : sanitized;
    }

    /// <summary> Names that Windows keeps for devices, with any ending. No file can be called like that. </summary>
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)\s*(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceRegex();
}
