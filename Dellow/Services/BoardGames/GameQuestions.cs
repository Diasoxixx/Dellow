using System.Text.RegularExpressions;

namespace Dellow.Services.BoardGames;

/// <param name="Move"> The move that it is about, or null. </param>
public sealed record GameAnswer(string Text, ReviewedMove? Move = null);

/// <summary>
/// Answers questions about a game that is over. It looks for words that it knows, and everything that it says comes from the moves.
/// Nothing is sent anywhere.
/// </summary>
public static partial class GameQuestions
{
    public const string Summary = "Give me a summary";
    public const string WorstMistake = "What was my worst mistake?";
    public const string BestMove = "What was my best move?";
    public const string TheirMistake = "What was their worst mistake?";
    public const string Advice = "How can I play better?";

    private static readonly string[] Parts = ["beginning", "middle", "end"];
    private static readonly string[] Pieces = ["queen", "rook", "bishop", "knight", "pawn", "piece", "king"];

    /// <summary> Questions to choose from. </summary>
    public static string[] Suggest(GameReview review)
        => [Summary, AskWhy(review), WorstMistake, BestMove, TheirMistake, Advice];

    private static string AskWhy(GameReview review)
        => review.Result switch
        {
            GameResult.Won => "Why did I win?",
            GameResult.Lost => "Why did I lose?",
            _ => "What was the turning point?"
        };

    /// <param name="shown"> The move that the user looks at, or null. </param>
    public static GameAnswer Answer(GameReview review, string question, ReviewedMove? shown)
    {
        if (review.Moves.Count == 0)
            return new GameAnswer("Too little of this game was seen to say something about it.");

        var words = Words().Matches(question.ToLowerInvariant()).Select(match => match.Value).ToHashSet();
        var isTheirs = Has("they", "their", "them", "theirs", "opponent", "opponents", "enemy", "he", "she", "his", "her");
        if (words.FirstOrDefault(word => char.IsAsciiDigit(word[0]) && word.All(char.IsAsciiDigit)) is { } digits)
            return AnswerNumber(review, digits, isTheirs);

        // "When did I lose my queen?"
        if (Pieces.FirstOrDefault(piece => words.Contains(piece) || words.Contains($"{piece}s")) is { } wanted && Has("lose", "lost", "losing", "take", "took", "taken", "capture", "captured", "gone", "win", "won"))
            // All pieces are the same in checkers, or nearly.
            return AnswerTaken(review, review.IsChess ? wanted : "piece", Has("my", "mine") || !isTheirs && Has("lose", "lost", "losing", "gone"));
        if (shown != null && Has("this", "that", "here", "instead", "should"))
            return new GameAnswer(Describe(review, shown), shown);
        if (Has("better", "improve", "improving", "learn", "tip", "tips", "advice", "next", "practice"))
            return Advise(review);
        if (Has("opening", "start", "beginning"))
            return DescribePart(review, 0);
        if (Has("middle", "middlegame"))
            return DescribePart(review, 1);
        if (Has("endgame", "ending", "end"))
            return DescribePart(review, 2);
        if (Has("mistake", "mistakes", "worst", "wrong", "bad", "blunder", "blunders", "error", "errors", "instead", "should"))
            return DescribeWorst(review, !isTheirs);
        if (Has("best", "good", "great", "brilliant", "strongest"))
            return DescribeBest(review, !isTheirs);
        if (Has("why", "lose", "lost", "win", "won", "turning", "decided", "decide", "point", "moment"))
            return DescribeTurn(review);
        return Has("summary", "summarize", "happened", "happen", "overview", "accuracy", "who", "play", "played", "game", "how")
            ? Summarize(review)
            : new GameAnswer("I did not understand that. You can ask why you won or lost, about mistakes, the best move, the beginning, middle or end, "
                             + $"a certain move such as \"move 12\", {(review.IsChess ? "when you lost a piece such as the queen, " : string.Empty)}or how to play better.");

        bool Has(params ReadOnlySpan<string> wantedWords)
        {
            foreach (var word in wantedWords)
                if (words.Contains(word))
                    return true;
            return false;
        }
    }

