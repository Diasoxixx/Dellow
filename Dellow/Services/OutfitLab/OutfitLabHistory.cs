using System.Diagnostics.CodeAnalysis;

namespace Dellow.Services.OutfitLab;

/// <summary> What was picked for an outfit before every change, to go back and forth between them. </summary>
public sealed class OutfitLabHistory
{
    private const int MaximumSteps = 100;
    private List<List<OutfitLabChoice>> _before = [];
    private List<List<OutfitLabChoice>> _after = [];

    public bool CanUndo => _before.Count > 0;
    public bool CanRedo => _after.Count > 0;

    /// <param name="current"> What was picked until now. </param>
    public void Add(List<OutfitLabChoice> current)
    {
        _before.Add(current);
        if (_before.Count > MaximumSteps)
            _before.RemoveAt(0);
        _after.Clear();
    }

    public bool TryUndo(List<OutfitLabChoice> current, [NotNullWhen(true)] out List<OutfitLabChoice>? choices)
        => TryStep(_before, _after, current, out choices);

    public bool TryRedo(List<OutfitLabChoice> current, [NotNullWhen(true)] out List<OutfitLabChoice>? choices)
        => TryStep(_after, _before, current, out choices);

    public void Clear()
    {
        _before.Clear();
        _after.Clear();
    }

    /// <summary> Changes every step after looks got another name or were deleted. </summary>
    /// <param name="current"> What is picked after that change. Steps that lead nowhere new are dropped. </param>
    public void Update(List<OutfitLabChoice> current, Func<List<OutfitLabChoice>, List<OutfitLabChoice>> update)
    {
        _before = Convert(_before);
        _after = Convert(_after);
        return;

        List<List<OutfitLabChoice>> Convert(List<List<OutfitLabChoice>> steps)
        {
            // From the one that is next to the current choices, which is the last one.
            var result = new List<List<OutfitLabChoice>>();
            var neighbor = current;
            foreach (var step in Enumerable.Reverse(steps).Select(update))
                if (!step.SequenceEqual(neighbor))
                    result.Add(neighbor = step);
            result.Reverse();
            return result;
        }
    }

    private static bool TryStep(List<List<OutfitLabChoice>> from, List<List<OutfitLabChoice>> to,
        List<OutfitLabChoice> current, [NotNullWhen(true)] out List<OutfitLabChoice>? choices)
    {
        choices = null;
        if (from.Count == 0)
            return false;

        choices = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(current);
        return true;
    }
}
