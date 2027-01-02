using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dellow.Services.Glow;
using Dellow.Services.World;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using Penumbra.GameData.Structs;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using Control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using Device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Dellow.UI;

/// <summary> Draws an effect around everyone who targets the own character. Only this computer sees it. </summary>
internal sealed class TargeterGlow(Dellow dellow)
{
    private const float AppearSeconds = 0.35f;
    private const float DisappearSeconds = 0.8f;
    private const float ArrowSeconds = 0.2f;
    private const float PreviewSeconds = 12f;
    private const float MaximumDistance = 60f;
    private const int MaximumPeople = 8;
    // The corners of one list have small numbers, and others draw into it, too.
    private const int MaximumCorners = 40_000;
    // How much is left when a wall is in between.
    private const float BehindWall = 0.3f;
    private const float WhileOtherIsShown = 0.25f;
    // A wall does not come and go in every picture, and looking for it takes long.
    private const float WallSeconds = 0.1f;
    // The circle on the ground, and the arrow above the head.
    private const float SpaceAround = 1.5f;
    private const float MarginPixels = 100f;
    private const float MaximumModelDistance = 2f;
    private const float DefaultHeight = 1.7f;

    private sealed class Glow
    {
        public float Strength;
        public float WallStrength = 1f;
        public bool IsBehindWall;
        public float NextWallCheck;
        // Lower while someone else is pointed at in the list.
        public float Share = 1f;
        public float Arrow;
        public readonly GlowFollower Follower = new();
        public float Height;
    }

    private readonly Dictionary<uint, Glow> _glows = [];
    private readonly GlowMesh _mesh = new();
    // Starts small, as a large number has no room for parts of a second.
    private float _time;
    private float _previewLeft;
    private bool _cannotSeeWalls;

    private GlowSettings Settings
        => dellow.Configuration.TargeterGlow;

    public bool IsPreviewing
        => _previewLeft > 0f;

    /// <summary> Shows it around the own character for a moment. </summary>
    public void Preview()
        => _previewLeft = PreviewSeconds;

    public void Draw()
    {
        var highlighted = dellow.TargeterWatch.Highlighted;
        var isOn = Settings.IsOn || IsPreviewing || highlighted != null;
        if (!isOn && _glows.Count == 0)
            return;

        var passed = Math.Min(ImGui.GetIO().DeltaTime, 0.1f);
        _time = (_time + passed) % 3600f;
        _previewLeft = Math.Max(_previewLeft - passed, 0f);
        if (!Player.Available || !CanShow())
        {
            _glows.Clear();
            return;
        }

        if (GetCamera() is not { } camera)
            return;

        var people = FindPeople(camera.Position, highlighted);
        if (people.Count == 0)
        {
            _glows.Clear();
            return;
        }

        foreach (var id in _glows.Keys.Except(people.Select(person => person.Person.EntityId)).ToArray())
            _glows.Remove(id);

        _mesh.Clear();
        foreach (var (person, isChosen) in people)
        {
            if (!_glows.TryGetValue(person.EntityId, out var glow))
                _glows[person.EntityId] = glow = new Glow { Height = GetHeight(person) };
            glow.Strength = Math.Clamp(glow.Strength + (isChosen ? passed / AppearSeconds : -passed / DisappearSeconds), 0f, 1f);
            if (glow.Strength <= 0f)
            {
                _glows.Remove(person.EntityId);
                continue;
            }

            var place = glow.Follower.Follow(GetPlace(person), passed);
            var share = Math.Min(passed * 6f, 1f);
            // Slowly, because the head goes up and down while they run, and with some emotes.
            glow.Height += (GetHeight(person) - glow.Height) * share * 0.5f;
            if (_time >= glow.NextWallCheck || _time < glow.NextWallCheck - WallSeconds)
                (glow.IsBehindWall, glow.NextWallCheck) = (IsBehindWall(camera.Position, place + Vector3.UnitY * glow.Height * 0.7f), _time + WallSeconds);
            glow.WallStrength += ((glow.IsBehindWall && highlighted != person.EntityId ? BehindWall : 1f) - glow.WallStrength) * share;
            glow.Share += ((highlighted == null || highlighted == person.EntityId ? 1f : WhileOtherIsShown) - glow.Share) * share;
            glow.Arrow = Math.Clamp(glow.Arrow + (highlighted == person.EntityId || Settings.IsArrowOnly ? passed : -passed) / ArrowSeconds, 0f, 1f);
            if (_mesh.Vertices.Count < MaximumCorners && camera.CanSee(place + Vector3.UnitY * glow.Height * 0.5f, glow.Height * 0.5f + SpaceAround, MarginPixels))
                GlowPainter.Paint(_mesh, new GlowView(camera, place, glow.Height), Settings.Style, Settings.Color, _time,
                    glow.Strength * glow.WallStrength * glow.Share * Settings.Opacity / 100f, glow.Arrow, Settings.Density / 100f, Settings.IsArrowOnly);
        }

        DrawMesh(ImGui.GetBackgroundDrawList());
    }

