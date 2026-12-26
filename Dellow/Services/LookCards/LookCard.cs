namespace Dellow.Services.LookCards;

/// <summary> Everything that is written on a card about a look. </summary>
/// <param name="Title"> The largest line. </param>
/// <param name="Subtitle"> The line below it, or empty. </param>
/// <param name="PhotoFile"> The photo of the look, or null without one. </param>
public sealed record LookCard(string Title, string Subtitle, string? PhotoFile, IReadOnlyList<LookCardPiece> Pieces,
    IReadOnlyList<LookCardMod> Mods)
{
    /// <summary> Something that the user wants to say, or empty. </summary>
    public string Note { get; init; } = string.Empty;

    public LookCardStyle Style { get; init; }
}

/// <summary> The colors of a card. </summary>
public enum LookCardStyle
{
    Night,
    Paper,
    Ocean,
    Forest
}

/// <summary> Something that the character wears. </summary>
public sealed record LookCardPiece(string Slot, string Name, IReadOnlyList<LookCardDye> Dyes);

/// <param name="Color"> The color as red, green and blue from 0 to 1. </param>
public sealed record LookCardDye(string Name, Vector3 Color);

public sealed record LookCardMod(string Name, string Creator);

/// <summary> A finished card. </summary>
/// <param name="Pixels"> The rows from top to bottom, with blue, green, red and alpha for every pixel. </param>
public sealed record LookCardPicture(int Width, int Height, byte[] Pixels);
