using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Dellow.Services.BoardGames;

/// <summary>
/// A chess program that runs next to the game, and is talked to in UCI, the language that chess programs share. Only one search at
/// a time. It can be disposed from any thread, which also ends a search.
/// </summary>
public sealed class UciEngine : IDisposable
{
    private const int MemoryMegabytes = 128;
    private static readonly TimeSpan StartTime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ExtraTime = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    /// <summary> What the program says. Null once it has ended. </summary>
    private readonly BlockingCollection<string?> _lines = new();
    private int _disposed;
    private int _lineCount = 1;

    /// <summary> Starts the program and waits until it is ready. </summary>
    public UciEngine(string path)
    {
        _process = new Process
        {
            StartInfo = new ProcessStartInfo(path)
            {
                WorkingDirectory = Path.GetDirectoryName(path),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            }
        };
        _process.OutputDataReceived += (_, line) => _lines.Add(line.Data);
        try
        {
            _process.Start();
            // The game comes first.
            _process.PriorityClass = ProcessPriorityClass.BelowNormal;
            _process.BeginOutputReadLine();
            Send("uci");
            WaitFor("uciok", StartTime, CancellationToken.None);
            Send($"setoption name Threads value {Math.Clamp(Environment.ProcessorCount / 4, 1, 4)}");
            Send($"setoption name Hash value {MemoryMegabytes}");
            Send("isready");
            WaitFor("readyok", StartTime, CancellationToken.None);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary> Whether it can still be used. </summary>
    public bool IsRunning
    {
        get
        {
            try
            {
                return Volatile.Read(ref _disposed) == 0 && !_process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary> Finds the best move for a way to play, or null if there is none. </summary>
    /// <param name="memory"> If there is one, a lost game is played for a draw. </param>
    public ChessHint? FindBestMove(ChessHistory game, PlayStyle style, TimeSpan time, CancellationToken token, SearchMemory? memory = null)
    {
        var position = game.Position;
        if (memory != null)
        {
            if (ChessRescue.Find(game, (next, count, searchTime) => Search(next, count, searchTime, token), time, memory, token) is { } rescue)
                return rescue;
            time *= 1 - ChessRescue.FirstLook;
        }

        // There is nothing to choose, so a short look is enough to tell how the game stands.
        if (position.FindLegalMoves().Count == 1)
            (style, time) = (PlayStyle.Normal, TimeSpan.FromSeconds(Math.Min(0.3, time.TotalSeconds)));
        if (style == PlayStyle.Normal)
            return Search(game, 1, time, token) is [var best, ..] ? best.ToHint() : null;

        var lines = Search(game, ChessAttack.LineCount, time * ChessAttack.FirstLook, token);
        var choices = ChessAttack.FindChoices(game, lines, style);
        if (choices.Count < 2)
            return choices is [var only] ? only.ToHint() : null;

        // How hard it is to find a good answer to each of them.
        var timeForEach = time * (1 - ChessAttack.FirstLook) / choices.Count;
        var chances = choices
            .Select(choice => ChessAttack.GetChance(Search(game.GoOn(choice.Moves[0]), ChessAttack.AnswerCount, timeForEach, token))).ToList();
        return choices[ChessAttack.Choose(position, choices, chances, style)].ToHint() with { BestScore = lines[0].Score };
    }

    /// <summary> Finds the best moves, the very best one first. Empty if there is none. </summary>
    public List<ChessMove> FindBestMoves(ChessHistory game, int count, TimeSpan time, CancellationToken token)
        => Search(game, count, time, token).Select(line => line.Moves[0]).ToList();

    /// <summary> The same with what the program says about them. </summary>
    private List<ChessLine> Search(ChessHistory game, int lineCount, TimeSpan time, CancellationToken token)
    {
        var position = game.Position;
        var moves = position.FindLegalMoves();
        if (moves.Count == 0)
            return [];

        token.ThrowIfCancellationRequested();
        if (lineCount != _lineCount)
            Send($"setoption name MultiPV value {lineCount}");
        _lineCount = lineCount;
        Send(game.ToUci());
        Send(string.Create(CultureInfo.InvariantCulture, $"go movetime {Math.Max(1, (int)time.TotalMilliseconds)}"));
        var lines = new ChessLine?[lineCount];
        var looks = new Dictionary<ChessMove, int>();
        var isStopped = false;
        var deadline = Stopwatch.GetTimestamp() + (long)((time + ExtraTime).TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            string answer;
            try
            {
                answer = Read(deadline, token);
            }
            catch (OperationCanceledException)
            {
                // Its answer to this search must not be taken for the one to the next.
                try
                {
                    Send("stop");
                    WaitFor("bestmove", ExtraTime, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    PluginLog.Verbose($"The chess program did not stop its search, so it is ended: {ex.Message}");
                    Dispose();
                }

                throw;
            }

            var words = answer.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is ["bestmove", var name, ..])
            {
                var move = moves.FirstOrDefault(move => move.ToUci() == name);
                if (move == default)
                    throw new InvalidDataException($"The chess program chose {name}, which is not possible.");

                // While a round is not complete, a move can be in the list twice, or the best one is not the first yet.
                var found = lines.OfType<ChessLine>().DistinctBy(line => line.Moves[0])
                    .Select(line => line with { Looks = looks[line.Moves[0]] }).ToList();
                var best = found.Find(line => line.Moves[0] == move) ?? new ChessLine([move], found is [var first, ..] ? first.Score : 0, null, 0);
                found.Remove(best);
                return [best, ..found];
            }

            // Scores with a bound are only a first guess.
            if (words is not ["info", ..] || words.Contains("lowerbound") || words.Contains("upperbound"))
                continue;

            var scoreIndex = Array.IndexOf(words, "score");
            if (scoreIndex < 0 || scoreIndex + 2 >= words.Length || !TryRead(words[scoreIndex + 2], out var value))
                continue;

            var place = ReadAfter(words, "multipv") ?? 1;
            var ahead = ReadMoves(position, moves, words);
            if (place < 1 || place > lineCount || ahead.Count == 0)
                continue;

            var isMate = words[scoreIndex + 1] == "mate";
            var line = new ChessLine(ahead, isMate ? 0 : value, isMate ? value : null, ReadAfter(words, "depth") ?? 0);
            lines[place - 1] = line;
            if (line.Depth <= ChessAttack.ShortLook)
                looks[ahead[0]] = line.Value;
            else
                looks.TryAdd(ahead[0], line.Value);

            // A shorter win will not be found anymore.
            if (!isStopped && place == 1 && line.MateIn is > 0 and var win && line.Depth >= 2 * win + 6)
            {
                isStopped = true;
                Send("stop");
            }
        }
    }

    private static int? ReadAfter(string[] words, string name)
        => Array.IndexOf(words, name) is >= 0 and var index && index + 1 < words.Length && TryRead(words[index + 1], out var value)
            ? value
            : null;

    /// <summary> Reads the moves that the program expects. They end at the first one that is not possible. </summary>
    private static List<ChessMove> ReadMoves(ChessPosition position, List<ChessMove> moves, string[] words)
    {
        var result = new List<ChessMove>();
        var start = Array.IndexOf(words, "pv");
        if (start < 0)
            return result;

        var current = new ChessPosition(position);
        foreach (var name in words.Skip(start + 1).Take(ChessAttack.LookedAhead))
        {
            var move = (result.Count == 0 ? moves : current.FindLegalMoves()).FirstOrDefault(move => move.ToUci() == name);
            if (move == default)
                break;

            result.Add(move);
            current.TryMove(move, out _);
        }

        return result;
    }

    private static bool TryRead(string text, out int value)
        => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    private void Send(string line)
    {
        _process.StandardInput.WriteLine(line);
        _process.StandardInput.Flush();
    }

    private void WaitFor(string start, TimeSpan time, CancellationToken token)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
        while (!Read(deadline, token).StartsWith(start, StringComparison.Ordinal))
        {
        }
    }

    private string Read(long deadline, CancellationToken token)
    {
        var left = Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
        if (!_lines.TryTake(out var line, (int)left, token))
            throw new TimeoutException("The chess program does not answer.");

        return line ?? throw new IOException("The chess program has ended.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _process.Kill();
        }
        catch (Exception ex)
        {
            // It did not start, or has ended already.
            PluginLog.Verbose($"The chess program could not be ended: {ex.Message}");
        }

        // Whoever still waits for an answer.
        _lines.Add(null);
        _process.Dispose();
    }
}
