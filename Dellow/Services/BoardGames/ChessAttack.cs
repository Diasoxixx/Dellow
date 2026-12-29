namespace Dellow.Services.BoardGames;

/// <summary> A way in which a game can go on, as a chess program sees it. </summary>
/// <param name="Moves"> The moves of both sides, one after the other. The first one is the move to make. </param>
/// <param name="Score"> How good it is for the side that moves, in hundredths of a pawn. </param>
/// <param name="MateIn"> In how many own moves this side wins, or below zero, in how many it loses. Null if that is open. </param>
/// <param name="Depth"> How many moves it looked ahead. </param>
public sealed record ChessLine(IReadOnlyList<ChessMove> Moves, int Score, int? MateIn, int Depth)
{
    /// <summary> The value after only a short look, which is how good the move seems to be. </summary>
    public int Looks { get; init; }

    internal ChessHint ToHint()
        => new(Moves[0], Score, MateIn, Depth);

    /// <summary> The score with mates in it, which count the more, the sooner they come. </summary>
    internal int Value
        => MateIn switch
        {
            > 0 and var moves => Math.Max(MostScore, 2 * MostScore - 40 * moves),
            <= 0 and var moves => -Math.Max(MostScore, 2 * MostScore + 40 * moves),
            _ => Math.Clamp(Score, -MostScore, MostScore)
        };

    private const int MostScore = 1500;
}

/// <summary> Chooses the move with the most attack out of the good ones. </summary>
public static class ChessAttack
{
    /// <summary> How many moves are compared at first. </summary>
    internal const int LineCount = 6;
    /// <summary> How many answers of the other side are looked at. </summary>
    internal const int AnswerCount = 40;
    /// <summary> The part of the time in which good moves are looked for. The rest is for the answers to them. </summary>
    internal const double FirstLook = 0.55;
    /// <summary> How many moves ahead a look counts as a short one. </summary>
    internal const int ShortLook = 1;
    internal const int LookedAhead = 9;
    private const int MostChoices = 4;
    private const int Winning = 300;

    /// <summary> What a piece near the king of the other side is worth for an attack, from pawn to king. </summary>
    private static readonly int[] Force = [0, 1, 3, 3, 4, 8, 0];
    private static readonly int[] Values = [0, 100, 300, 320, 500, 900, 0];

    /// <summary> The moves that are good enough to be played, the best one first. </summary>
    /// <param name="lines"> The best moves, the very best one first. </param>
    /// <param name="earlier"> The keys of positions that were on the board already. Going back to one only makes the game longer. </param>
    internal static List<ChessLine> FindChoices(ChessPosition position, List<ChessLine> lines, PlayStyle style, IReadOnlyCollection<ulong> earlier)
    {
        if (lines.Count == 0 || lines[0].MateIn < 0)
            return lines.Take(1).ToList();
        // The fastest win.
        if (lines.Where(line => line.MateIn > 0).MinBy(line => line.MateIn) is { } win)
            return [win];

        var best = lines[0].Score;
        var (given, least) = (style, best) switch
        {
            (PlayStyle.AllOut, > 2 * Winning) => (600, 450),
            (PlayStyle.AllOut, > Winning) => (200, 150),
            (PlayStyle.AllOut, _) => (100, -70),
            (_, > Winning) => (100, 200),
            _ => (40, -20)
        };
        // Without this, many small gifts in a row would lose the game against somebody good.
        var choices = lines.Where((line, index) => index == 0 || line.MateIn is null && line.Score >= Math.Max(best - given, least)).ToList();
        if (best > 0 && choices.FindAll(line => !IsBack(position, line, earlier)) is { Count: > 0 } others)
            choices = others;
        return choices.Take(MostChoices).ToList();
    }

    /// <summary> How a move turns out on average if the other side does not always find the best answer. </summary>
    /// <param name="answers"> What the other side can do. </param>
    internal static double GetChance(List<ChessLine> answers)
    {
        return Traps.GetChance(answers.Select(answer => ((double)answer.Looks, (double)answer.Value)));
    }

    /// <summary> Chooses the place of a move in the list. </summary>
    internal static int Choose(ChessPosition position, List<ChessLine> choices, List<double> chances, PlayStyle style)
    {
        var score = choices[0].Score;
        // Once the game is won, only the end of it counts.
        var weight = score > 2 * Winning ? 0 : style == PlayStyle.AllOut ? 2 : 1;
        return Enumerable.Range(0, choices.Count).MaxBy(index => chances[index] + weight * GetSharpness(position, choices[index], score));
    }

    private static bool IsBack(ChessPosition position, ChessLine line, IReadOnlyCollection<ulong> earlier)
    {
        var next = new ChessPosition(position);
        next.TryMove(line.Moves[0], out _);
        return earlier.Contains(next.Key);
    }

    /// <summary> How much attack there is in a way to go on, in about the same measure as the score. </summary>
    private static int GetSharpness(ChessPosition position, ChessLine line, int score)
    {
        var side = position.Side;
        var current = new ChessPosition(position);
        var (startForce, startOwn, startTheirs) = (GetForce(position, side), GetMaterial(position, side), GetMaterial(position, -side));
        var (checks, offered, count) = (0, 0, 0);
        foreach (var move in line.Moves.Take(LookedAhead))
        {
            if (!current.TryMove(move, out _))
                break;

            count++;
            if (current.Side == side)
                // What the other side could take for now, and has to pay for later.
                offered = Math.Max(offered, startOwn - GetMaterial(current, side) - (startTheirs - GetMaterial(current, -side)));
            else if (current.IsCheck)
                checks++;
        }

        if (count == 0)
            return 0;

        var result = (GetForce(current, side) - startForce) * 2 + checks * 12 + Math.Min(offered, 500) / 8;
        // With fewer pieces there is less to attack with. That only helps if the game is won already.
        if (score < Winning)
            result -= (startOwn - GetMaterial(current, side)) / 25;
        return result;
    }

    private static int GetMaterial(ChessPosition position, int side)
    {
        var sum = 0;
        foreach (var piece in position.Squares)
            if (piece * side > 0)
                sum += Values[piece * side];
        return sum;
    }

    /// <summary> How many own pieces are close to the other king, and how many squares around it they attack. </summary>
    private static int GetForce(ChessPosition position, int side)
    {
        var king = position.Squares.IndexOf(-side * ChessPosition.King);
        var (file, row) = (king & 7, king >> 3);
        var sum = 0;
        for (var square = 0; square < 64; square++)
        {
            var distance = Math.Max(Math.Abs((square & 7) - file), Math.Abs((square >> 3) - row));
            if (position[square] * side > 0)
                sum += Force[position[square] * side] * Math.Max(0, 5 - distance) / 2;
            if (distance <= 1 && position.IsAttacked(square, side))
                sum += 3;
        }

        return sum;
    }
}