    private static bool CanShow()
        => !PluginUtil.IsInGpose() && !Targeters.IsInDuty
           && !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51]
           && !Svc.Condition[ConditionFlag.WatchingCutscene] && !Svc.Condition[ConditionFlag.WatchingCutscene78]
           && !Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent];

    /// <summary> Those who target the own character, and those who just stopped. The nearest ones come last, in front of the others. </summary>
    private List<(IGameObject Person, bool IsChosen)> FindPeople(Vector3 camera, uint? highlighted)
    {
        var people = new List<(IGameObject Person, bool IsChosen)>();
        var targetedBack = Settings.HidesWhenTargetedBack ? Svc.Targets.Target?.EntityId : null;
        var own = Player.Object!;
        // After these come the copies for cutscenes and the windows of the game. Between two players is a minion or mount.
        for (var i = 0; i < ObjectIndex.CutsceneStart.Index; i += 2)
        {
            if (Svc.Objects[i] is not IPlayerCharacter person)
                continue;

            var isChosen = person.Address == own.Address ? IsPreviewing
                : person.EntityId == highlighted || Settings.IsOn && person.EntityId != targetedBack && Targeters.IsTargeting(person, own.GameObjectId)
                                && Vector3.Distance(person.Position, own.Position) <= MaximumDistance;
            if (isChosen || _glows.ContainsKey(person.EntityId))
                people.Add((person, isChosen));
        }

        // The one that is pointed at must not be left out.
        return people.Count <= 1 ? people : people.OrderByDescending(item => item.Person.EntityId == highlighted).ThenBy(item => Vector3.DistanceSquared(item.Person.Position, camera)).Take(MaximumPeople).Reverse().ToList();
    }

    /// <summary> The same way as Dalamud does it for a single point, or null while there is no picture. </summary>
    private static unsafe GlowCamera? GetCamera()
    {
        var control = Control.Instance();
        var device = Device.Instance();
        var manager = CameraManager.Instance();
        if (control == null || device == null || manager == null || manager->CurrentCamera == null)
            return null;

        return new GlowCamera(control->ViewProjectionMatrix, manager->CurrentCamera->Position, ImGuiHelpers.MainViewport.Pos,
            new Vector2(device->Width, device->Height));
    }

    /// <summary> Where the person is drawn. The place in the list of the game can be a little ahead of it or behind it. </summary>
    private static unsafe Vector3 GetPlace(IGameObject person)
    {
        var character = (Character*)person.Address;
        var model = character->GameObject.DrawObject;
        // On a mount, the model is on the saddle, and the effect belongs on the ground.
        if (model == null || character->IsMounted())
            return person.Position;

        Vector3 drawn = model->Object.Position;
        // While it is loaded, a model can be somewhere else.
        return Vector3.Distance(drawn, person.Position) < MaximumModelDistance ? drawn : person.Position;
    }

    /// <summary> Up to the place of the name, which is right above the head, also on a mount. </summary>
    private static unsafe float GetHeight(IGameObject person)
    {
        var gameObject = (GameObject*)person.Address;
        if (gameObject->DrawObject == null)
            return DefaultHeight;

        FFXIVClientStructs.FFXIV.Common.Math.Vector3 name = default;
        gameObject->GetNamePlateWorldPosition(&name);
        var height = name.Y - GetPlace(person).Y - 0.1f;
        return float.IsFinite(height) && height is > 0.3f and < 12f ? height : DefaultHeight;
    }

    private bool IsBehindWall(Vector3 camera, Vector3 point)
    {
        if (_cannotSeeWalls)
            return false;

        try
        {
            var way = point - camera;
            var length = way.Length();
            return length > 0.5f && BGCollisionModule.RaycastMaterialFilter(camera, way / length, out _, length - 0.3f);
        }
        catch (Exception ex)
        {
            _cannotSeeWalls = true;
            PluginLog.Warning($"[Glow] Walls are left out: {ex.Message}");
            return false;
        }
    }

    /// <summary> Writes straight into the list, because a call for each of the thousands of corners takes much longer. </summary>
    private unsafe void DrawMesh(ImDrawListPtr draw)
    {
        var corners = CollectionsMarshal.AsSpan(_mesh.Vertices);
        var indices = CollectionsMarshal.AsSpan(_mesh.Indices);
        var start = draw.VtxCurrentIdx;
        if (indices.Length == 0 || start + corners.Length > ushort.MaxValue)
            return;

        var white = ImGui.GetFontTexUvWhitePixel();
        draw.PrimReserve(indices.Length, corners.Length);
        var list = draw.Handle;
        var nextIndex = list->IdxWritePtr;
        foreach (var index in indices)
            *nextIndex++ = (ushort)(start + index);

        var nextCorner = list->VtxWritePtr;
        foreach (ref readonly var corner in corners)
            *nextCorner++ = new ImDrawVert { Pos = corner.Position, Uv = white, Col = Pack(corner.Color) };

        list->IdxWritePtr = nextIndex;
        list->VtxWritePtr = nextCorner;
        list->VtxCurrentIdx += (uint)corners.Length;
    }

    /// <summary> Red is in the lowest byte. </summary>
    private static uint Pack(Vector4 color)
    {
        var bytes = Vector4.Clamp(color, Vector4.Zero, Vector4.One) * 255f + new Vector4(0.5f);
        return (uint)bytes.X | ((uint)bytes.Y << 8) | ((uint)bytes.Z << 16) | ((uint)bytes.W << 24);
    }
}
