namespace Dellow.Services.BoardGames;

/// <summary>
/// Finds out how good the other player is, from how much their moves gave away. Risks only make sense against somebody who makes
/// mistakes.
/// </summary>
public sealed class OtherPlayer
{
    private const int NeededMoves = 5;
    private const int CountedMoves = 10;
    /// <summary> One very bad move says no more than a bad one. </summary>
    private const int LargestMistake = 300;
    private const int StrongMistake = 25;
    private const int Won = 300;
    private const int Decided = 700;

    private readonly List<int> _mistakes = [];
    private ulong _expected;
    private int _moveCount = -2;
    private int _score;

    /// <summary> What a move gives away on average, in hundredths of a pawn. Null as long as too few were seen. </summary>
    public double? AverageMistake
        => _mistakes.Count < NeededMoves ? null : _mistakes.TakeLast(CountedMoves).Average();

    /// <summary> Whether they play too well for risks. </summary>
    public bool IsStrong
        => AverageMistake < StrongMistake;

    /// <summary> Which way to play makes sense now. A game that is won ends the soonest with the best moves, unless it should be played badly. </summary>
    /// <param name="wanted"> What the user has chosen. </param>
    public PlayStyle Choose(PlayStyle wanted)
        => wanted != PlayStyle.Beginner && (IsStrong || _score > Won) ? PlayStyle.Normal : wanted;

    /// <summary> Has to be told about each hint. </summary>
    /// <param name="moveCount"> How many moves were made before it. </param>
    /// <param name="before"> The position before the last move of the other player, or 0 if it is not known. </param>
    public void Learn(int moveCount, BoardHint hint, ulong before)
    {
        // Only if the user made the move of the last hint, its score can be compared. Once a game is as good as decided, the scores say
        // nothing anymore about how good a move is.
        if (moveCount == _moveCount + 2 && before == _expected && Math.Abs(_score) < Decided)
            _mistakes.Add(Math.Clamp(hint.BestScore - _score, 0, LargestMistake));
        (_moveCount, _score, _expected) = (moveCount, hint.Score, hint.NextKey);
    }

    public void Forget()
    {
        _mistakes.Clear();
        _moveCount = -2;
        _score = 0;
    }
}
