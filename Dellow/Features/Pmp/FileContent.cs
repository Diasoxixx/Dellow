namespace Dellow.Features.Pmp;

internal static class FileContent
{
    public static bool IsSame(string left, string right)
    {
        var (leftInfo, rightInfo) = (new FileInfo(left), new FileInfo(right));
        if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length)
            return false;

        using var leftStream = leftInfo.OpenRead();
        using var rightStream = rightInfo.OpenRead();
        var (leftBuffer, rightBuffer) = (new byte[81920], new byte[81920]);
        while (true)
        {
            var count = leftStream.ReadAtLeast(leftBuffer, leftBuffer.Length, false);
            if (rightStream.ReadAtLeast(rightBuffer, rightBuffer.Length, false) != count
                || !leftBuffer.AsSpan(0, count).SequenceEqual(rightBuffer.AsSpan(0, count)))
                return false;
            if (count < leftBuffer.Length)
                return true;
        }
    }
}
