using System.Text.RegularExpressions;
using Lumina.Excel.Sheets;

namespace Dellow.Services.GameView;

/// <summary> A movement as the game starts it. </summary>
/// <param name="Slot"> The part of the character that it is for: 0 is the body, 2 the face. </param>
internal readonly record struct GameTimeline(ushort Id, string Key, byte Slot, bool IsLoop);

/// <summary> An expression that the game offers for portraits. </summary>
internal readonly record struct GameViewExpression(string Name, GameTimeline Timeline);

/// <summary> Finds the movement of the game that plays an animation file. </summary>
internal sealed partial class GameViewTimelines
{
    public const string IdleKey = "normal/idle";
    public const uint FaceSlot = 2;

    private static readonly string[] HarmlessKeys = ["normal/", "emote/", "emote_sp/", "facial/"];

    private static readonly Lazy<GameViewTimelines> FromGameData = new(ReadGame);

    private readonly Dictionary<string, GameTimeline> _byKey = new(StringComparer.OrdinalIgnoreCase);

    public GameViewTimelines(IEnumerable<GameTimeline> timelines)
    {
        // Some are there twice, so the best one has to be first.
        foreach (var timeline in timelines)
            if (timeline is { Id: > 0, Key.Length: > 0 })
                _byKey.TryAdd(timeline.Key, timeline);
    }

    public static GameViewTimelines FromGame()
        => FromGameData.Value;

    public GameTimeline? Idle
        => FindKey(IdleKey);

    /// <summary> Returns null for files that the game never plays by themselves. </summary>
    public GameTimeline? Find(string papPath)
    {
        if (PapRegex().Match(papPath) is not { Success: true } match)
            return null;

        var key = match.Groups["key"].Value;
        // This file is always loaded, and has no movement with the same name.
        if (key.Equals("resident/idle", StringComparison.OrdinalIgnoreCase))
            return Idle;
        return FindKey(key);
    }

    private GameTimeline? FindKey(string key)
        => _byKey.TryGetValue(key, out var timeline) ? timeline : null;

    /// <summary> The expressions of portraits, in the order of the game. </summary>
    public static IReadOnlyList<GameViewExpression> ReadExpressions()
    {
        var result = new List<GameViewExpression>();
        foreach (var row in Svc.Data.GetExcelSheet<BannerFacial>().OrderBy(row => row.SortKey))
        {
            if (row.Emote is not { RowId: > 0, ValueNullable: { } emote } || emote.ActionTimeline.Count == 0
                || emote.ActionTimeline[0].ValueNullable is not { } timeline)
                continue;

            var name = emote.Name.ExtractText();
            if (name.Length > 0 && Create(timeline) is { Slot: (byte)FaceSlot } face)
                result.Add(new GameViewExpression(name, face));
        }

        return result;
    }

    private static GameViewTimelines ReadGame()
    {
        // Attacks and work bring effects, sounds and changes of the character that do not belong into a picture.
        var emotes = Svc.Data.GetExcelSheet<Emote>().SelectMany(emote => emote.ActionTimeline).Select(timeline => timeline.RowId).ToHashSet();
        return new GameViewTimelines(Svc.Data.GetExcelSheet<ActionTimeline>().Where(row => row.RowId <= ushort.MaxValue).Select(Create)
            .Where(timeline => emotes.Contains(timeline.Id) || HarmlessKeys.Any(key => timeline.Key.StartsWith(key, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(timeline => emotes.Contains(timeline.Id)).ThenByDescending(timeline => timeline.IsLoop));
    }

    /// <summary>
    /// The columns have wrong names in the library that reads them. "Stance" is the part of the character, "Slot" is something
    /// else that differs between dances, and "IsLoop" is also set for movements that end, while "Pause" is only set for loops.
    /// </summary>
    private static GameTimeline Create(ActionTimeline row)
        => new((ushort)row.RowId, row.Key.ExtractText(), row.Stance, row.Pause);

    [GeneratedRegex(@"^chara/human/c\d{4}/animation/a\d{4}/[^/]+/(?<key>.+)\.pap$", RegexOptions.IgnoreCase)]
    private static partial Regex PapRegex();
}
