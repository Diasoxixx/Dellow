using Dellow.Services.ClippingFix;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;

namespace Dellow.Services.LookTools;

/// <summary> Which of the two is changed to fit the other one. </summary>
public enum NeckSide
{
    Face,
    Body
}

/// <summary>
/// Closes the seam between the models of a face and a body. The points at the open edge of one go onto the edge of the other, and
/// get the same direction for the light and the same colors. This is what modders do by hand with a data transfer.
/// </summary>
internal static class NeckJoiner
{
    // In meters. Points this close are the same one.
    private const float SamePoint = 0.0002f;
    private const float Raster = 0.00005f;
    // An edge that is farther away than this belongs to something else, such as a collar without any neck.
    private const float LargestDistance = 0.025f;
    private const float LargestAverage = 0.015f;
    // Once around a neck is much more. The edges of the mouth and the eyes are shorter.
    private const float SmallestLength = 0.12f;
    // How far the skin next to the edge moves along.
    private const float SmallestFade = 0.01f;
    private const float FadePerMove = 3f;
    private const float SmallestFacing = 0.2f;
    private const float SmallestGap = 0.0001f;
    // In degrees. Models cannot store less.
    private const float SmallestAngle = 1.5f;
    private const float SmallestColorChange = 0.02f;

    private readonly record struct RimPoint(Vector3 Position, Vector3 Normal, Vector4 Color);

    /// <summary> An open edge of the skin, with the lines between its points. </summary>
    private sealed record Rim(RimPoint[] Points, (int First, int Second)[] Lines);

    /// <param name="Move"> How far the point goes. </param>
    private readonly record struct Joint(Vector3 Position, Vector3 Move, RimPoint Target);

    /// <param name="bodies"> The character as it is, and after that without clothes. </param>
    /// <returns> The changed look, or the same one if there is nothing to change, and a note for the user. </returns>
    public static (OutfitLabLook Look, string Note) Join(OutfitLabLook look, SnapshotModelReader reader, IReadOnlyList<ViewerModel> bodies, NeckSide side)
    {
        var faceMeshes = GetSkin(bodies[0], ViewerSurface.Face);
        if (faceMeshes.Length == 0)
            return (look, "The skin of the face could not be read.");

        var faceRims = FindRims(faceMeshes);
        var changes = new Dictionary<string, Joint[]>(StringComparer.OrdinalIgnoreCase);
        var hasNeck = false;
        foreach (var (body, isUndressed) in bodies.Select((body, index) => (body, index > 0)))
        {
            // Together, since the neck can be a model of its own.
            var skin = GetSkin(body, ViewerSurface.Skin);
            if (FindPair(faceRims, FindRims(skin)) is not var (face, neck))
                continue;

            hasNeck = true;
            if (side == NeckSide.Face)
            {
                var joints = Connect(face, neck);
                foreach (var path in GetPaths(faceMeshes, joints))
                    changes[path] = joints;
                // The skin that is shown decides, and the one below the clothes only without it.
                break;
            }

            // The body of the game would replace the one of other mods.
            var own = Connect(neck, face);
            foreach (var path in GetPaths(skin, own).Where(path => !isUndressed || look.Look.Files.ContainsKey(path)))
                changes.TryAdd(path, own);
            // The ring between them moves along, or it would come out of the skin.
            foreach (var ring in body.Meshes.Where(mesh => NeckRing.IsRing(mesh) && changes.Count > 0))
                changes.TryAdd(ring.ModelPath, own);
        }

        if (!hasNeck)
            return (look, "The edges of the face and the body are not next to each other, so there is no seam to close.");
        if (changes.Count == 0)
            return (look, "The body is not part of this look. Change the face instead.");

        var all = changes.Values.Distinct().SelectMany(joints => joints).ToArray();
        var gap = all.Max(joint => joint.Move.Length());
        var moves = new Dictionary<MeshKey, Vector3[]>();
        foreach (var mesh in bodies.SelectMany(body => body.Meshes))
            if (changes.TryGetValue(mesh.ModelPath, out var joints))
                moves.TryAdd(new MeshKey(mesh.ModelPath, mesh.MeshIndex), Array.ConvertAll(mesh.Vertices, vertex => GetMove(vertex.Position, joints)));

        var angle = 0f;
        var color = 0f;
        var changed = GearReshaper.Apply(reader, moves, look.Problems, (path, mesh, turns) =>
        {
            var joints = changes[path];
            for (var i = 0; i < mesh.Positions.Length; ++i)
            {
                // Less detailed versions of the model have their edge somewhere close.
                var place = mesh.Positions[i];
                if (FindTarget(place, joints) is not { } target || Vector3.Dot(mesh.Normals[i], target.Normal) < SmallestFacing)
                    continue;

                angle = Math.Max(angle, MathF.Acos(Math.Clamp(Vector3.Dot(mesh.Normals[i], target.Normal), -1f, 1f)) * 180f / MathF.PI);
                turns[i] = GetTurn(mesh.Normals[i], target.Normal);
                color = Math.Max(color, mesh.WriteColor(i, target.Color));
            }
        });

        if (gap < SmallestGap && angle < SmallestAngle && color < SmallestColorChange)
            return (look, "The models of the face and the body already fit together at the neck.");

        return (changed, Describe(gap, angle));
    }