    public static string DescribeResult(GameReview review)
    {
        var how = review.HowItEnded.Length == 0 ? string.Empty : $" {review.HowItEnded}";
        return review.Result switch
        {
            GameResult.Won => $"You won{how}",
            GameResult.Lost => $"They won{how}",
            GameResult.Drawn => $"It was a draw{how}",
            _ => "The game ended early"
        };
    }

    private static GameAnswer Summarize(GameReview review)
    {
        var parts = new List<string> { $"{DescribeResult(review)}." };
        if (review.Result == GameResult.Open)
            parts.Add($"At the end, {DescribeChance(review.Moves[^1].After)}.");
        if (!review.IsWhole)
            parts.Add("The hints were opened later, so the first moves are missing here.");
        parts.Add($"Your moves were {review.GetAccuracy(true):P0} accurate, and theirs {review.GetAccuracy(false):P0}.");
        parts.Add($"You made {DescribeMistakes(review, true)}. They made {DescribeMistakes(review, false)}.");
        var turn = FindTurn(review);
        parts.Add(turn == null ? "No single move decided the game." : $"The turning point was move {turn.Number}: {Describe(review, turn, false)}");
        return new GameAnswer(string.Join(' ', parts), turn);
    }

    private static string DescribeChance(float chance)
        => chance switch
        {
            > 0.85f => "you were winning",
            > 0.6f => "you were ahead",
            < 0.15f => "you were losing",
            < 0.4f => "you were behind",
            _ => "the game was even"
        };

    private static string DescribeMistakes(GameReview review, bool isOwn)
    {
        var parts = new[] { (MoveQuality.BigMistake, "big mistake"), (MoveQuality.Mistake, "mistake"), (MoveQuality.SmallMistake, "small mistake") }
            .Select(kind => (Count: review.Count(isOwn, kind.Item1), Name: kind.Item2)).Where(kind => kind.Count > 0)
            .Select(kind => $"{kind.Count} {kind.Name}{(kind.Count == 1 ? string.Empty : "s")}").ToArray();
        return parts.Length switch
        {
            0 => "no mistakes",
            1 => parts[0],
            _ => $"{string.Join(", ", parts[..^1])} and {parts[^1]}"
        };
    }

    /// <summary> The move that changed the most, made by the side that did worse in the end. </summary>
    private static ReviewedMove? FindTurn(GameReview review)
    {
        var moves = review.Result switch
        {
            GameResult.Won => review.Moves.Where(move => !move.IsOwn),
            GameResult.Lost => review.Moves.Where(move => move.IsOwn),
            _ => review.Moves
        };
        return FindWorst(moves);
    }

    private static ReviewedMove? FindWorst(IEnumerable<ReviewedMove> moves)
        => moves.Where(move => move.Quality != MoveQuality.Good).MaxBy(move => move.Loss);

    private static GameAnswer DescribeTurn(GameReview review)
    {
        if (FindTurn(review) is not { } turn)
            return new GameAnswer("No single move decided the game. It went in one direction slowly, with many moves that were only a little worse than the best ones.");

        var start = review.Result switch
        {
            GameResult.Won => "You won mostly because of a mistake by them.",
            GameResult.Lost => "You lost mostly because of this move.",
            _ => "This move changed the most."
        };
        return new GameAnswer($"{start} {Describe(review, turn)}", turn);
    }

    private static GameAnswer DescribeWorst(GameReview review, bool isOwn)
        => FindWorst(review.Moves.Where(move => move.IsOwn == isOwn)) is { } worst
            ? new GameAnswer(Describe(review, worst), worst)
            : new GameAnswer(isOwn ? "You made no real mistake in this game. Well played!" : "They made no real mistake in this game.");

