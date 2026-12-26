namespace Dellow.Services.ClippingFix;

/// <summary>
/// Quickly finds the few triangles of a list that a line can go through, several of them at once. Only leaves out what is
/// clearly somewhere else, so whoever uses it has to look at the rest closely.
/// </summary>
/// <param name="corners"> Three points for each triangle. </param>
/// <param name="largestCount"> How many triangles the longest list has. </param>
internal sealed class TriangleFilter(int[] corners, Vector3[] positions, int largestCount)
{
    // How far next to a triangle still counts, as a share of its size. Covers everything that rounding can change.
    private const float Tolerance = 0.01f;
    private static readonly int Width = Vector<float>.Count;

    // The x of all triangles comes first, then the y and the z.
    private readonly float[] _start = CreateNumbers(largestCount);
    private readonly float[] _first = CreateNumbers(largestCount);
    private readonly float[] _second = CreateNumbers(largestCount);
    private readonly int _size = GetSize(largestCount);
    private int[] _triangles = [];

    /// <summary> Picks the triangles that the next lines are compared with. </summary>
    public void Load(int[] triangles)
    {
        _triangles = triangles;
        for (var i = 0; i < triangles.Length; ++i)
        {
            var corner = triangles[i] * 3;
            var start = positions[corners[corner]];
            Set(_start, i, start);
            Set(_first, i, positions[corners[corner + 1]] - start);
            Set(_second, i, positions[corners[corner + 2]] - start);
        }
    }

    /// <param name="result"> Gets the triangles, in the order of the list. Needs room for all of them. </param>
    /// <returns> How many there are. </returns>
    public int Find(Vector3 position, Vector3 direction, int[] result)
    {
        var (px, py, pz) = (new Vector<float>(position.X), new Vector<float>(position.Y), new Vector<float>(position.Z));
        var (dx, dy, dz) = (new Vector<float>(direction.X), new Vector<float>(direction.Y), new Vector<float>(direction.Z));
        var tolerance = new Vector<float>(Tolerance);
        var count = 0;
        for (var i = 0; i < _triangles.Length; i += Width)
        {
            var (ax, ay, az) = Get(_first, i);
            var (bx, by, bz) = Get(_second, i);
            var (sx, sy, sz) = Get(_start, i);
            var (tx, ty, tz) = (px - sx, py - sy, pz - sz);
            var (cx, cy, cz) = (dy * bz - dz * by, dz * bx - dx * bz, dx * by - dy * bx);
            var determinant = ax * cx + ay * cy + az * cz;
            // Compared without dividing. The sign of the determinant only says which side of the triangle it is.
            var sign = Vector.ConditionalSelect(Vector.LessThan(determinant, Vector<float>.Zero), -Vector<float>.One, Vector<float>.One);
            var size = determinant * sign;
            var border = size * tolerance;
            var u = (tx * cx + ty * cy + tz * cz) * sign;
            var (qx, qy, qz) = (ty * az - tz * ay, tz * ax - tx * az, tx * ay - ty * ax);
            var v = (dx * qx + dy * qy + dz * qz) * sign;
            var isNear = Vector.GreaterThanOrEqual(u, -border) & Vector.GreaterThanOrEqual(v, -border)
                                                               & Vector.LessThanOrEqual(u + v, size + border);
            if (Vector.EqualsAll(isNear, Vector<int>.Zero))
                continue;

            var end = Math.Min(Width, _triangles.Length - i);
            for (var j = 0; j < end; ++j)
                if (isNear[j] != 0)
                    result[count++] = _triangles[i + j];
        }

        return count;
    }

    private void Set(float[] numbers, int index, Vector3 value)
    {
        numbers[index] = value.X;
        numbers[_size + index] = value.Y;
        numbers[_size * 2 + index] = value.Z;
    }

    private (Vector<float> X, Vector<float> Y, Vector<float> Z) Get(float[] numbers, int index)
        => (new Vector<float>(numbers, index), new Vector<float>(numbers, _size + index), new Vector<float>(numbers, _size * 2 + index));

    // What is read at once can reach over the end of the list.
    private static int GetSize(int count)
        => (count + Width - 1) / Width * Width;

    private static float[] CreateNumbers(int count)
        => new float[GetSize(count) * 3];
}
