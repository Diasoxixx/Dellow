namespace Dellow.Common;

/// <summary> Sorts names as people do: "Look 2" comes before "Look 10". Upper and lower case are the same. </summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    private NaturalComparer()
    {
    }

    public int Compare(string? x, string? y)
    {
        var first = x ?? string.Empty;
        var second = y ?? string.Empty;
        var (i, j) = (0, 0);
        while (i < first.Length && j < second.Length)
        {
            if (char.IsAsciiDigit(first[i]) && char.IsAsciiDigit(second[j]))
            {
                var number = ReadNumber(first, ref i);
                var otherNumber = ReadNumber(second, ref j);
                // Numbers can be too long for any type. Without zeros at the start, a longer one is always larger.
                var difference = number.Length != otherNumber.Length
                    ? number.Length - otherNumber.Length
                    : number.SequenceCompareTo(otherNumber);
                if (difference != 0)
                    return difference;
                continue;
            }

            var letters = char.ToUpperInvariant(first[i++]).CompareTo(char.ToUpperInvariant(second[j++]));
            if (letters != 0)
                return letters;
        }

        var rest = (first.Length - i).CompareTo(second.Length - j);
        // Such as "1" and "01".
        return rest != 0 ? rest : StringComparer.OrdinalIgnoreCase.Compare(first, second);
    }

    private static ReadOnlySpan<char> ReadNumber(string text, ref int index)
    {
        var start = index;
        while (index < text.Length && char.IsAsciiDigit(text[index]))
            ++index;
        return text.AsSpan(start, index - start).TrimStart('0');
    }
}