    private static GameAnswer DescribeBest(GameReview review, bool isOwn)
    {
        // The best moment is the right answer to a mistake, and the larger that was, the better.
        var moves = review.Moves;
        var (best, gift) = ((ReviewedMove?)null, 0f);
        for (var index = 0; index < moves.Count; index++)
            if (moves[index] is var move && move.IsOwn == isOwn && move.IsBest && (index > 0 && moves[index - 1].IsOwn != isOwn ? moves[index - 1].Loss : 0f) is var given
                && (best == null || given > gift))
                (best, gift) = (move, given);
        if (best == null)
            return new GameAnswer($"{(isOwn ? "You" : "They")} did not find the very best move in this game, but {review.Moves.Count(move => move.IsOwn == isOwn && move.Quality == MoveQuality.Good)} moves were good.");
        return new GameAnswer(gift >= 0.07f
            ? $"{Describe(review, best)} {(isOwn ? "They had just made a mistake, and you used it." : "You had just made a mistake, and they used it.")}"
            : Describe(review, best), best);
    }

    private static GameAnswer DescribePart(GameReview review, int part)
    {
        var moves = review.Moves.Where(move => review.GetPart(move) == part).ToArray();
        if (moves.Length == 0)
            return new GameAnswer($"The game had no {Parts[part]}{(part == 2 ? ", because there were still many pieces on the board" : string.Empty)}.");

        var worst = FindWorst(moves.Where(move => move.IsOwn));
        var text = $"In the {Parts[part]}, your chance went from {moves[0].Before:P0} to {moves[^1].After:P0}.";
        return worst == null
            ? new GameAnswer($"{text} You made no real mistake there.", moves[0])
            : new GameAnswer($"{text} Your worst move there: {Lower(Describe(review, worst))}", worst);
    }

    private static GameAnswer Advise(GameReview review)
    {
        var mistakes = review.Moves.Where(move => move is { IsOwn: true, Quality: not MoveQuality.Good }).ToArray();
        if (mistakes.Length == 0)
            return new GameAnswer("You made no real mistake in this game, so just keep playing like this.");

        var hanging = mistakes.Where(move => move.Reply is { } reply && IsTaking(reply)).ToArray();
        var missed = mistakes.Where(move => IsTaking(move.Best)).ToArray();
        var parts = new List<string>();
        var example = mistakes.MaxBy(move => move.Loss)!;
        if (hanging.Length > 0 && hanging.Length >= missed.Length)
        {
            parts.Add($"After {Count(hanging.Length)}, they could take something. Before you move, look at which of your pieces they can take then.");
            example = hanging.MaxBy(move => move.Loss)!;
        }

        if (missed.Length > 0)
        {
            parts.Add($"With {Count(missed.Length)}, you missed that you could take something yourself. Look at everything that you can take first.");
            if (parts.Count == 1)
                example = missed.MaxBy(move => move.Loss)!;
        }

        if (parts.Count == 0)
            parts.Add("Your mistakes were not about pieces that could be taken. Think about what they want to do with their last move before you make yours.");
        var worstPart = mistakes.GroupBy(review.GetPart).MaxBy(group => group.Sum(move => move.Loss))!;
        if (mistakes.Length > 2)
            parts.Add($"Most was lost in the {Parts[worstPart.Key]} of the game.");
        parts.Add($"An example: {Lower(Describe(review, example))}");
        return new GameAnswer(string.Join(' ', parts), example);

        string Count(int count)
            => mistakes.Length == 1 ? "your only mistake" : count == mistakes.Length ? count == 2 ? "both of your mistakes" : $"all {count} of your mistakes" : $"{count} of your {mistakes.Length} mistakes";
    }

    private static bool IsTaking(BoardHint hint)
        => hint.Details.Contains("Takes ", StringComparison.Ordinal);

    private static GameAnswer AnswerNumber(GameReview review, string digits, bool isTheirs)
    {
        var moves = int.TryParse(digits, out var number) ? review.Moves.Where(move => move.Number == number).ToArray() : [];
        if (moves.Length == 0)
            return new GameAnswer($"There is no move {digits} here. The game went from move {review.Moves[0].Number} to move {review.Moves[^1].Number}.");

        var move = moves.FirstOrDefault(move => move.IsOwn != isTheirs) ?? moves[0];
        return new GameAnswer(Describe(review, move), move);
    }

