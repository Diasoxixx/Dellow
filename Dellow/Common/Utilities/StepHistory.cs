using System.Diagnostics.CodeAnalysis;

namespace Dellow.Common.Utilities;

/// <summary> What something was before every change, to go back and forth between them. </summary>
/// <param name="areSame"> Whether two steps look the same to the user. </param>
public sealed class StepHistory<T>(Func<T, T, bool> areSame) where T : class
{
    private const int MaximumSteps = 100;
    private List<T> _before = [];
    private List<T> _after = [];

    public bool CanUndo => _before.Count > 0;
    public bool CanRedo => _after.Count > 0;

    /// <param name="current"> What it was until now. </param>
    public void Add(T current)
    {
        _before.Add(current);
        if (_before.Count > MaximumSteps)
            _before.RemoveAt(0);
        _after.Clear();
    }

    public bool TryUndo(T current, [NotNullWhen(true)] out T? step)
        => TryStep(_before, _after, current, out step);

    public bool TryRedo(T current, [NotNullWhen(true)] out T? step)
        => TryStep(_after, _before, current, out step);

    public void Clear()
    {
        _before.Clear();
        _after.Clear();
    }

    /// <summary> Changes every step, for example after something that they need is gone. </summary>
    /// <param name="current"> What it is after that change. Steps that lead nowhere new are dropped. </param>
    public void Update(T current, Func<T, T> update)
    {
        _before = Convert(_before);
        _after = Convert(_after);
        return;

        List<T> Convert(List<T> steps)
        {
            // From the one that is next to the current one, which is the last one.
            var result = new List<T>();
            var neighbor = current;
            foreach (var step in Enumerable.Reverse(steps).Select(update))
                if (!areSame(step, neighbor))
                    result.Add(neighbor = step);
            result.Reverse();
            return result;
        }
    }

    private static bool TryStep(List<T> from, List<T> to, T current, [NotNullWhen(true)] out T? step)
    {
        step = null;
        if (from.Count == 0)
            return false;

        step = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(current);
        return true;
    }
}
