using System.Collections;
using static Dellow.Services.BoardGames.SlappyLookup;

namespace Dellow.Services.BoardGames;

/// <summary> A game of chess that others play near the user. </summary>
/// <param name="Key"> What the plugin calls the table. </param>
/// <param name="White"> The first name of the player with the white pieces, or empty if it is not known. </param>
/// <param name="Black"> The same for the black pieces. </param>
/// <param name="Place"> Where the board stands. </param>
/// <param name="Distance"> From the user to the middle of the board. </param>
public sealed record NearbyGame(string Key, string White, string Black, SlappyBoardPlace Place, float Distance)
{
    /// <param name="side"> 1 for white, and -1 for black. </param>
    public string Describe(int side)
        => (side > 0 ? White : Black) is { Length: > 0 } name ? $"{name} ({(side > 0 ? "white" : "black")})" : BoardHint.GetSideName(side);

    public string Title
        => $"{Describe(1)} against {Describe(-1)}";
}

/// <param name="Games"> The nearest first. </param>
/// <param name="HasSilentBoard"> Whether there is also a board of which the plugin does not know the game. </param>
public sealed record NearbyGames(IReadOnlyList<NearbyGame> Games, bool HasSilentBoard)
{
    /// <summary> The plugin keeps a board up to date within 30, so this is a bit less. </summary>
    public const float Range = 25f;
    /// <summary> Another game has to be closer by this much, so that it does not change all the time between two. </summary>
    private const float Clearly = 1.5f;

    public static NearbyGames None { get; } = new([], false);

    /// <summary> What the plugin says when it does not know someone. </summary>
    private static readonly string[] Unknown = ["Nobody", "Someone", "You"];

    /// <summary> Looks for boards of the plugin Slappy and Grabby on which others play chess. Has to be called while windows are drawn. </summary>
    /// <param name="position"> Where the user is. </param>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static NearbyGames Find(object plugin, Vector3 position)
    {
        var boards = SlappyBoardReader.FindBoards(plugin);
        var games = new List<NearbyGame>();
        var hasSilentBoard = false;
        foreach (DictionaryEntry entry in boards.Get<IDictionary>("boardLives"))
        {
            if (entry is not { Key: string { Length: > 0 } key, Value: { } table })
                continue;

            try
            {
                // A board that was put away is still in the list for a while, but has no place.
                if (SlappyBoardPlace.FindOnTable(boards, key) is not { } place
                    || Vector3.Distance(place.At(new Vector2(4f)), position) is var distance && distance > Range)
                    continue;

                if (SlappyLookup.Find(table, "Game") is not { } game)
                {
                    hasSilentBoard = true;
                    continue;
                }

                if (!SlappyBoardReader.IsChess(game) || !SlappyBoardReader.IsPlaying(game))
                    continue;

                var seats = Get<Array>(game, "Seats");
                var first = Get<int>(game, "First");
                games.Add(new NearbyGame(key, ReadName(plugin, seats, first), ReadName(plugin, seats, 1 - first), place, distance));
            }
            catch (Exception ex)
            {
                // The others may still work.
                hasSilentBoard = true;
                PluginLog.Verbose($"Could not read a board nearby: {ex.Message}");
            }
        }

        return new NearbyGames([.. games.OrderBy(game => game.Distance)], hasSilentBoard);
    }

    /// <summary> Which game gets hints. </summary>
    /// <param name="chosen"> The key of the one that the user has picked, or null for the nearest. </param>
    /// <param name="current"> The key of the one that has hints now, or null. </param>
    public NearbyGame? Choose(string? chosen, string? current)
    {
        if (Games.Count == 0)
            return null;
        if (chosen != null && Games.FirstOrDefault(game => game.Key == chosen) is { } wanted)
            return wanted;
        return Games.FirstOrDefault(game => game.Key == current) is { } last && last.Distance < Games[0].Distance + Clearly ? last : Games[0];
    }

    /// <summary> The names are only for reading, so nothing stops without them. </summary>
    private static string ReadName(object plugin, Array seats, int seat)
    {
        try
        {
            var name = SlappyBoardReader.FindPeople(plugin) is { } people ? Call<string>(people, "Named", Get<string>(seats.GetValue(seat)!, "Who")) : string.Empty;
            return Unknown.Contains(name) ? string.Empty : name;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"Could not read the name of a player: {ex.Message}");
            return string.Empty;
        }
    }
}
