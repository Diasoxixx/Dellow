using System.Threading;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.LookTools;

/// <summary> A point on the surface of a character. </summary>
/// <param name="Mesh"> The number of the mesh in the model. </param>
/// <param name="Triangle"> The number of its first index. </param>
/// <param name="Weights"> How close it is to each corner. All of them together are one. </param>
public readonly record struct SkinPoint(int Mesh, int Triangle, Vector3 Weights);

/// <summary> Finds places on the skin and the gear of a character that is in a pose. Not for several threads at the same time. </summary>
public sealed class SkinPicker(ViewerModel model)
{
    // Thin clothes and the skin below them are nearly at the same place.
    private const float SmallestGap = 0.002f;
    // How far the surface of another body can be away from a place, in meters.
    private const float Reach = 0.08f;

    private readonly bool[] _isSkin = model.Meshes.Select(mesh => mesh.TakesSkinPictures).ToArray();
    private readonly bool[] _isGear = model.Meshes.Select(mesh => mesh.TakesGearPictures).ToArray();
    // Hair and lashes lie over skin, and most of them are holes.
    private readonly bool[] _isCover = model.Meshes.Select(mesh => mesh is { TakesSkinPictures: false, TakesGearPictures: false } && mesh.Material is
    {
        IsTransparent: false, Surface: ViewerSurface.Gear or ViewerSurface.Stockings
    }).ToArray();
    private readonly Vector3[]?[] _posed = new Vector3[]?[model.Meshes.Count];
    private Matrix4x4[] _bones = [];

    public ViewerModel Model
        => model;

    /// <param name="bones"> What the renderer gets. </param>
    public void SetPose(Matrix4x4[] bones)
    {
        _bones = bones;
        Array.Clear(_posed);
    }

    /// <summary> Finds the skin or the gear that is seen in a direction. </summary>
    /// <param name="isCovered"> Whether there is something else in front of it. </param>
    public SkinPoint? Find(Vector3 origin, Vector3 direction, out bool isCovered)
    {
        direction = Vector3.Normalize(direction);
        var (skin, skinDistance, coverDistance) = (default(SkinPoint?), float.MaxValue, float.MaxValue);
        var (gear, gearDistance) = (default(SkinPoint?), float.MaxValue);
        for (var i = 0; i < model.Meshes.Count; ++i)
        {
            if (!_isSkin[i] && !_isCover[i] && !_isGear[i])
                continue;

            var limit = _isSkin[i] ? skinDistance : _isGear[i] ? gearDistance : coverDistance;
            if (Find(i, origin, direction, limit, _isSkin[i]) is not { } hit)
                continue;

            if (_isSkin[i])
                (skin, skinDistance) = (hit.Point, hit.Distance);
            else if (_isGear[i])
                (gear, gearDistance) = (hit.Point, hit.Distance);
            else
                coverDistance = hit.Distance;
        }

        isCovered = coverDistance < Math.Min(skinDistance, gearDistance) - SmallestGap;
        if (isCovered)
            return null;
        if (gear is not { } point || gearDistance >= skinDistance)
            return skin;

        // The inside of a skirt has the same texture as its outside, and what is on it would face the other way.
        isCovered = !IsFront(point, direction);
        return isCovered ? null : point;
    }

    /// <summary> The model of the gear that a place is on, or null for skin. </summary>
    public string? GetGear(SkinPoint point)
        => _isGear[point.Mesh] ? model.Meshes[point.Mesh].ModelPath : null;

    /// <summary> Finds the same place on another character, whose body can have another shape. </summary>
    /// <param name="gearPath"> The model of the gear that it is on, or null for skin. </param>
    public SkinPoint? FindNear(Vector3 position, Vector3 normal, string? gearPath)
    {
        if (normal.LengthSquared() < 1e-8f)
            return null;

        normal = Vector3.Normalize(normal);
        (SkinPoint Point, float Distance)? closest = null;
        for (var i = 0; i < model.Meshes.Count; ++i)
            if ((gearPath == null ? _isSkin[i] : _isGear[i] && string.Equals(model.Meshes[i].ModelPath, gearPath, StringComparison.OrdinalIgnoreCase))
                && Find(i, position + normal * Reach, -normal, closest?.Distance ?? Reach * 2f, true) is { } hit)
                closest = hit;
        return closest?.Point;
    }

    private bool IsFront(SkinPoint point, Vector3 direction)
    {
        var (mesh, points) = (model.Meshes[point.Mesh], GetPosed(point.Mesh));
        var (a, b, c) = (points[mesh.Indices[point.Triangle]], points[mesh.Indices[point.Triangle + 1]], points[mesh.Indices[point.Triangle + 2]]);
        return Vector3.Dot(Vector3.Cross(b - a, c - a), direction) < 0f;
    }

