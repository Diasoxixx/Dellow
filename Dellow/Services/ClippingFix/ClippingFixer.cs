using System.Threading;
using System.Collections.Concurrent;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.ClippingFix;

/// <param name="Bones"> How the points of each bone of the model move, as for the renderer. </param>
public sealed record ClippingPose(string Name, Matrix4x4[] Bones);

/// <param name="MaximumMove"> How far the gear may move, in meters. </param>
public sealed record ClippingOptions(float MaximumMove);

/// <summary> How much skin comes through the gear in a pose, in square meters. </summary>
public readonly record struct ClippingArea(string Pose, float Before, float After);

/// <param name="Moves"> How far each point of a mesh moves. Only has the meshes that change. </param>
/// <param name="CoveredArea"> How much skin is below gear, in square meters. </param>
public sealed record ClippingResult(IReadOnlyDictionary<MeshKey, Vector3[]> Moves, IReadOnlyList<ClippingArea> Areas,
    float CoveredArea)
{
    public float Before
        => Areas.Sum(area => area.Before);

    public float After
        => Areas.Sum(area => area.After);
}

/// <summary>
/// Finds where the skin of a character comes through its gear in some poses, and reshapes the gear so that it does not.
/// Skin that the gear covers before anything moves has to stay below the same place of the gear.
/// </summary>
public sealed class ClippingFixer
{
    // How far gear can be above the skin and still cover it. Everything farther away hangs freely.
    private const float Reach = 0.05f;
    // Gear that is deeper below the skin than this is not meant to be seen.
    private const float RestDepth = 0.012f;
    private const float PosedDepth = 0.03f;
    // Gear slides over the skin when it moves, so what is this close to where it was still counts.
    private const float Slide = 0.025f;
    private const float CellSize = 0.01f;
    // Edges often end a little below the skin on purpose, so that there is no gap.
    private const float TuckWidth = 0.008f;
    // Pieces that are mostly below the skin are meant to be there.
    private const float LargestHiddenShare = 0.6f;
    private const float Margin = 0.001f;
    // Skin with other skin this close in front of it is in a fold, where nobody can see it.
    private const float FoldWidth = 0.02f;
    // Gear that goes away from the skin more steeply than this is not what covers it.
    private const float SmallestAlignment = 0.35f;
    // Gear around a place that moves follows a little, so that there are no dents and all layers stay in order.
    private const float SpreadReach = 0.03f;
    // How much less gear moves the next time if it only got worse there.
    private const float Caution = 0.3f;
    private const int Rounds = 10;
    // Moving one side of a tight place can make it worse until the other side moves too, so the first rounds may do that.
    private const int FreeRounds = 4;

    private readonly ClippingScene _scene;
    private readonly IReadOnlyList<ClippingPose> _poses;
    private readonly ClippingOptions _options;

    private readonly Vector3[] _positions;
    // Which way is out of the skin for each point of the gear, or zero if there is no skin near it.
    private readonly Vector3[] _outward;
    // From zero to one, how much of what a point of the gear should move it does.
    private readonly float[] _trust;
    // The points of each part that keeps its shape.
    private readonly int[][] _rigidPieces;
    // The samples that gear covers, and the triangles that each of them can be below.
    private readonly (int Sample, int[] Triangles)[] _covered;
    private readonly (Vector3 Position, Vector3 Normal)[][] _skin;

    private readonly record struct Contact(int Triangle, float Depth, Vector3 Direction, float Area);

    private ClippingFixer(ViewerModel model, IReadOnlyList<ClippingPose> poses, ClippingOptions options)
    {
        _scene = new ClippingScene(model);
        // The first one is the shape that the models were made in, which shows gear that never fitted.
        var still = new Matrix4x4[model.Bones.Count];
        Array.Fill(still, Matrix4x4.Identity);
        _poses = [new ClippingPose("Before any pose", still), .. poses];
        _options = options;
        _positions = (Vector3[])_scene.Positions.Clone();
        _trust = new float[_positions.Length];
        Array.Fill(_trust, 1f);
        _outward = FindOutward();
        _rigidPieces = _scene.ClothPoints.Where(point => _scene.IsRigid[_scene.Piece[point]]).GroupBy(point => _scene.Piece[point])
            .Select(piece => piece.ToArray()).ToArray();
        _covered = FindCovered();
        _skin = _poses.AsParallel().AsOrdered().Select(PoseSkin).ToArray();
    }

