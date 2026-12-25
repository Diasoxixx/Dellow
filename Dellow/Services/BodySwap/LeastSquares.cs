namespace Dellow.Services.BodySwap;

/// <summary> Finds the function that comes closest to some known values. </summary>
/// <param name="matrix"> Empty room for the square of the number of its parts. </param>
/// <param name="values"> Empty room for the number of its parts. </param>
internal ref struct LeastSquares(Span<double> matrix, Span<Vector3> values)
{
    private readonly Span<double> _matrix = matrix;
    private readonly Span<Vector3> _values = values;
    private double _total;

    /// <param name="row"> The parts of the function at this place. The first one has to be one. </param>
    public void Add(ReadOnlySpan<float> row, Vector3 value, float weight)
    {
        _total += weight;
        for (var i = 0; i < row.Length; ++i)
        {
            var share = (double)row[i] * weight;
            _values[i] += value * (float)share;
            for (var j = i; j < row.Length; ++j)
                _matrix[i * row.Length + j] += share * row[j];
        }
    }

    /// <param name="damping"> How much each part is kept small where the values do not say much about it. </param>
    /// <param name="result"> How much there is of each part. The first one is the value at the place that all rows are relative to. </param>
    public readonly void Solve(ReadOnlySpan<float> damping, Span<Vector3> result)
    {
        var size = damping.Length;
        for (var i = 0; i < size; ++i)
            _matrix[i * size + i] += damping[i] * _total;

        // Removes the last part from the others first, until only the first one is left. Then the way back finds the rest.
        for (var i = size - 1; i > 0; --i)
            for (var j = 0; j < i; ++j)
            {
                var factor = _matrix[j * size + i] / _matrix[i * size + i];
                _values[j] -= _values[i] * (float)factor;
                for (var k = j; k < i; ++k)
                    _matrix[j * size + k] -= factor * _matrix[k * size + i];
            }

        for (var i = 0; i < result.Length; ++i)
        {
            var value = _values[i];
            for (var j = 0; j < i; ++j)
                value -= result[j] * (float)_matrix[j * size + i];
            result[i] = value / (float)_matrix[i * size + i];
        }
    }
}
