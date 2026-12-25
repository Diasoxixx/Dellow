using System.Threading;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.ClippingFix;

/// <param name="Bones"> How the points of each bone of the model move, as for the renderer. </param>
public sealed record ClippingPose(string Name, Matrix4x4[] Bones);

/// <param name="MaximumMove"> How far the gear may move, in meters. </param>
/// <param name="Unchanged"> The paths of the models that keep their shape. </param>
public sealed record ClippingOptions(float MaximumMove, IReadOnlySet<string>? Unchanged = null);

/// <summary> How much skin comes through the gear in a pose, in square meters. </summary>
public readonly record struct ClippingArea(string Pose, float Before, float After);

/// <summary> How much skin comes through one piece of gear, in square meters for all poses together. </summary>
public readonly record struct ClippingGearArea(float Before, float After);

/// <param name="Moves"> How far each point of a mesh moves. Only has the meshes that change. </param>
/// <param name="CoveredArea"> How much skin is below gear, in square meters. </param>
public sealed record ClippingResult(IReadOnlyDictionary<MeshKey, Vector3[]> Moves, IReadOnlyList<ClippingArea> Areas,
    float CoveredArea)
{
    /// <summary> The gear that skin comes through, by the path of its model. </summary>
    public required IReadOnlyDictionary<string, ClippingGearArea> Gear { get; init; }

    /// <summary> Gives some of the gear its old shape back, and measures what comes through then. </summary>
    /// <remarks> Always starts from everything that was fixed. Takes a moment, and can be used from any thread. </remarks>
    public required Func<IReadOnlySet<string>, ClippingResult> KeepUnchanged { get; init; }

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
    // Skin with other skin this close in front of it is in a fold, such as behind a bent knee, where nobody can see it.
    private const float FoldWidth = 0.04f;
    // How many of the directions that a place is looked at from can have skin in front of it.
    private const int LargestHiddenViews = 2;
    // Parts that keep their shape stay if they would have to go in different directions at once.
    private const float SmallestAgreement = 0.5f;
    // How often the moves are evened out between neighbors, so that the gear stays smooth.
    private const int SmoothingSteps = 4;
    // Gear that goes away from the skin more steeply than this is not what covers it.
    private const float SmallestAlignment = 0.35f;
    // Gear around a place that moves follows a little, so that there are no dents and all layers stay in order.
    private const float SpreadReach = 0.03f;
    // How much less gear moves the next time if it only got worse there.
    private const float Caution = 0.3f;
    private const int Rounds = 10;
    // Moving one side of a tight place can make it worse until the other side moves too, so the first rounds may do that.
    private const int FreeRounds = 4;
    // How much more skin than before may come through in one pose, which is about two of the places that are checked,
    private const float Allowance = 0.5f / 10000f;
    // and this share of what came through in it before.
    private const float AllowedShare = 0.02f;
    private const int RepairRounds = 8;

    // The game keeps running in the meantime.
    private static readonly ParallelOptions Threads = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    private readonly ClippingScene _scene;
    private readonly IReadOnlyList<ClippingPose> _poses;
    private readonly ClippingOptions _options;

    private readonly Vector3[] _positions;
    // Which way is out of the skin for each point of the gear, or zero if there is no skin near it.
    private readonly Vector3[] _outward;
    // From zero to one, how much of what a point of the gear should move it does.
    private readonly float[] _trust;
    // The places that may not move, for the first of all points in the same place.
    private readonly bool[] _pinned;
    // The points of each part that keeps its shape.
    private readonly int[][] _rigidPieces;
    // The ones of them that go around something, such as bracelets. They have skin on all sides, so they stay where they are.
    private readonly HashSet<int> _wrapped;
    // The samples that gear covers, and the triangles that each of them can be below.
    private readonly (int Sample, int[] Triangles)[] _covered;
    private readonly (Vector3 Position, Vector3 Normal)[][] _skin;
    // All of the skin in each pose, to find out what is hidden by it.
    private readonly SkinShape[] _shapes;
    // Whether each of the covered samples can be seen in each pose. Zero if that is not known yet.
    private readonly sbyte[][] _visible;
    // The connected points of the gear, for the first of all points in the same place.
    private readonly int[][] _neighbors;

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
        _pinned = FindPinned(options.Unchanged);
        _outward = FindOutward();
        _rigidPieces = _scene.ClothPoints.Where(point => _scene.IsRigid[_scene.Piece[point]]).GroupBy(point => _scene.Piece[point])
            .Select(piece => piece.ToArray()).ToArray();
        _wrapped = _rigidPieces.Where(IsWrapped).Select(piece => _scene.Piece[piece[0]]).ToHashSet();
        _neighbors = FindNeighbors();
        _shapes = _poses.AsParallel().AsOrdered().WithDegreeOfParallelism(Threads.MaxDegreeOfParallelism)
            .Select(pose => new SkinShape(_scene, pose.Bones)).ToArray();
        _covered = FindCovered();
        _skin = Array.ConvertAll(_shapes, shape => Array.ConvertAll(_covered,
            item => GetSkin(_scene.Samples[item.Sample], shape.Positions, shape.Normals)));
        _visible = Array.ConvertAll(_shapes, _ => new sbyte[_covered.Length]);
    }

    public static ClippingResult Fix(ViewerModel model, IReadOnlyList<ClippingPose> poses, ClippingOptions options,
        Action<float>? progress = null, CancellationToken cancellation = default)
        => new ClippingFixer(model, poses, options).Run(progress, cancellation);

    private ClippingResult Run(Action<float>? progress, CancellationToken cancellation)
    {
        var original = Measure(_positions);
        var contacts = original;
        var best = (Area: GetArea(original), Contacts: original, Positions: (Vector3[])_positions.Clone());
        // The best one that is not clearly worse than before in any pose.
        var fair = best;
        for (var i = 0; i < Rounds && best.Area > 0f; ++i)
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Invoke((i + 1f) / (Rounds + 1f));
            var previous = (Vector3[])_positions.Clone();
            if (!Push(contacts))
                break;

            var next = Measure(_positions);
            var isLastFree = i == FreeRounds - 1;
            if (i >= FreeRounds - 1
                && UndoWorse(isLastFree ? original : contacts, next, isLastFree ? _scene.Positions : previous, _positions, _trust))
                next = Measure(_positions);

            contacts = next;
            var area = GetArea(contacts);
            if (area < best.Area)
                best = (area, contacts, (Vector3[])_positions.Clone());
            if (area < fair.Area && !FindWorsePoses(original, contacts).Any())
                fair = (area, contacts, (Vector3[])_positions.Clone());
        }

        // A lot less skin in one pose must not be paid for with more of it in another one.
        if (FindWorsePoses(original, best.Contacts).Any())
        {
            var (positions, contactsLeft) = Repair(original, best.Positions, best.Contacts, cancellation);
            var area = GetArea(contactsLeft);
            best = area < fair.Area ? (area, contactsLeft, positions) : fair;
        }

        return CreateResult(best.Positions, best.Contacts);

        ClippingResult CreateResult(Vector3[] positions, List<Contact>[] after)
            => new(CollectMoves(positions),
                _poses.Select((pose, i) => new ClippingArea(pose.Name, original[i].Sum(contact => contact.Area),
                    after[i].Sum(contact => contact.Area))).ToArray(),
                _covered.Sum(item => _scene.Samples[item.Sample].Area))
            {
                Gear = GetGearAreas(original, after),
                KeepUnchanged = Keep
            };

        // From all of the fixes again, so that gear that was left out before can come back.
        ClippingResult Keep(IReadOnlySet<string> unchanged)
        {
            var pinned = FindPinned(unchanged);
            var kept = best.Positions.Select((position, i) => pinned[_scene.Same[i]] ? _scene.Positions[i] : position).ToArray();
            var (positions, contactsLeft) = Repair(original, kept, Measure(kept), CancellationToken.None);
            return CreateResult(positions, contactsLeft);
        }

        static float GetArea(List<Contact>[] contacts)
            => contacts.Sum(pose => pose.Sum(contact => contact.Area));
    }

    private static IEnumerable<int> FindWorsePoses(List<Contact>[] before, List<Contact>[] after)
        => Enumerable.Range(0, before.Length).Where(i =>
        {
            var area = before[i].Sum(contact => contact.Area);
            return after[i].Sum(contact => contact.Area) > area * (1f + AllowedShare) + Allowance;
        });

    /// <summary>
    /// Gives the gear its old shape back around the places where a pose got worse, until none is clearly worse than before.
    /// If that does not work, all of it keeps its old shape.
    /// </summary>
    private (Vector3[] Positions, List<Contact>[] Contacts) Repair(List<Contact>[] original, Vector3[] shape, List<Contact>[] contacts,
        CancellationToken cancellation)
    {
        var positions = (Vector3[])shape.Clone();
        for (var i = 0; i <= RepairRounds; ++i)
        {
            cancellation.ThrowIfCancellationRequested();
            var worse = FindWorsePoses(original, contacts).ToArray();
            if (worse.Length == 0)
                return (positions, contacts);

            if (i == RepairRounds || !UndoWorse(Array.ConvertAll(worse, pose => original[pose]),
                    Array.ConvertAll(worse, pose => contacts[pose]), _scene.Positions, positions))
                break;

            contacts = Measure(positions);
        }

        return ((Vector3[])_scene.Positions.Clone(), original);
    }

    private Dictionary<string, ClippingGearArea> GetGearAreas(List<Contact>[] before, List<Contact>[] after)
    {
        var result = new Dictionary<string, ClippingGearArea>(StringComparer.OrdinalIgnoreCase);
        foreach (var contact in before.SelectMany(pose => pose))
        {
            var path = GetPart(contact);
            var known = result.GetValueOrDefault(path);
            result[path] = known with { Before = known.Before + contact.Area };
        }

        foreach (var contact in after.SelectMany(pose => pose))
        {
            var path = GetPart(contact);
            var known = result.GetValueOrDefault(path);
            result[path] = known with { After = known.After + contact.Area };
        }

        return result;

        string GetPart(Contact contact)
        {
            var point = _scene.Cloth[contact.Triangle * 3];
            return _scene.Parts.Last(part => part.Start <= point).Key.ModelPath;
        }
    }

    /// <summary> Gear that meets other gear that stays has to stay there too, or there would be a gap between them. </summary>
    private bool[] FindPinned(IReadOnlySet<string>? unchanged)
    {
        var result = new bool[_scene.Positions.Length];
        if (unchanged is not { Count: > 0 })
            return result;

        foreach (var part in _scene.Parts.Where(part => !part.Mesh.IsSkin && unchanged.Contains(part.Key.ModelPath)))
            for (var i = 0; i < part.Mesh.Vertices.Length; ++i)
                result[_scene.Same[part.Start + i]] = true;
        return result;
    }

    private bool IsWrapped(int[] piece)
    {
        var near = piece.Where(point => _outward[point] != Vector3.Zero).ToArray();
        return near.Aggregate(Vector3.Zero, (sum, point) => sum + _outward[point]).Length() < near.Length * SmallestAgreement;
    }

    private Vector3[] FindOutward()
    {
        var skin = Array.ConvertAll(_scene.Samples, sample => GetSkin(sample, _scene.Positions, _scene.Normals));
        var grid = new PointGrid(Array.ConvertAll(skin, place => place.Position), SpreadReach);
        var result = new Vector3[_positions.Length];
        Parallel.ForEach(_scene.ClothPoints, Threads, point =>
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
    /// <param name="positions"> The shape to change. </param>
    /// <param name="trust"> Is made smaller where something is taken back, so that the gear moves less there next time. </param>
    /// <returns> Whether anything was taken back. </returns>
    private bool UndoWorse(List<Contact>[] before, List<Contact>[] after, Vector3[] previous, Vector3[] positions,
        float[]? trust = null)
    {
        // Compared around each place, since gear that moves is not hit at the same points again.
        var changes = new Dictionary<(int, int, int), (float Change, Vector3 Sum, int Count)>();
        Add(before, -1f);
        Add(after, 1f);
        var worse = changes.Values.Where(item => item.Change > 0f).Select(item => item.Sum / item.Count).ToArray();
        if (worse.Length == 0)
            return false;

        var grid = new PointGrid(worse, SpreadReach);
        var amounts = new float[positions.Length];
        Parallel.ForEach(_scene.ClothPoints, Threads, point =>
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
            positions[point] = Vector3.Lerp(positions[point], previous[point], amounts[point]);
            if (trust != null)
                trust[point] *= 1f - amounts[point] * (1f - Caution);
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
        // Triangles are in every cell that they reach into, and this is the first one.
        var firstCells = middles.Select((_, i) => GetCell(Vector3.Min(_positions[cloth[i * 3]],
            Vector3.Min(_positions[cloth[i * 3 + 1]], _positions[cloth[i * 3 + 2]])), Slide)).ToArray();
        // Small parts are not there to cover the skin. They only move along with the gear that they are on.
        var cells = CreateCells(cloth, _positions,
            triangle => _scene.Piece[cloth[triangle * 3]] is var piece && !_scene.IsSmall[piece] && !_wrapped.Contains(piece));

        var edges = new PointGrid(_scene.Edges, TuckWidth);
        var hits = new (int Triangle, float Height, Vector3 Place)?[_scene.Samples.Length];
        Parallel.For(0, hits.Length, Threads, i =>
        {
            var (position, normal) = GetSkin(_scene.Samples[i], _positions, _scene.Normals);
            if (normal == Vector3.Zero)
                return;

            (int Triangle, float Height)? cover = null;
            var last = (int.MinValue, 0, 0);
            for (var height = -RestDepth; height <= Reach; height += Slide / 2f)
            {
                var cell = GetCell(position + normal * height, Slide);
                if (cell == last)
                    continue;

                last = cell;
                if (cells.TryGetValue(cell, out var list) && FindCover(position, normal, CollectionsMarshal.AsSpan(list), RestDepth) is { } found
                    && (cover == null || found.Height > cover.Value.Height))
                    cover = found;
            }

            if (cover is { } hit && _shapes[0].IsVisible(position, normal))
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
        return Enumerable.Range(0, hits.Length).AsParallel().AsOrdered().WithDegreeOfParallelism(Threads.MaxDegreeOfParallelism).Where(i => hits[i] is { } hit
                && _scene.Piece[cloth[hit.Triangle * 3]] is var piece && hidden[piece] <= all[piece] * LargestHiddenShare
                && (hit.Height >= 0f || !edges.HasAny(hit.Place)))
            .Select(i =>
            {
                var place = hits[i]!.Value.Place;
                var cell = GetCell(place, CellSize);
                return (i, lists.GetOrAdd(cell, key => new Lazy<int[]>(() => FindAround(key))).Value);
            }).ToArray();

        int[] FindAround((int X, int Y, int Z) cell)
        {
            var center = (new Vector3(cell.X, cell.Y, cell.Z) + new Vector3(0.5f)) * CellSize;
            var minimum = GetCell(center - new Vector3(Slide), Slide);
            var maximum = GetCell(center + new Vector3(Slide), Slide);
            var result = new List<int>();
            for (var x = minimum.X; x <= maximum.X; ++x)
                for (var y = minimum.Y; y <= maximum.Y; ++y)
                    for (var z = minimum.Z; z <= maximum.Z; ++z)
                    {
                        if (!cells.TryGetValue((x, y, z), out var list))
                            continue;

                        foreach (var i in list)
                        {
                            // Only once for each triangle.
                            var first = firstCells[i];
                            if (x == Math.Max(minimum.X, first.X) && y == Math.Max(minimum.Y, first.Y) && z == Math.Max(minimum.Z, first.Z)
                                && Vector3.Distance(middles[i], center) < Slide + sizes[i])
                                result.Add(i);
                        }
                    }
            return result.ToArray();
        }
    }

    /// <summary> The triangles that reach into each cell. </summary>
    private static Dictionary<(int X, int Y, int Z), List<int>> CreateCells(int[] corners, Vector3[] positions,
        Func<int, bool>? isIncluded = null)
    {
        var result = new Dictionary<(int, int, int), List<int>>();
        for (var i = 0; i < corners.Length / 3; ++i)
        {
            if (isIncluded?.Invoke(i) == false)
                continue;

            var (a, b, c) = (positions[corners[i * 3]], positions[corners[i * 3 + 1]], positions[corners[i * 3 + 2]]);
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

    private static (int X, int Y, int Z) GetCell(Vector3 place, float size)
        => ((int)MathF.Floor(place.X / size), (int)MathF.Floor(place.Y / size), (int)MathF.Floor(place.Z / size));

    private static (Vector3 Position, Vector3 Normal) GetSkin(in ClippingScene.Sample sample, Vector3[] positions, Vector3[] normals)
    {
        var position = positions[sample.A] * sample.Weights.X + positions[sample.B] * sample.Weights.Y
                                                              + positions[sample.C] * sample.Weights.Z;
        var normal = normals[sample.A] * sample.Weights.X + normals[sample.B] * sample.Weights.Y + normals[sample.C] * sample.Weights.Z;
        return (position, normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : Vector3.Zero);
    }

    /// <summary> The outermost gear above a place on the skin or, if there is none, the gear just below it. </summary>
    private (int Triangle, float Height)? FindCover(Vector3 position, Vector3 normal, ReadOnlySpan<int> triangles, float depth,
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
        var toStart = position - a;
        var u = Vector3.Dot(toStart, p) / determinant;
        // Most triangles are somewhere else, so this comes first.
        if (u is < 0f or > 1f)
            return null;
        if (determinant * determinant < SmallestAlignment * SmallestAlignment * Vector3.Cross(ab, ac).LengthSquared() || determinant == 0f)
            return null;

        var q = Vector3.Cross(toStart, ab);
        var v = Vector3.Dot(normal, q) / determinant;
        return v < 0f || u + v > 1f ? null : Vector3.Dot(ac, q) / determinant;
    }

    /// <summary> Finds the skin that comes through the gear in each pose. </summary>
    private List<Contact>[] Measure(Vector3[] shape)
    {
        var result = new List<Contact>[_poses.Count];
        Parallel.For(0, _poses.Count, Threads, number =>
        {
            var positions = PoseCloth(shape, _poses[number]);
            var contacts = new List<Contact>();
            for (var i = 0; i < _covered.Length; ++i)
            {
                var (position, normal) = _skin[number][i];
                if (FindCover(position, normal, _covered[i].Triangles, PosedDepth, positions) is { Height: < 0f } hit
                    && IsVisible(number, i))
                    contacts.Add(new Contact(hit.Triangle, -hit.Height, normal, _scene.Samples[_covered[i].Sample].Area));
            }

            result[number] = contacts;
        });
        return result;
    }

    private bool IsVisible(int pose, int number)
    {
        ref var known = ref _visible[pose][number];
        if (known == 0)
            known = (sbyte)(_shapes[pose].IsVisible(_skin[pose][number].Position, _skin[pose][number].Normal) ? 1 : -1);
        return known > 0;
    }

    private Vector3[] PoseCloth(Vector3[] shape, ClippingPose pose)
    {
        var result = new Vector3[_positions.Length];
        foreach (var point in _scene.ClothPoints)
            result[point] = Vector3.Transform(shape[point], Blend(_scene.Weights[point], pose.Bones));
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
    /// <returns> Whether there was anything that may move. </returns>
    private bool Push(List<Contact>[] contacts)
    {
        // In the shape of the model, since that is what gets saved. The pose that needs the most decides.
        var needs = new Dictionary<int, Vector3>();
        foreach (var (number, pose) in contacts.Index())
            foreach (var contact in pose)
                for (var i = 0; i < 3; ++i)
                {
                    var point = _scene.Cloth[contact.Triangle * 3 + i];
                    if (_pinned[_scene.Same[point]]
                        || !Matrix4x4.Invert(Blend(_scene.Weights[point], _poses[number].Bones), out var back))
                        continue;

                    var need = Vector3.TransformNormal(contact.Direction * (contact.Depth + Margin), back);
                    var key = _scene.Same[point];
                    if (!needs.TryGetValue(key, out var known) || need.LengthSquared() > known.LengthSquared())
                        needs[key] = need;
                }

        if (needs.Count == 0)
            return false;

        var places = needs.Keys.Select(point => _scene.Positions[point]).ToArray();
        var values = needs.Values.ToArray();
        var grid = new PointGrid(places, SpreadReach);
        var moves = new Vector3[_positions.Length];
        Parallel.ForEach(_scene.ClothPoints, Threads, point =>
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

            if (direction.LengthSquared() > 1e-16f && !_pinned[_scene.Same[point]])
                moves[point] = Vector3.Normalize(direction) * length * _trust[point];
        });

        // Parts that keep their shape move as far as their middle would, but at least half as far as the farthest point.
        foreach (var piece in _rigidPieces)
        {
            var sum = piece.Aggregate(Vector3.Zero, (total, point) => total + moves[point]);
            var length = piece.Sum(point => moves[point].Length());
            var farthest = piece.Max(point => moves[point].Length());
            var move = length <= 0f || _wrapped.Contains(_scene.Piece[piece[0]])
                                       || piece.Any(point => _pinned[_scene.Same[point]]) || sum.Length() < length * SmallestAgreement
                ? Vector3.Zero
                : Vector3.Normalize(sum) * MathF.Max(sum.Length() / piece.Length, farthest / 2f);
            foreach (var point in piece)
                moves[point] = move;
        }

        foreach (var point in _scene.ClothPoints)
        {
            var move = _positions[point] + moves[point] - _scene.Positions[point];
            if (move.Length() > _options.MaximumMove)
                move = Vector3.Normalize(move) * _options.MaximumMove;
            _positions[point] = _scene.Positions[point] + move;
        }

        Smooth(needs.Keys);
        return true;
    }

    private int[][] FindNeighbors()
    {
        var sets = new HashSet<int>?[_positions.Length];
        for (var i = 0; i < _scene.Cloth.Length; i += 3)
            for (var j = 0; j < 3; ++j)
            {
                var (a, b) = (_scene.Same[_scene.Cloth[i + j]], _scene.Same[_scene.Cloth[i + (j + 1) % 3]]);
                if (a == b)
                    continue;

                (sets[a] ??= []).Add(b);
                (sets[b] ??= []).Add(a);
            }

        return Array.ConvertAll(sets, set => set?.ToArray() ?? []);
    }

    /// <summary> Evens out how far neighbors move. </summary>
    /// <param name="needed"> The points that have to move this far. What is around them comes along. </param>
    private void Smooth(IReadOnlyCollection<int> needed)
    {
        // The first point in a place may be one of the skin, so the moves of the gear are collected there.
        var moves = new Vector3[_positions.Length];
        foreach (var point in _scene.ClothPoints)
            moves[_scene.Same[point]] = _positions[point] - _scene.Positions[point];
        var next = new Vector3[_positions.Length];
        var full = needed.Select(point => (Point: point, Move: moves[point])).ToArray();
        for (var step = 0; step < SmoothingSteps; ++step)
        {
            // Only the last step may make sharp bumps lower.
            if (step > 0)
                foreach (var (point, move) in full)
                    moves[point] = move;
            for (var i = 0; i < moves.Length; ++i)
            {
                var sum = Vector3.Zero;
                foreach (var other in _neighbors[i])
                    sum += moves[other];
                next[i] = _pinned[i] ? Vector3.Zero : _neighbors[i].Length == 0 ? moves[i] : (moves[i] + sum / _neighbors[i].Length) / 2f;
            }

            (moves, next) = (next, moves);
        }

        foreach (var point in _scene.ClothPoints)
        {
            var move = moves[_scene.Same[point]];
            // Nothing should go into the skin because of what is next to it.
            var inward = MathF.Min(Vector3.Dot(move, _outward[point]), 0f);
            _positions[point] = _scene.Positions[point] + move - _outward[point] * inward;
        }

        // Parts that keep their shape are taken out of the skin as a whole, or they would bend.
        foreach (var piece in _rigidPieces)
        {
            var (move, outward) = piece.Aggregate((Move: Vector3.Zero, Outward: Vector3.Zero),
                (sum, point) => (sum.Move + moves[_scene.Same[point]], sum.Outward + _outward[point]));
            move /= piece.Length;
            if (outward.LengthSquared() > 1e-8f)
            {
                outward = Vector3.Normalize(outward);
                move -= outward * MathF.Min(Vector3.Dot(move, outward), 0f);
            }

            foreach (var point in piece)
                _positions[point] = _scene.Positions[point] + move;
        }
    }

    private Dictionary<MeshKey, Vector3[]> CollectMoves(Vector3[] positions)
        => _scene.Parts.Where(part => !part.Mesh.IsSkin)
            .Select(part => (part.Key, Moves: Enumerable.Range(part.Start, part.Mesh.Vertices.Length)
                .Select(point => positions[point] - _scene.Positions[point]).ToArray()))
            .Where(item => item.Moves.Any(move => move != Vector3.Zero))
            .DistinctBy(item => item.Key).ToDictionary(item => item.Key, item => item.Moves);

    /// <summary> The skin in one pose. It never changes. </summary>
    private sealed class SkinShape
    {
        private readonly int[] _corners;
        private readonly Dictionary<(int X, int Y, int Z), List<int>> _cells;

        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }

        public SkinShape(ClippingScene scene, Matrix4x4[] bones)
        {
            _corners = scene.Skin;
            Positions = new Vector3[scene.Positions.Length];
            Normals = new Vector3[scene.Positions.Length];
            foreach (var point in _corners.Distinct())
            {
                var matrix = Blend(scene.Weights[point], bones);
                Positions[point] = Vector3.Transform(scene.Positions[point], matrix);
                Normals[point] = Vector3.TransformNormal(scene.Normals[point], matrix);
            }

            _cells = CreateCells(_corners, Positions);
        }

        /// <summary> Whether there is no other skin right in front of a place, from most directions. </summary>
        public bool IsVisible(Vector3 position, Vector3 normal)
        {
            var side = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Y) < 0.8f ? Vector3.UnitY : Vector3.UnitX));
            var other = Vector3.Cross(normal, side);
            Vector3[] directions = [normal, normal + side, normal - side, normal + other, normal - other];
            var hidden = 0;
            for (var i = 0; i < directions.Length; ++i)
            {
                // The rest cannot change it anymore.
                if (hidden + directions.Length - i <= LargestHiddenViews)
                    return true;
                if (IsBlocked(position, Vector3.Normalize(directions[i])) && ++hidden > LargestHiddenViews)
                    return false;
            }

            return true;
        }

        private bool IsBlocked(Vector3 position, Vector3 direction)
        {
            // Closer than this, it is the same skin.
            const float ownWidth = 0.002f;
            var last = (int.MinValue, 0, 0);
            for (var length = 0f; length <= FoldWidth; length += Slide / 3f)
            {
                var cell = GetCell(position + direction * length, Slide);
                if (cell == last)
                    continue;

                last = cell;
                if (_cells.TryGetValue(cell, out var list))
                    foreach (var triangle in list)
                        if (GetHeight(position, direction, Positions[_corners[triangle * 3]], Positions[_corners[triangle * 3 + 1]],
                                Positions[_corners[triangle * 3 + 2]]) is > ownWidth and < FoldWidth)
                            return true;
            }

            return false;
        }
    }
}