    private (SkinPoint Point, float Distance)? Find(int number, Vector3 origin, Vector3 direction, float limit, bool onlyFront)
    {
        var mesh = model.Meshes[number];
        var points = GetPosed(number);
        var gate = new Lock();
        (SkinPoint Point, float Distance)? closest = null;
        Parallel.For(0, (mesh.Indices.Length / 3 + PartSize - 1) / PartSize, part =>
        {
            (SkinPoint Point, float Distance)? best = null;
            var end = Math.Min((part + 1) * PartSize * 3, mesh.Indices.Length - 2);
            for (var i = part * PartSize * 3; i < end; i += 3)
            {
                var (a, b, c) = (points[mesh.Indices[i]], points[mesh.Indices[i + 1]], points[mesh.Indices[i + 2]]);
                var (first, second) = (b - a, c - a);
                var across = Vector3.Cross(direction, second);
                var determinant = Vector3.Dot(first, across);
                // Counterclockwise from the front.
                if (onlyFront ? determinant < 1e-12f : MathF.Abs(determinant) < 1e-12f)
                    continue;

                var toOrigin = origin - a;
                var weightB = Vector3.Dot(toOrigin, across) / determinant;
                if (weightB is < 0f or > 1f)
                    continue;

                var other = Vector3.Cross(toOrigin, first);
                var weightC = Vector3.Dot(direction, other) / determinant;
                if (weightC < 0f || weightB + weightC > 1f)
                    continue;

                var distance = Vector3.Dot(second, other) / determinant;
                if (distance > 0f && distance < (best?.Distance ?? limit))
                    best = (new SkinPoint(number, i, new Vector3(1f - weightB - weightC, weightB, weightC)), distance);
            }

            if (best is not { } found)
                return;

            lock (gate)
                if (closest == null || found.Distance < closest.Value.Distance)
                    closest = found;
        });
        return closest;
    }

    private const int PartSize = 2048;

    /// <summary> The place before any pose. </summary>
    public (Vector3 Position, Vector3 Normal) GetPlace(SkinPoint point)
    {
        var (a, b, c) = GetCorners(point);
        var normal = a.Normal * point.Weights.X + b.Normal * point.Weights.Y + c.Normal * point.Weights.Z;
        return (a.Position * point.Weights.X + b.Position * point.Weights.Y + c.Position * point.Weights.Z,
            normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitZ);
    }

    /// <summary> How the pose moves what is at this place. </summary>
    public Matrix4x4 GetMovement(SkinPoint point)
    {
        var (a, b, c) = GetCorners(point);
        return GetMovement(a.Weights) * point.Weights.X + GetMovement(b.Weights) * point.Weights.Y + GetMovement(c.Weights) * point.Weights.Z;
    }

    private (ViewerVertex A, ViewerVertex B, ViewerVertex C) GetCorners(SkinPoint point)
    {
        var mesh = model.Meshes[point.Mesh];
        return (mesh.Vertices[mesh.Indices[point.Triangle]], mesh.Vertices[mesh.Indices[point.Triangle + 1]],
            mesh.Vertices[mesh.Indices[point.Triangle + 2]]);
    }

    private Vector3[] GetPosed(int number)
    {
        if (_posed[number] is { } known)
            return known;

        var vertices = model.Meshes[number].Vertices;
        var result = new Vector3[vertices.Length];
        Parallel.For(0, (vertices.Length + PartSize - 1) / PartSize, part =>
        {
            for (var i = part * PartSize; i < Math.Min((part + 1) * PartSize, vertices.Length); ++i)
                result[i] = Vector3.Transform(vertices[i].Position, GetMovement(vertices[i].Weights));
        });
        return _posed[number] = result;
    }

    /// <summary> The same as in the vertex shader. </summary>
    private Matrix4x4 GetMovement(in ViewerBoneWeights weights)
    {
        var result = new Matrix4x4();
        var total = 0f;
        for (var i = 0; i < ViewerBoneWeights.Count; ++i)
        {
            if (weights.Amounts[i] == 0)
                continue;

            var amount = weights.Amounts[i] / (float)byte.MaxValue;
            total += amount;
            result += (weights.Bones[i] < _bones.Length ? _bones[weights.Bones[i]] : Matrix4x4.Identity) * amount;
        }

        return total > 0f ? result : Matrix4x4.Identity;
    }
}
