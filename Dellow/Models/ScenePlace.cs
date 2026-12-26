namespace Dellow.Models;

/// <summary> Where someone in a scene stands, as seen from the own character, so that it works in every place of the game. </summary>
/// <param name="Offset"> The way from the own character. Forward is where that one looks. </param>
/// <param name="Rotation"> How someone is turned, compared with the own character. </param>
public sealed record ScenePlace(Vector3 Offset, Quaternion Rotation)
{
    public static ScenePlace Create(Vector3 ownPosition, Quaternion ownRotation, Vector3 position, Quaternion rotation)
    {
        var back = Quaternion.Inverse(GetHeading(ownRotation));
        return new ScenePlace(Vector3.Transform(position - ownPosition, back), Quaternion.Normalize(back * rotation));
    }

    public (Vector3 Position, Quaternion Rotation) GetWorld(Vector3 ownPosition, Quaternion ownRotation)
    {
        var heading = GetHeading(ownRotation);
        return (ownPosition + Vector3.Transform(Offset, heading), Quaternion.Normalize(heading * Rotation));
    }

    /// <summary> Only the direction on the ground, since a character that leans over must not tilt the whole group. </summary>
    private static Quaternion GetHeading(Quaternion rotation)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, rotation);
        return Math.Abs(forward.X) + Math.Abs(forward.Z) < 0.001f
            ? Quaternion.Identity
            : Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(forward.X, forward.Z));
    }
}
