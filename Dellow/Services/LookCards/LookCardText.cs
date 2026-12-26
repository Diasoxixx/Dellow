using Dellow.Features.Mods;

namespace Dellow.Services.LookCards;

/// <summary> Writes a card as a text, for chats where others want to search or copy it. </summary>
internal static class LookCardText
{
    /// <param name="mods"> With the pages of the mods, which a picture cannot link to. </param>
    public static string Create(LookCard card, ModSearchResult mods)
    {
        var parts = new List<string>();
        var head = new[] { card.Title, card.Subtitle, card.Note }.Where(line => line.Length > 0).ToArray();
        if (head.Length > 0)
            parts.Add(string.Join('\n', head));
        if (card.Pieces.Count > 0)
            parts.Add($"Outfit:\n{string.Join('\n', card.Pieces.Select(Describe))}");
        if (card.Mods.Count > 0)
            parts.Add(ModListText.Create("Mods:", mods));
        return string.Join("\n\n", parts);
    }

    private static string Describe(LookCardPiece piece)
        => $"- {piece.Slot}: {piece.Name}{(piece.Dyes.Count > 0 ? $" ({string.Join(", ", piece.Dyes.Select(dye => dye.Name))})" : string.Empty)}";
}
