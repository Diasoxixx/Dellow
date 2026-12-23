namespace Dellow.Features.Mods;

/// <summary> Who made a mod and where it is from. </summary>
public sealed record ModInfo(string Name, string Author, string Website)
{
    /// <summary> The page of the mod, or null if it has none that is safe to open. </summary>
    public string? Link { get; } = GetLink(Website);

    private static string? GetLink(string website)
    {
        website = website.Trim();
        if (website.Length == 0)
            return null;

        // Many creators leave out the first part of the address.
        if (!website.Contains("://", StringComparison.Ordinal))
            website = $"https://{website}";
        return Uri.TryCreate(website, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
               && uri.Host.Contains('.')
            ? uri.AbsoluteUri
            : null;
    }
}
