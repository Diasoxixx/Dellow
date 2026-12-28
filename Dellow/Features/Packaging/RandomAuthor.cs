namespace Dellow.Features.Packaging;

/// <summary> Makes up a name for the author of an exported file, such as "VelvetHeron482". </summary>
public static class RandomAuthor
{
    private static readonly string[] FirstWords =
    [
        "Amber", "Autumn", "Brave", "Bright", "Calm", "Cloudy", "Copper", "Cosmic", "Crimson", "Crystal", "Dusty", "Early", "Fuzzy", "Gentle",
        "Golden", "Hazy", "Hidden", "Icy", "Indigo", "Ivory", "Jade", "Little", "Lucky", "Lunar", "Mellow", "Misty", "Mossy", "Pastel", "Quiet",
        "Rosy", "Rusty", "Silent", "Silver", "Sleepy", "Snowy", "Solar", "Stormy", "Sunny", "Velvet", "Wandering", "Wild", "Winter"
    ];

    private static readonly string[] SecondWords =
    [
        "Acorn", "Badger", "Birch", "Brook", "Cactus", "Candle", "Clover", "Comet", "Crane", "Dahlia", "Falcon", "Fern", "Finch", "Fox", "Harbor",
        "Hare", "Heron", "Ivy", "Juniper", "Lantern", "Lark", "Lotus", "Lynx", "Maple", "Marten", "Meadow", "Moth", "Otter", "Owl", "Pebble",
        "Pine", "Poppy", "Raven", "River", "Robin", "Sparrow", "Teacup", "Thistle", "Tulip", "Willow", "Wren", "Yarrow"
    ];

    /// <summary> The number makes it unlikely that somebody really has this name. </summary>
    public static string Create()
        => $"{Pick(FirstWords)}{Pick(SecondWords)}{Random.Shared.Next(100, 1000)}";

    private static string Pick(string[] words)
        => words[Random.Shared.Next(words.Length)];
}