    /// <summary> The lines where the face and the body meet, on each of them. </summary>
    /// <param name="bodies"> The character as it is, and after that without clothes. </param>
    public static (IReadOnlySet<(Vector3, Vector3)> Face, IReadOnlySet<(Vector3, Vector3)> Body) FindSeams(IReadOnlyList<ViewerModel> bodies)
    {
        var (faceLines, bodyLines) = (new HashSet<(Vector3, Vector3)>(), new HashSet<(Vector3, Vector3)>());
        var faces = FindRims(GetSkin(bodies[0], ViewerSurface.Face));
        foreach (var body in bodies)
            if (FindPair(faces, FindRims(GetSkin(body, ViewerSurface.Skin))) is var (face, neck))
            {
                faceLines.UnionWith(face.Lines.Select(line => GetLine(face.Points[line.First].Position, face.Points[line.Second].Position)));
                bodyLines.UnionWith(neck.Lines.Select(line => GetLine(neck.Points[line.First].Position, neck.Points[line.Second].Position)));
            }

        return (faceLines, bodyLines);
    }

    /// <summary> The same for both directions, and for points that are there more than once. </summary>
    public static (Vector3, Vector3) GetLine(Vector3 first, Vector3 second)
    {
        var (a, b) = (Vector3.Round(first / Raster), Vector3.Round(second / Raster));
        return (a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z)) < 0 ? (a, b) : (b, a);
    }

    private static ViewerMesh[] GetSkin(ViewerModel body, ViewerSurface surface)
        => body.Meshes.Where(mesh => mesh.TakesSkinPictures && mesh.Material.Surface == surface && !NeckRing.IsRing(mesh)).ToArray();

    private static string Describe(float gap, float angle)
    {
        var parts = new List<string>();
        if (gap >= SmallestGap)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"the edges were up to {gap * 1000f:0.0} mm apart"));
        if (angle >= SmallestAngle)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"the light was off by up to {angle:0}°"));
        return parts.Count == 0 ? "The colors of the points at the neck were different. Now they are the same."
            : $"At the neck, {string.Join(" and ", parts)}. Now they fit together.";
    }

    private static IEnumerable<string> GetPaths(IEnumerable<ViewerMesh> meshes, Joint[] joints)
        => meshes.Where(mesh => mesh.ModelPath.Length > 0 && mesh.Vertices.Any(vertex => joints.Any(joint => IsSame(joint.Position, vertex.Position))))
            .Select(mesh => mesh.ModelPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool IsSame(Vector3 first, Vector3 second)
        => Vector3.DistanceSquared(first, second) < SamePoint * SamePoint;

    /// <summary> Finds the edges where the skin ends. Points are often there more than once, for example where the texture has a seam. </summary>
    private static Rim[] FindRims(IReadOnlyList<ViewerMesh> meshes)
    {
        var places = new Dictionary<Vector3, int>();
        var points = new List<(Vector3 Position, Vector3 Normal, Vector4 Color, int Count)>();
        var lines = new Dictionary<(int, int), int>();
        foreach (var mesh in meshes)
        {
            var numbers = new int[mesh.Vertices.Length];
            Array.Fill(numbers, -1);
            for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (GetPlace(mesh, numbers, mesh.Indices[i]), GetPlace(mesh, numbers, mesh.Indices[i + 1]), GetPlace(mesh, numbers, mesh.Indices[i + 2]));
                if (a == b || b == c || c == a)
                    continue;

                foreach (var (first, second) in new[] { (a, b), (b, c), (c, a) })
                {
                    var key = (Math.Min(first, second), Math.Max(first, second));
                    lines[key] = lines.GetValueOrDefault(key) + 1;
                }
            }
        }

        var open = lines.Where(line => line.Value == 1).Select(line => line.Key).ToArray();
        var parents = Enumerable.Range(0, points.Count).ToArray();
        foreach (var (first, second) in open)
            parents[GetRoot(first)] = GetRoot(second);
        return open.GroupBy(line => GetRoot(line.Item1)).Select(group =>
        {
            var used = group.SelectMany(line => new[] { line.Item1, line.Item2 }).Distinct().ToArray();
            var numbers = used.Select((point, index) => (point, index)).ToDictionary(item => item.point, item => item.index);
            return new Rim(used.Select(index => points[index]).Select(point => new RimPoint(point.Position,
                    point.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(point.Normal) : Vector3.Zero, point.Color / point.Count)).ToArray(),
                group.Select(line => (numbers[line.Item1], numbers[line.Item2])).ToArray());
        }).Where(rim => rim.Lines.Sum(line => Vector3.Distance(rim.Points[line.First].Position, rim.Points[line.Second].Position)) > SmallestLength).ToArray();

        int GetRoot(int point)
        {
            while (parents[point] != point)
                point = parents[point] = parents[parents[point]];
            return point;
        }

        int GetPlace(ViewerMesh mesh, int[] numbers, int index)
        {
            if (numbers[index] >= 0)
                return numbers[index];

            var vertex = mesh.Vertices[index];
            var key = Vector3.Round(vertex.Position / Raster);
            if (!places.TryGetValue(key, out var place))
            {
                places[key] = place = points.Count;
                points.Add((vertex.Position, Vector3.Zero, Vector4.Zero, 0));
            }

            var point = points[place];
            points[place] = (point.Position, point.Normal + vertex.Normal, point.Color + vertex.Color, point.Count + 1);
            return numbers[index] = place;
        }
    }

    /// <summary> The two edges that are closest to each other all the way around. </summary>
    private static (Rim Face, Rim Body)? FindPair(Rim[] faces, Rim[] bodies)
    {
        (Rim, Rim)? result = null;
        var smallest = LargestAverage;
        foreach (var face in faces)
            foreach (var body in bodies)
            {
                // The larger of the two, as an edge can also have only a small part next to the other one.
                var distance = Math.Max(face.Points.Average(point => FindNearest(point.Position, body).Distance),
                    body.Points.Average(point => FindNearest(point.Position, face).Distance));
                if (distance < smallest)
                    (smallest, result) = (distance, (face, body));
            }

        return result;
    }

    private static (RimPoint Point, float Distance) FindNearest(Vector3 position, Rim rim)
    {
        var (result, smallest) = (default(RimPoint), float.MaxValue);
        foreach (var (first, second) in rim.Lines)
        {
            var (a, b) = (rim.Points[first], rim.Points[second]);
            var line = b.Position - a.Position;
            var part = Math.Clamp(Vector3.Dot(position - a.Position, line) / Math.Max(line.LengthSquared(), 1e-12f), 0f, 1f);
            var place = a.Position + line * part;
            var distance = Vector3.DistanceSquared(place, position);
            if (distance >= smallest)
                continue;

            smallest = distance;
            var normal = Vector3.Lerp(a.Normal, b.Normal, part);
            result = new RimPoint(place, normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : a.Normal, Vector4.Lerp(a.Color, b.Color, part));
        }

        return (result, MathF.Sqrt(smallest));
    }

    /// <summary> Finds where each point of the edge has to go. </summary>
    private static Joint[] Connect(Rim changed, Rim other)
    {
        var targets = Array.ConvertAll(changed.Points, point => FindNearest(point.Position, other).Point);
        // Corners of the other edge need a point of their own, or there would be a small hole next to them.
        foreach (var corner in other.Points)
        {
            var nearest = Enumerable.Range(0, changed.Points.Length).MinBy(i => Vector3.DistanceSquared(changed.Points[i].Position, corner.Position));
            var own = other.Points.MinBy(point => Vector3.DistanceSquared(point.Position, changed.Points[nearest].Position));
            if (own.Position == corner.Position)
                targets[nearest] = corner;
        }

        return changed.Points.Select((point, i) => new Joint(point.Position, targets[i].Position - point.Position, targets[i]))
            .Where(joint => joint.Move.Length() < LargestDistance).ToArray();
    }

    /// <summary> The skin next to the edge moves along, and less the farther away it is. </summary>
    private static Vector3 GetMove(Vector3 position, Joint[] joints)
    {
        var nearest = joints.MinBy(joint => Vector3.DistanceSquared(joint.Position, position));
        var distance = Vector3.Distance(nearest.Position, position);
        if (distance < SamePoint)
            return nearest.Move;

        var (sum, total, reach) = (Vector3.Zero, 0f, 0f);
        foreach (var joint in joints)
        {
            var weight = MathF.Exp((distance * distance - Vector3.DistanceSquared(joint.Position, position)) / (distance * distance + 1e-6f));
            sum += joint.Move * weight;
            reach += joint.Move.Length() * weight;
            total += weight;
        }

        var part = Math.Clamp(1f - distance / Math.Max(SmallestFade, reach / total * FadePerMove), 0f, 1f);
        return sum / total * (part * part * (3f - 2f * part));
    }

    private static RimPoint? FindTarget(Vector3 position, Joint[] joints)
    {
        var nearest = joints.MinBy(joint => Vector3.DistanceSquared(joint.Position, position));
        return IsSame(nearest.Position, position) ? nearest.Target : null;
    }

    private static Quaternion GetTurn(Vector3 from, Vector3 to)
    {
        var axis = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(axis, 1f + Vector3.Dot(from, to)));
    }
}
