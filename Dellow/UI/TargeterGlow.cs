using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dellow.Services.Glow;
using Dellow.Services.World;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using Penumbra.GameData.Structs;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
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
    private const float MaximumModelDistance = 2f;
    private const float DefaultHeight = 1.7f;

    private sealed class Glow
    {
        public float Strength;
        public float WallStrength = 1f;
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

        var camera = GetCamera();
        var people = FindPeople(camera, highlighted);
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
            glow.WallStrength += ((IsBehindWall(camera, place + Vector3.UnitY * glow.Height * 0.7f) && highlighted != person.EntityId ? BehindWall : 1f) - glow.WallStrength) * share;
            glow.Share += ((highlighted == null || highlighted == person.EntityId ? 1f : WhileOtherIsShown) - glow.Share) * share;
            glow.Arrow = Math.Clamp(glow.Arrow + (highlighted == person.EntityId ? passed : -passed) / ArrowSeconds, 0f, 1f);
            if (_mesh.Vertices.Count < MaximumCorners)
                GlowPainter.Paint(_mesh, new GlowView(ToScreen, camera, place, glow.Height), Settings.Style, Settings.Color, _time,
                    glow.Strength * glow.WallStrength * glow.Share, glow.Arrow);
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
        var own = Player.Object!;
        // After these come the copies for cutscenes and the windows of the game.
        for (var i = 0; i < ObjectIndex.CutsceneStart.Index; ++i)
        {
            if (Svc.Objects[i] is not IPlayerCharacter person)
                continue;

            var isChosen = person.Address == own.Address ? IsPreviewing
                : person.EntityId == highlighted || Settings.IsOn && Targeters.IsTargeting(person, own.GameObjectId)
                                && Vector3.Distance(person.Position, own.Position) <= MaximumDistance;
            if (isChosen || _glows.ContainsKey(person.EntityId))
                people.Add((person, isChosen));
        }

        // The one that is pointed at must not be left out.
        return people.OrderByDescending(item => item.Person.EntityId == highlighted).ThenBy(item => Vector3.DistanceSquared(item.Person.Position, camera)).Take(MaximumPeople).Reverse().ToList();
    }

    private static Vector2? ToScreen(Vector3 point)
        => Svc.GameGui.WorldToScreen(point, out var screen, out _) ? screen : null;

    private static unsafe Vector3 GetCamera()
    {
        var manager = CameraManager.Instance();
        return manager == null || manager->CurrentCamera == null ? Player.Object!.Position + new Vector3(0f, 2f, 5f)
            : manager->CurrentCamera->Position;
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

    private void DrawMesh(ImDrawListPtr draw)
    {
        if (_mesh.Indices.Count == 0)
            return;

        var (corners, indices) = (_mesh.Vertices, _mesh.Indices);
        var start = draw.VtxCurrentIdx;
        if (start + corners.Count > ushort.MaxValue)
            return;

        var white = ImGui.GetFontTexUvWhitePixel();
        draw.PrimReserve(indices.Count, corners.Count);
        foreach (var index in indices)
            draw.PrimWriteIdx((ushort)(start + index));
        foreach (var corner in corners)
            draw.PrimWriteVtx(corner.Position, white, ImGui.ColorConvertFloat4ToU32(corner.Color));
    }
}