    private static GameAnswer AnswerTaken(GameReview review, string piece, bool isOwn)
    {
        var moves = review.Moves.Where(move => move.IsOwn != isOwn && (piece == "piece" ? move.Taken.Length > 0 : move.Taken == piece)).ToArray();
        var (owner, taker) = isOwn ? ("Your", "they") : ("Their", "you");
        if (moves.Length == 0)
            return new GameAnswer(piece == "piece" ? $"Nothing of {(isOwn ? "yours" : "theirs")} was taken." : $"{owner} {piece} was not taken in this game.");

        var first = moves[0];
        var text = moves.Length == 1
            ? $"On move {first.Number}, {taker} took {owner.ToLowerInvariant()} {(review.IsChess ? first.Taken : "piece")} with {Lower(first.Played.Title)}."
            : $"{char.ToUpperInvariant(taker[0])}{taker[1..]} took {owner.ToLowerInvariant()} {(piece == "piece" ? "pieces" : $"{piece}s")} on the moves {string.Join(", ", moves.Select(move => review.IsChess && piece == "piece" ? $"{move.Number} ({move.Taken})" : move.Number.ToString()))}.";
        // What the move before gave away.
        var index = review.Moves.TakeWhile(move => move != first).Count();
        if (moves.Length == 1 && index > 0 && review.Moves[index - 1] is { Quality: not MoveQuality.Good } cause && cause.IsOwn == isOwn)
            return new GameAnswer($"{text} The move before made that possible. {Describe(review, cause)}", cause);
        return new GameAnswer(text, first);
    }

    private static string Lower(string text)
        => text.Length == 0 ? text : $"{char.ToLowerInvariant(text[0])}{text[1..]}";

    /// <param name="withNumber"> Whether to say which move it was. </param>
    public static string Describe(GameReview review, ReviewedMove move, bool withNumber = true)
    {
        var (mover, other) = move.IsOwn ? ("you", "they") : ("they", "you");
        var parts = new List<string> { $"{(withNumber ? $"On move {move.Number}, " : string.Empty)}{mover} played {Lower(move.Played.Title)}." };
        if (withNumber && move.Quality == MoveQuality.Good && move.Played.Explanation is { Why: [var reason, ..] })
            parts.Add(reason.Text);
        if (move.IsBest)
        {
            parts.Add("That was the best move.");
            return string.Join(' ', parts);
        }

        var change = $"your chance went from {move.Before:P0} to {move.After:P0}";
        parts.Add(move.Quality switch
        {
            MoveQuality.Good => "That was a good move.",
            MoveQuality.SmallMistake => $"That was a small mistake, and {change}.",
            MoveQuality.Mistake => $"That was a mistake, and {change}.",
            _ => $"That was a big mistake, and {change}."
        });
        if (move.Quality != MoveQuality.Good && move.Reply is { } reply)
        {
            var next = review.Moves.SkipWhile(known => known != move).Skip(1).FirstOrDefault();
            var hasFound = next is { IsBest: true };
            parts.Add($"It let {(move.IsOwn ? "them" : "you")} answer with {Lower(reply.Title)}{(hasFound ? $", and {other} did" : next == null ? string.Empty : $", but {other} missed that")}.");
            if (reply.Explanation is { Why: [var why, ..] })
                parts.Add(why.Text.StartsWith("It ", StringComparison.Ordinal) ? $"That {why.Text[3..]}" : why.Text);
        }

        parts.Add($"{(move.Quality == MoveQuality.Good ? "A little stronger was" : "Better was")} {Lower(move.Best.Title)}.");
        if (move.Best.Explanation is { Why: [var better, ..] })
            parts.Add(better.Text);
        return string.Join(' ', parts);
    }

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Words();
}
