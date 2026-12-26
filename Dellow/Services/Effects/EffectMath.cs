namespace Dellow.Services.Effects;

internal static class EffectMath
{
    private const float Smallest = 1e-6f;

    /// <summary> Keeps how something is turned and where it is. </summary>
    public static Matrix4x4 RemoveScale(Matrix4x4 matrix)
        => Matrix4x4.CreateFromQuaternion(GetTurn(matrix)) with { Translation = matrix.Translation };

    public static Vector3 GetScale(in Matrix4x4 matrix)
        => new(GetRow(matrix, 0).Length(), GetRow(matrix, 1).Length(), GetRow(matrix, 2).Length());

    public static Quaternion GetTurn(in Matrix4x4 matrix)
    {
        var x = Normalize(GetRow(matrix, 0), Vector3.UnitX);
        var y = Normalize(GetRow(matrix, 1) - x * Vector3.Dot(GetRow(matrix, 1), x), Math.Abs(x.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ);
        var z = Vector3.Cross(x, y);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(FromAxes(x, y, z)));
    }

    private static Vector3 GetRow(in Matrix4x4 matrix, int number)
        => new(matrix[number, 0], matrix[number, 1], matrix[number, 2]);

    public static Vector3 Normalize(Vector3 vector, Vector3 missing)
        => vector.LengthSquared() > Smallest * Smallest ? Vector3.Normalize(vector) : missing;

    public static Matrix4x4 FromAxes(Vector3 x, Vector3 y, Vector3 z)
        => new(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);

    /// <summary> Turns around the axes one after the other. </summary>
    /// <param name="order"> The number of the order in the files. </param>
    public static Matrix4x4 Turn(Vector3 angles, int order)
    {
        if (angles == Vector3.Zero)
            return Matrix4x4.Identity;

        var (x, y, z) = (Matrix4x4.CreateRotationX(angles.X), Matrix4x4.CreateRotationY(angles.Y), Matrix4x4.CreateRotationZ(angles.Z));
        return order switch
        {
            0 => x * y * z,
            1 => y * z * x,
            3 => x * z * y,
            4 => y * x * z,
            5 => z * y * x,
            _ => z * x * y
        };
    }

    /// <param name="order"> The number of the order in the files. </param>
    public static Matrix4x4 Combine(Vector3 scale, in Matrix4x4 turn, Vector3 place, int order)
    {
        var (size, moved) = (Matrix4x4.CreateScale(scale), Matrix4x4.CreateTranslation(place));
        return order switch
        {
            1 => moved * size * turn,
            2 => turn * moved * size,
            3 => moved * turn * size,
            4 => size * moved * turn,
            5 => turn * size * moved,
            _ => size * turn * moved
        };
    }
}
