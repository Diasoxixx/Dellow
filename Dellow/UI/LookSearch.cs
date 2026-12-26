namespace Dellow.UI;

/// <summary> Finds looks by words about them, such as their clothes. Reads those words the first time they are needed. </summary>
/// <param name="describe"> Gets the words about a look from its Glamourer design. Not called on the main thread. </param>
internal sealed class LookSearch(Dellow dellow, Func<string, Task<string>> describe)
{
    // The first ones can be found while the others are still being read.
    private const int BatchSize = 20;

    private readonly Dictionary<string, (DateTime Changed, string Words)> _words = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Whether some looks can not be found by their clothes yet. </summary>
    public bool IsReading { get; private set; }

    /// <summary> Whether all words of the search are in the name or in what is known about the look. </summary>
    public bool IsMatch(string search, string key, string name)
    {
        if (name.Contains(search, StringComparison.OrdinalIgnoreCase))
            return true;

        var words = _words.GetValueOrDefault(key).Words ?? string.Empty;
        return HasAllWords($"{name}\n{words}", search);
    }

    /// <summary> Whether a text has every word of a search, in any order, and none of those with a minus in front. </summary>
    public static bool HasAllWords(string text, string search)
        => Array.TrueForAll(search.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            word => word[0] == '-'
                // Only the minus is there until the word is typed.
                ? word.Length == 1 || !text.Contains(word[1..], StringComparison.OrdinalIgnoreCase)
                : text.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary> Reads the looks that are new or have changed. Has to be called on the main thread. </summary>
    public void Read<T>(IEnumerable<T> looks, Func<T, (string Key, DateTime Changed)> identify, Func<T, Task<string?>> getDesign,
        Func<T, Task<string>>? getOtherWords = null)
    {
        if (IsReading)
            return;

        var unread = looks.Select(look => (Look: look, Id: identify(look)))
            .Where(item => !_words.TryGetValue(item.Id.Key, out var known) || known.Changed != item.Id.Changed).ToArray();
        if (unread.Length == 0)
            return;

        IsReading = true;
        dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                foreach (var batch in unread.Chunk(BatchSize))
                {
                    var found = new List<(string Key, DateTime Changed, string Words)>();
                    foreach (var (look, (key, changed)) in batch)
                    {
                        var words = string.Empty;
                        try
                        {
                            // First, so that they are also known if something is wrong with the clothes.
                            if (getOtherWords != null)
                                words = await getOtherWords(look).ConfigureAwait(false);
                            if (await getDesign(look).ConfigureAwait(false) is { Length: > 0 } design)
                                words = $"{words}\n{await describe(design).ConfigureAwait(false)}";
                        }
                        catch (Exception ex)
                        {
                            PluginLog.Debug($"The clothes of '{key}' could not be read for the search: {ex.Message}");
                        }

                        found.Add((key, changed, words));
                    }

                    dellow.QueueAction(() =>
                    {
                        foreach (var (key, changed, words) in found)
                            _words[key] = (changed, words);
                    });
                }
            }
            finally
            {
                dellow.QueueAction(() => IsReading = false);
            }
        });
    }
}
