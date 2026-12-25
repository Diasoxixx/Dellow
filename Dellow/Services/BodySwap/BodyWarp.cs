using Dellow.Services.Bodies;

namespace Dellow.Services.BodySwap;

/// <summary> How the surface of one body has to move to become another one. All positions are in the race of the bodies. </summary>
internal sealed class BodyWarp
{
    private BodyWarp()
    {
    }

    /// <summary> Null if the bodies have too little in common, such as another layout of the skin texture. </summary>
    public static BodyWarp? Create(KnownBody from, KnownBody to)
        => null;

    /// <summary> How far a point of the skin moves. </summary>
    /// <param name="uv"> Its place on the skin texture. </param>
    public Vector3 GetSkinMove(Vector2 uv, Vector3 position)
        => GetMove(position);

    /// <summary> How far a point of the clothes moves. </summary>
    public Vector3 GetMove(Vector3 position)
        => Vector3.Zero;
}