    public static ClippingResult Fix(ViewerModel model, IReadOnlyList<ClippingPose> poses, ClippingOptions options,
        Action<float>? progress = null, CancellationToken cancellation = default)
        => new ClippingFixer(model, poses, options).Run(progress, cancellation);

    private ClippingResult Run(Action<float>? progress, CancellationToken cancellation)
    {
        var contacts = Measure();
        var before = contacts.Select(GetArea).ToArray();
        var original = contacts;
        var best = (Area: before.Sum(), Areas: before, Positions: (Vector3[])_positions.Clone());
        for (var i = 0; i < Rounds && best.Area > 0f; ++i)
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Invoke((i + 1f) / (Rounds + 1f));
            var previous = (Vector3[])_positions.Clone();
            Push(contacts);
            var next = Measure();
            var isLastFree = i == FreeRounds - 1;
            if (i >= FreeRounds - 1 && UndoWorse(isLastFree ? original : contacts, next, isLastFree ? _scene.Positions : previous))
                next = Measure();

            contacts = next;
            var areas = contacts.Select(GetArea).ToArray();
            if (areas.Sum() < best.Area)
                best = (areas.Sum(), areas, (Vector3[])_positions.Clone());
        }

        best.Positions.CopyTo(_positions, 0);
        return new ClippingResult(CollectMoves(),
            _poses.Select((pose, i) => new ClippingArea(pose.Name, before[i], best.Areas[i])).ToArray(),
            _covered.Sum(item => _scene.Samples[item.Sample].Area));

