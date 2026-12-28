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

    /// <summary> Finds the best move, or null if there is none. </summary>
    public ChessHint? FindBestMove(ChessPosition position, TimeSpan time, CancellationToken token)
    {
        var moves = position.FindLegalMoves();
        if (moves.Count == 0)
            return null;

        token.ThrowIfCancellationRequested();
        Send($"position fen {position.ToFen()}");
        Send(string.Create(CultureInfo.InvariantCulture, $"go movetime {(int)time.TotalMilliseconds}"));
        var (score, mate, depth) = (0, (int?)null, 0);
        var deadline = Stopwatch.GetTimestamp() + (long)((time + ExtraTime).TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            string line;
            try
            {
                line = Read(deadline, token);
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

            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is ["bestmove", var name, ..])
            {
                var move = moves.FirstOrDefault(move => move.ToUci() == name);
                return move == default
                    ? throw new InvalidDataException($"The chess program chose {name}, which is not possible.")
                    : new ChessHint(move, score, mate, depth);
            }

            // Scores with a bound are only a first guess.
            if (words is not ["info", ..] || words.Contains("lowerbound") || words.Contains("upperbound"))
                continue;

            var scoreIndex = Array.IndexOf(words, "score");
            if (scoreIndex < 0 || scoreIndex + 2 >= words.Length || !TryRead(words[scoreIndex + 2], out var value))
                continue;

            var isMate = words[scoreIndex + 1] == "mate";
            score = isMate ? 0 : value;
            mate = isMate ? value : null;
            if (Array.IndexOf(words, "depth") is >= 0 and var depthIndex && depthIndex + 1 < words.Length && TryRead(words[depthIndex + 1], out var newDepth))
                depth = newDepth;
        }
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
