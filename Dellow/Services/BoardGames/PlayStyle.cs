namespace Dellow.Services.BoardGames;

/// <summary> How chess and checkers are played. </summary>
public enum PlayStyle
{
    /// <summary> Always the best move. </summary>
    Normal,
    /// <summary> The sharpest of the moves that are about as good as the best one. </summary>
    Aggressive,
    /// <summary> Takes risks, and gives up more for an attack. </summary>
    AllOut,
    /// <summary> Plays badly on purpose. </summary>
    Beginner
}

/// <summary> A trap is a move after which an answer that looks good is a mistake. </summary>
internal static class Traps
{
    /// <summary> How easily somebody plays something that does not look like the best answer, in hundredths of a pawn or man. </summary>
    private const double Doubt = 60;

    /// <summary> How a move turns out on average against somebody who plays what looks good at first. </summary>
    /// <param name="answers"> How good each answer looks, and how good it really is, both for the side that answers. </param>
    /// <returns> The value for the side that made the move. 0 if there is no answer. </returns>
    public static double GetChance(IEnumerable<(double Looks, double Value)> answers)
    {
        var all = answers.ToList();
        if (all.Count == 0)
            return 0;

        var best = all.Max(answer => answer.Looks);
        var (sum, weights) = (0.0, 0.0);
        foreach (var (looks, value) in all)
        {
            var weight = Math.Exp((looks - best) / Doubt);
            sum -= value * weight;
            weights += weight;
        }

        return sum / weights;
    }
}