        static float GetArea(List<Contact> pose)
            => pose.Sum(contact => contact.Area);
    }

    private Vector3[] FindOutward()
    {
        var skin = Array.ConvertAll(_scene.Samples, sample => GetSkin(sample, _scene.Positions, _scene.Normals));
        var grid = new PointGrid(Array.ConvertAll(skin, place => place.Position), SpreadReach);
        var result = new Vector3[_positions.Length];
        Parallel.ForEach(_scene.ClothPoints, point =>
        {
            var sum = Vector3.Zero;
            grid.Visit(_scene.Positions[point], (index, distance) => sum += skin[index].Normal / (distance + 1e-5f));
            result[point] = sum.LengthSquared() > 1e-8f ? Vector3.Normalize(sum) : Vector3.Zero;
        });
        return result;
    }

    /// <summary>
    /// Takes back the last move where more skin comes through than before, for example because the gear is between two places
    /// that need it to go in different directions.
    /// </summary>
    /// <returns> Whether anything was taken back. </returns>
    private bool UndoWorse(List<Contact>[] before, List<Contact>[] after, Vector3[] previous)
    {
        // Compared around each place, since gear that moves is not hit at the same points again.
        var changes = new Dictionary<(int, int, int), (float Change, Vector3 Sum, int Count)>();
        Add(before, -1f);
        Add(after, 1f);
        var worse = changes.Values.Where(item => item.Change > 0f).Select(item => item.Sum / item.Count).ToArray();
        if (worse.Length == 0)
            return false;

        var grid = new PointGrid(worse, SpreadReach);
        var amounts = new float[_positions.Length];
        Parallel.ForEach(_scene.ClothPoints, point =>
        {
            grid.Visit(_scene.Positions[point],
                (_, distance) => amounts[point] = MathF.Max(amounts[point], 1f - distance / (SpreadReach * SpreadReach)));
        });
        foreach (var piece in _rigidPieces)
        {
            var largest = piece.Max(point => amounts[point]);
            foreach (var point in piece)
                amounts[point] = largest;
        }

        foreach (var point in _scene.ClothPoints)
        {
            _positions[point] = Vector3.Lerp(_positions[point], previous[point], amounts[point]);
            _trust[point] *= 1f - amounts[point] * (1f - Caution);
        }

        return true;

        void Add(List<Contact>[] contacts, float sign)
        {
            foreach (var contact in contacts.SelectMany(pose => pose))
            {
                var place = _scene.Positions[_scene.Cloth[contact.Triangle * 3]];
                var cell = GetCell(place, SpreadReach);
                var known = changes.GetValueOrDefault(cell);
                changes[cell] = (known.Change + contact.Area * sign, known.Sum + place, known.Count + 1);
            }
        }
    }

    private (int Sample, int[] Triangles)[] FindCovered()
    {
        var cloth = _scene.Cloth;
        var middles = Enumerable.Range(0, cloth.Length / 3)
            .Select(i => (_positions[cloth[i * 3]] + _positions[cloth[i * 3 + 1]] + _positions[cloth[i * 3 + 2]]) / 3f).ToArray();
        // How far the corners are from the middle, so that large triangles are found too.
        var sizes = middles.Select((middle, i) => Enumerable.Range(0, 3).Max(j => Vector3.Distance(middle, _positions[cloth[i * 3 + j]])))
            .ToArray();
        var cells = CreateCells(cloth);
        var skin = _scene.Skin;
        var skinCells = CreateCells(skin);

        var edges = new PointGrid(_scene.Edges, TuckWidth);
        var hits = new (int Triangle, float Height, Vector3 Place)?[_scene.Samples.Length];
        Parallel.For(0, hits.Length, i =>
        {
            var (position, normal) = GetSkin(_scene.Samples[i], _positions, _scene.Normals);
            if (normal == Vector3.Zero)
                return;

            var triangles = new HashSet<int>();
            for (var height = -RestDepth; height <= Reach; height += Slide / 2f)
                if (cells.TryGetValue(GetCell(position + normal * height, Slide), out var list))
                    triangles.UnionWith(list);
            if (FindCover(position, normal, triangles.ToArray(), RestDepth) is { } hit && !IsInFold(position, normal))
                hits[i] = (hit.Triangle, hit.Height, position + normal * hit.Height);
        });

        var hidden = new float[_scene.IsRigid.Length];
        var all = new float[_scene.IsRigid.Length];
        for (var i = 0; i < hits.Length; ++i)
            if (hits[i] is { } hit)
            {
                var piece = _scene.Piece[cloth[hit.Triangle * 3]];
                all[piece] += _scene.Samples[i].Area;
                if (hit.Height < 0f)
                    hidden[piece] += _scene.Samples[i].Area;
            }

        var lists = new ConcurrentDictionary<(int, int, int), Lazy<int[]>>();
        return Enumerable.Range(0, hits.Length).AsParallel().AsOrdered().Where(i => hits[i] is { } hit
                && _scene.Piece[cloth[hit.Triangle * 3]] is var piece && hidden[piece] <= all[piece] * LargestHiddenShare
                && (hit.Height >= 0f || !edges.HasAny(hit.Place)))
            .Select(i =>
            {
                var place = hits[i]!.Value.Place;
                var cell = GetCell(place, CellSize);
                return (i, lists.GetOrAdd(cell, key => new Lazy<int[]>(() => FindAround(key))).Value);
            }).ToArray();

        bool IsInFold(Vector3 position, Vector3 normal)
        {
            const float ownWidth = 0.001f;
            var triangles = new HashSet<int>();
            for (var height = 0f; height <= FoldWidth; height += Slide / 2f)
                if (skinCells.TryGetValue(GetCell(position + normal * height, Slide), out var list))
                    triangles.UnionWith(list);
            foreach (var triangle in triangles)
                if (GetHeight(position, normal, _positions[skin[triangle * 3]], _positions[skin[triangle * 3 + 1]],
                        _positions[skin[triangle * 3 + 2]]) is > ownWidth and < FoldWidth)
                    return true;
            return false;
        }

        // The triangles that reach into each cell.
        Dictionary<(int X, int Y, int Z), List<int>> CreateCells(int[] corners)
        {
            var result = new Dictionary<(int, int, int), List<int>>();
            for (var i = 0; i < corners.Length / 3; ++i)
            {
                var (a, b, c) = (_positions[corners[i * 3]], _positions[corners[i * 3 + 1]], _positions[corners[i * 3 + 2]]);
                var minimum = GetCell(Vector3.Min(a, Vector3.Min(b, c)), Slide);
                var maximum = GetCell(Vector3.Max(a, Vector3.Max(b, c)), Slide);
                for (var x = minimum.X; x <= maximum.X; ++x)
                    for (var y = minimum.Y; y <= maximum.Y; ++y)
                        for (var z = minimum.Z; z <= maximum.Z; ++z)
                        {
                            if (!result.TryGetValue((x, y, z), out var list))
                                result[(x, y, z)] = list = [];
                            list.Add(i);
                        }
            }

            return result;
        }

        int[] FindAround((int X, int Y, int Z) cell)
        {
            var center = (new Vector3(cell.X, cell.Y, cell.Z) + new Vector3(0.5f)) * CellSize;
            var minimum = GetCell(center - new Vector3(Slide), Slide);
            var maximum = GetCell(center + new Vector3(Slide), Slide);
            var result = new HashSet<int>();
            for (var x = minimum.X; x <= maximum.X; ++x)
                for (var y = minimum.Y; y <= maximum.Y; ++y)
                    for (var z = minimum.Z; z <= maximum.Z; ++z)
                        if (cells.TryGetValue((x, y, z), out var list))
                            result.UnionWith(list.Where(i => Vector3.Distance(middles[i], center) < Slide + sizes[i]));
            return result.ToArray();
        }
    }

    private static (int X, int Y, int Z) GetCell(Vector3 place, float size)
        => ((int)MathF.Floor(place.X / size), (int)MathF.Floor(place.Y / size), (int)MathF.Floor(place.Z / size));

    private static (Vector3 Position, Vector3 Normal) GetSkin(in ClippingScene.Sample sample, Vector3[] positions, Vector3[] normals)
    {
        var position = positions[sample.A] * sample.Weights.X + positions[sample.B] * sample.Weights.Y
                                                              + positions[sample.C] * sample.Weights.Z;
        var normal = normals[sample.A] * sample.Weights.X + normals[sample.B] * sample.Weights.Y + normals[sample.C] * sample.Weights.Z;
        return (position, normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : Vector3.Zero);
    }

    /// <summary> Where the skin is in a pose, for the covered samples. The skin itself never changes. </summary>
    private (Vector3 Position, Vector3 Normal)[] PoseSkin(ClippingPose pose)
    {
        var positions = new Vector3[_positions.Length];
        var normals = new Vector3[_positions.Length];
        foreach (var point in _covered.SelectMany(item => _scene.Samples[item.Sample] is var sample ? new[] { sample.A, sample.B, sample.C } : [])
                     .Distinct())
        {
            var matrix = Blend(_scene.Weights[point], pose.Bones);
            positions[point] = Vector3.Transform(_scene.Positions[point], matrix);
            normals[point] = Vector3.TransformNormal(_scene.Normals[point], matrix);
        }

        return Array.ConvertAll(_covered, item => GetSkin(_scene.Samples[item.Sample], positions, normals));
    }

    /// <summary> The outermost gear above a place on the skin or, if there is none, the gear just below it. </summary>
    private (int Triangle, float Height)? FindCover(Vector3 position, Vector3 normal, int[] triangles, float depth,
        Vector3[]? positions = null)
    {
        positions ??= _positions;
        (int Triangle, float Height)? result = null;
        foreach (var triangle in triangles)
        {
            if (GetHeight(position, normal, positions[_scene.Cloth[triangle * 3]], positions[_scene.Cloth[triangle * 3 + 1]],
                    positions[_scene.Cloth[triangle * 3 + 2]]) is not { } height)
                continue;

            if (height >= -depth && height <= Reach && (result == null || height > result.Value.Height))
                result = (triangle, height);
        }

        return result;
    }

    /// <summary> How far above the skin its normal goes through a triangle, or null if it does not. </summary>
    private static float? GetHeight(Vector3 position, Vector3 normal, Vector3 a, Vector3 b, Vector3 c)
    {
        var (ab, ac) = (b - a, c - a);
        var p = Vector3.Cross(normal, ac);
        var determinant = Vector3.Dot(ab, p);
        if (determinant * determinant < SmallestAlignment * SmallestAlignment * Vector3.Cross(ab, ac).LengthSquared() || determinant == 0f)
            return null;

        var toStart = position - a;
        var u = Vector3.Dot(toStart, p) / determinant;
        if (u is < 0f or > 1f)
            return null;

        var q = Vector3.Cross(toStart, ab);
        var v = Vector3.Dot(normal, q) / determinant;
        return v < 0f || u + v > 1f ? null : Vector3.Dot(ac, q) / determinant;
    }

    /// <summary> Finds the skin that comes through the gear in each pose. </summary>
    private List<Contact>[] Measure()
    {
        var result = new List<Contact>[_poses.Count];
        Parallel.For(0, _poses.Count, number =>
        {
            var positions = PoseCloth(_poses[number]);
            var contacts = new List<Contact>();
            for (var i = 0; i < _covered.Length; ++i)
            {
                var (position, normal) = _skin[number][i];
                if (FindCover(position, normal, _covered[i].Triangles, PosedDepth, positions) is { Height: < 0f } hit)
                    contacts.Add(new Contact(hit.Triangle, -hit.Height, normal, _scene.Samples[_covered[i].Sample].Area));
            }

            result[number] = contacts;
        });
        return result;
    }

    private Vector3[] PoseCloth(ClippingPose pose)
    {
        var result = new Vector3[_positions.Length];
        foreach (var point in _scene.ClothPoints)
            result[point] = Vector3.Transform(_positions[point], Blend(_scene.Weights[point], pose.Bones));
        return result;
    }

    private static Matrix4x4 Blend(in ViewerBoneWeights weights, Matrix4x4[] bones)
    {
        var result = new Matrix4x4();
        var total = 0;
        for (var i = 0; i < ViewerBoneWeights.Count; ++i)
        {
            if (weights.Amounts[i] == 0)
                continue;

            total += weights.Amounts[i];
            result += (weights.Bones[i] < bones.Length ? bones[weights.Bones[i]] : Matrix4x4.Identity) * (weights.Amounts[i] / 255f);
        }

        return total == 0 ? Matrix4x4.Identity : result;
    }

    /// <summary> Moves the gear out of the skin, and what is around it a little less. </summary>
    private void Push(List<Contact>[] contacts)
    {
        // In the shape of the model, since that is what gets saved. The pose that needs the most decides.
        var needs = new Dictionary<int, Vector3>();
        foreach (var (number, pose) in contacts.Index())
            foreach (var contact in pose)
                for (var i = 0; i < 3; ++i)
                {
                    var point = _scene.Cloth[contact.Triangle * 3 + i];
                    if (!Matrix4x4.Invert(Blend(_scene.Weights[point], _poses[number].Bones), out var back))
                        continue;

                    var need = Vector3.TransformNormal(contact.Direction * (contact.Depth + Margin), back);
                    var key = _scene.Same[point];
                    if (!needs.TryGetValue(key, out var known) || need.LengthSquared() > known.LengthSquared())
                        needs[key] = need;
                }

        var places = needs.Keys.Select(point => _scene.Positions[point]).ToArray();
        var values = needs.Values.ToArray();
        var grid = new PointGrid(places, SpreadReach);
        var moves = new Vector3[_positions.Length];
        Parallel.ForEach(_scene.ClothPoints, point =>
        {
            var direction = Vector3.Zero;
            var length = 0f;
            grid.Visit(_scene.Positions[point], (index, distance) =>
            {
                var share = 1f - distance / (SpreadReach * SpreadReach);
                share *= share;
                // Gear on the other side of a finger or between the legs stays.
                if (distance > 0f && _outward[point] != Vector3.Zero)
                    share *= Math.Clamp(Vector3.Dot(Vector3.Normalize(values[index]), _outward[point]) * 4f + 1f, 0f, 1f);
                direction += values[index] * share;
                length = MathF.Max(length, values[index].Length() * share);
            });

            if (direction.LengthSquared() > 1e-16f)
                moves[point] = Vector3.Normalize(direction) * length * _trust[point];
        });

        // Parts that keep their shape move as far as their middle would, but at least half as far as the farthest point.
        foreach (var group in _rigidPieces)
        {
            var sum = Vector3.Zero;
            var farthest = 0f;
            var count = 0;
            foreach (var point in group)
            {
                sum += moves[point];
                farthest = MathF.Max(farthest, moves[point].Length());
                ++count;
            }

            if (farthest <= 0f)
                continue;

            var move = sum / count;
            if (move.Length() < farthest / 2f && move.LengthSquared() > 1e-16f)
                move = Vector3.Normalize(move) * farthest / 2f;
            foreach (var point in group)
                moves[point] = move;
        }

        foreach (var point in _scene.ClothPoints)
        {
            var move = _positions[point] + moves[point] - _scene.Positions[point];
            if (move.Length() > _options.MaximumMove)
                move = Vector3.Normalize(move) * _options.MaximumMove;
            _positions[point] = _scene.Positions[point] + move;
        }
    }

    private Dictionary<MeshKey, Vector3[]> CollectMoves()
        => _scene.Parts.Where(part => !part.Mesh.IsSkin)
            .Select(part => (part.Key, Moves: Enumerable.Range(part.Start, part.Mesh.Vertices.Length)
                .Select(point => _positions[point] - _scene.Positions[point]).ToArray()))
            .Where(item => item.Moves.Any(move => move != Vector3.Zero))
            .DistinctBy(item => item.Key).ToDictionary(item => item.Key, item => item.Moves);
}
