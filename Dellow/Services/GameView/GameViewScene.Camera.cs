using GameVector = FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace Dellow.Services.GameView;

internal sealed unsafe partial class GameViewScene
{
    private const float MinimumDistance = 0.05f;
    private const float NearPlane = 0.02f;
    private const float FarPlane = 100f;
    private const float MinimumFieldOfView = 0.01f;
    private const float MaximumFieldOfView = 2.5f;
    // The camera looks at a point instead of using its rotation, and has the shape that it is told to have.
    private const uint LooksAtPoint = 1;
    private const uint UsesShapeOfScreen = 2;
    private const ulong HasMoved = 2;
    private static readonly TimeSpan WeaponInterval = TimeSpan.FromSeconds(1.5);

    private const int MaximumWeaponTries = 3;

    private DateTime _weaponChanged;
    private (bool Wanted, nint Model) _weaponRequest;
    private int _weaponTries;

    /// <summary> Whether the character holds its weapons ready. It takes a moment to change. </summary>
    public bool HasWeaponDrawn { get; set; }

    /// <summary> Where the camera is in the scene, for characters that look at it. </summary>
    public Vector3 CameraPosition { get; private set; }

    /// <summary> Turns the camera around its view, in radians, for tilted photos. </summary>
    public float CameraRoll { get; set; }

    /// <summary> The game sets the camera itself while drawing, so this has to come after it. </summary>
    private void ApplyCamera(GameViewCamera camera, Vector2 size, GameViewLens lens)
    {
        var sceneCamera = _view->Camera;
        if (sceneCamera == null || sceneCamera->RenderCamera == null)
            return;

        // The game normally puts it at the center, looking along the Z axis.
        var character = GetCharacter();
        var origin = character == null ? Vector3.Zero
            : new Vector3(character->Position.X, character->Position.Y, character->Position.Z);
        var turn = character == null ? 0f : character->Rotation;
        var position = GetPosition(camera, origin, turn, out var target, out var up);
        if (!IsUsable(position) || !IsUsable(target) || !IsUsable(up) || !float.IsFinite(camera.FieldOfView))
            return;

        CameraPosition = position;
        var isPart = size.X >= 1f && size.Y >= 1f;
        if (isPart)
        {
            var forward = Vector3.Normalize(target - position);
            up = Vector3.Normalize(up);
            var right = Vector3.Cross(-forward, up) * -1f;
            target = position + ToWorld(lens.Forward) * Vector3.Distance(target, position);
            up = ToWorld(lens.Up);

            Vector3 ToWorld(Vector3 direction)
                => right * direction.X + up * direction.Y + forward * direction.Z;
        }

        sceneCamera->Position = new GameVector(position.X, position.Y, position.Z);
        sceneCamera->LookAtVector = new GameVector(target.X, target.Y, target.Z);
        sceneCamera->Vector_1 = new GameVector(up.X, up.Y, up.Z);
        sceneCamera->ObjectFlags |= HasMoved;
        sceneCamera->Flags = (sceneCamera->Flags | LooksAtPoint) & ~UsesShapeOfScreen;

        var renderCamera = sceneCamera->RenderCamera;
        renderCamera->IsOrtho = false;
        renderCamera->FoV = Math.Clamp(isPart ? lens.FieldOfView : camera.FieldOfView, MinimumFieldOfView, MaximumFieldOfView);
        renderCamera->NearPlane = NearPlane;
        renderCamera->FarPlane = FarPlane;
        // The picture always has the same size. It is stretched when it is shown, which cancels this out.
        if (isPart)
            renderCamera->AspectRatio = Math.Clamp(lens.AspectRatio, 0.02f, 50f);
    }

    private Vector3 GetPosition(GameViewCamera camera, Vector3 origin, float turn, out Vector3 target, out Vector3 up)
    {
        var distance = Math.Max(camera.Distance, MinimumDistance);
        var yaw = camera.Yaw + turn;
        // Same directions as in the viewer: without any turn, the camera is in front of the character.
        var backward = new Vector3(MathF.Sin(yaw) * MathF.Cos(camera.Pitch), MathF.Sin(camera.Pitch),
            MathF.Cos(yaw) * MathF.Cos(camera.Pitch));
        var right = new Vector3(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));
        up = Vector3.Transform(Vector3.Cross(backward, right), Quaternion.CreateFromAxisAngle(backward, CameraRoll));
        target = origin + Vector3.Transform(camera.Target, Quaternion.CreateFromAxisAngle(Vector3.UnitY, turn));
        return target + backward * distance;
    }

    private static bool IsUsable(Vector3 vector)
        => float.IsFinite(vector.X) && float.IsFinite(vector.Y) && float.IsFinite(vector.Z);

    private void UpdateWeapon()
    {
        // The game only does this once the weapon is loaded, and needs a moment for the movement.
        var character = GetCharacter();
        if (character == null || !_wasReady || _view->State != ReadyState || character->DrawObject == null
            || character->IsWeaponDrawn == HasWeaponDrawn || DateTime.UtcNow - _weaponChanged < WeaponInterval)
            return;

        // Some movements do not let go of the weapon, and trying over and over would interrupt them.
        var request = (HasWeaponDrawn, (nint)character->DrawObject);
        if (_weaponRequest != request)
            (_weaponRequest, _weaponTries) = (request, 0);
        if (++_weaponTries > MaximumWeaponTries)
            return;

        _weaponChanged = DateTime.UtcNow;
        _view->ToggleDrawWeapon(HasWeaponDrawn);
    }
}
