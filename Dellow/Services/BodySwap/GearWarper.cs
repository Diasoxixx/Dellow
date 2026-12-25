using System.Threading;

namespace Dellow.Services.BodySwap;

/// <summary> Finds out how the points of a piece of gear move when the body below it changes. </summary>
internal static class GearWarper
{
    // Points this close are the same one. Models have many of them, for example where the texture has a seam.
    private const float SamePoint = 0.0001f;
    // Small parts, such as buckles, keep their shape.
    private const float RigidSize = 0.05f;
    // The same for larger ones that do not bend at all, such as armor plates, unless they would not fit anymore.
    private const float StiffSize = 0.2f;
    private const float LargestStiffDifference = 0.003f;
    // Clothes move evenly over about this distance, since the points of the body are not close enough to each other for all details.
    private const float Softness = 0.015f;
    private const int SofteningSteps = 24;
    // A side of a triangle that gets this much longer sticks out as a spike.
    private const float LargestStretch = 2.5f;
    private const int SmoothingSteps = 20;

    // The game keeps running in the meantime.
    public static readonly int ThreadCount = Math.Max(1, Environment.ProcessorCount / 2);

    /// <param name="kind"> The layout of the skin texture of the body. </param>
    /// <returns> The moves of all points of each mesh. </returns>
    public static Vector3[][] GetMoves(IReadOnlyList<GearMesh> meshes, BodyWarp warp, string kind, CancellationToken cancellation)
    {
        warp = warp.FitTo(meshes.Where(mesh => mesh.SkinKind == kind).SelectMany(mesh => mesh.Uvs.Zip(mesh.Positions)));
        var (places, numbers) = FindPlaces(meshes);
        var moves = new Vector3[places.Count];
        var skin = new (Vector3 Sum, int Count)[places.Count];
        foreach (var (mesh, own) in meshes.Zip(numbers))
            if (mesh.SkinKind == kind)
                for (var i = 0; i < own.Length; ++i)
                {
                    var (sum, count) = skin[own[i]];
                    skin[own[i]] = (sum + warp.GetSkinMove(mesh.Uvs[i], mesh.Positions[i]), count + 1);
                }

        // Everything at the same place moves the same, so that nothing tears.
        var isSkin = Array.ConvertAll(skin, item => item.Count > 0);
        var options = new ParallelOptions { MaxDegreeOfParallelism = ThreadCount, CancellationToken = cancellation };
        Parallel.For(0, places.Count, options, i => moves[i] = isSkin[i] ? skin[i].Sum / skin[i].Count : warp.GetMove(places[i]));
        var neighbors = FindNeighbors(meshes, places, numbers);
        moves = Soften(moves, neighbors, isSkin);
        // The skin of the gear itself is the best guide, but it is often left out below the clothes.
        var triangles = meshes.Zip(numbers).Where(item => item.First.SkinKind == kind)
            .SelectMany(item => item.First.Indices.Select(index => item.Second[index])).ToArray();
        var before = new BodySurface(places, triangles, BodySurface.LargestHeight);
        var after = new BodySurface(places.Zip(moves, (place, move) => place + move).ToArray(), triangles, BodySurface.LargestHeight);
        var corrections = new Vector3[places.Count];
        Parallel.For(0, places.Count, options, i => corrections[i] = isSkin[i]
            ? Vector3.Zero
            : BodySurface.GetCorrection(before, after, places[i], moves[i]) ?? warp.GetCorrection(places[i], moves[i]));
        corrections = Soften(corrections, neighbors, isSkin);
        for (var i = 0; i < moves.Length; ++i)
            moves[i] += corrections[i];
        // Evening out can push tight clothes back into the skin.
        Parallel.For(0, places.Count, options, i =>
        {
            if (!isSkin[i])
                moves[i] += before.GetLift(after, places[i], moves[i]);
        });
        RemoveFolds(meshes, places, numbers, neighbors, moves);
        KeepRigid(meshes, places, numbers, moves, isSkin);
        return Array.ConvertAll(numbers, own => Array.ConvertAll(own, number => moves[number]));
    }

    /// <summary> The connected points, and how much they pull each other along. </summary>
    private static (int Other, float Weight)[][] FindNeighbors(IReadOnlyList<GearMesh> meshes, List<Vector3> places, int[][] numbers)
    {
        var lines = new HashSet<(int, int)>();
        foreach (var (mesh, own) in meshes.Zip(numbers))
            for (var i = 0; i < mesh.Indices.Length; ++i)
            {
                var (first, second) = (own[mesh.Indices[i]], own[mesh.Indices[i % 3 == 2 ? i - 2 : i + 1]]);
                if (first != second)
                    lines.Add((Math.Min(first, second), Math.Max(first, second)));
            }

        var counts = new int[places.Count];
        foreach (var (first, second) in lines)
        {
            ++counts[first];
            ++counts[second];
        }

        var result = Array.ConvertAll(counts, count => new (int, float)[count]);
        foreach (var (first, second) in lines)
        {
            var weight = Softness * Softness / MathF.Max(Vector3.DistanceSquared(places[first], places[second]), Softness * Softness / 100f);
            result[first][--counts[first]] = (second, weight);
            result[second][--counts[second]] = (first, weight);
        }

        return result;
    }

    /// <summary> Evens out the differences between neighbors. The skin stays as it is. </summary>
    private static Vector3[] Soften(Vector3[] moves, (int Other, float Weight)[][] neighbors, bool[] isSkin)
    {
        var (current, next) = ((Vector3[])moves.Clone(), new Vector3[moves.Length]);
        for (var step = 0; step < SofteningSteps; ++step)
        {
            for (var i = 0; i < moves.Length; ++i)
            {
                var (sum, total) = (moves[i], 1f);
                if (!isSkin[i])
                    foreach (var (other, weight) in neighbors[i])
                    {
                        sum += current[other] * weight;
                        total += weight;
                    }

                next[i] = sum / total;
            }

            (current, next) = (next, current);
        }

        return current;
    }

    /// <summary>
    /// Where the skin of a body is uneven or hard to find, a few points can go another way than the ones around them. Triangles
    /// that would turn inside out or become spikes get the moves of their surroundings instead.
    /// </summary>
    private static void RemoveFolds(IReadOnlyList<GearMesh> meshes, List<Vector3> places, int[][] numbers,
        (int Other, float Weight)[][] neighbors, Vector3[] moves)
    {
        var triangles = meshes.Zip(numbers).SelectMany(item => item.First.Indices.Select(index => item.Second[index])).ToArray();
        var folded = new HashSet<int>();
        var next = new List<(int Point, Vector3 Move)>();
        for (var step = 0; step < SmoothingSteps; ++step)
        {
            folded.Clear();
            for (var i = 0; i + 2 < triangles.Length; i += 3)
            {
                var (a, b, c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
                if (!IsFolded(a, b, c))
                    continue;

                folded.Add(a);
                folded.Add(b);
                folded.Add(c);
            }

            if (folded.Count == 0)
                return;

            next.Clear();
            foreach (var point in folded)
            {
                var (sum, total) = (moves[point], 1f);
                foreach (var (other, _) in neighbors[point])
                {
                    sum += moves[other];
                    total += 1f;
                }

                next.Add((point, sum / total));
            }

            foreach (var (point, move) in next)
                moves[point] = move;
        }

        return;

        bool IsFolded(int a, int b, int c)
        {
            var (first, second, third) = (places[a] + moves[a], places[b] + moves[b], places[c] + moves[c]);
            var before = Vector3.Cross(places[b] - places[a], places[c] - places[a]);
            return Vector3.Dot(before, Vector3.Cross(second - first, third - first)) < 0f
                || IsStretched(a, b, first, second) || IsStretched(b, c, second, third) || IsStretched(c, a, third, first);
        }

        // Very short sides say little.
        bool IsStretched(int from, int to, Vector3 newFrom, Vector3 newTo)
            => Vector3.Distance(newFrom, newTo) > LargestStretch * MathF.Max(Vector3.Distance(places[from], places[to]), Softness / 5f);
    }

    private static (List<Vector3> Places, int[][] Numbers) FindPlaces(IReadOnlyList<GearMesh> meshes)
    {
        var known = new Dictionary<(int, int, int), int>();
        var places = new List<Vector3>();
        return (places, meshes.Select(mesh => Array.ConvertAll(mesh.Positions, position =>
        {
            var key = ((int)MathF.Round(position.X / SamePoint), (int)MathF.Round(position.Y / SamePoint), (int)MathF.Round(position.Z / SamePoint));
            if (!known.TryGetValue(key, out var number))
            {
                known[key] = number = places.Count;
                places.Add(position);
            }

            return number;
        })).ToArray());
    }

    private static void KeepRigid(IReadOnlyList<GearMesh> meshes, List<Vector3> places, int[][] numbers, Vector3[] moves, bool[] isSkin)
    {
        var parent = Enumerable.Range(0, places.Count).ToArray();
        var bones = new string?[places.Count];
        var isUsed = new bool[places.Count];
        foreach (var (mesh, own) in meshes.Zip(numbers))
            for (var i = 0; i < mesh.Indices.Length; ++i)
            {
                var number = own[mesh.Indices[i]];
                bones[number] = !isUsed[number] || bones[number] == mesh.Bones[mesh.Indices[i]] ? mesh.Bones[mesh.Indices[i]] : null;
                isUsed[number] = true;
                parent[Find(number)] = Find(own[mesh.Indices[i - i % 3]]);
            }

        foreach (var part in Enumerable.Range(0, places.Count).Where(number => isUsed[number]).GroupBy(Find))
        {
            var (minimum, maximum) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
            var bone = bones[part.Key];
            foreach (var number in part)
            {
                minimum = Vector3.Min(minimum, places[number]);
                maximum = Vector3.Max(maximum, places[number]);
                if (bones[number] != bone)
                    bone = null;
            }

            var size = Vector3.Distance(minimum, maximum);
            if (size < RigidSize || (bone != null && size < StiffSize))
                MoveAsOne(part.ToArray(), size < RigidSize ? float.MaxValue : LargestStiffDifference);
        }

        return;

        int Find(int number)
        {
            while (parent[number] != number)
                number = parent[number] = parent[parent[number]];
            return number;
        }

        void MoveAsOne(int[] part, float largestDifference)
        {
            // Skin has to stay where the body is.
            if (Array.Exists(part, number => isSkin[number]))
                return;

            var center = part.Aggregate(Vector3.Zero, (sum, number) => sum + places[number]) / part.Length;
            var move = part.Aggregate(Vector3.Zero, (sum, number) => sum + moves[number]) / part.Length;
            var turn = FindTurn(part, center);
            var result = Array.ConvertAll(part, number => Vector3.Transform(places[number] - center, turn) + center + move - places[number]);
            if (part.Zip(result).Average(item => Vector3.Distance(moves[item.First], item.Second)) > largestDifference)
                return;

            foreach (var (number, own) in part.Zip(result))
                moves[number] = own;
        }

        // The turn that comes closest to the moves of the points.
        Quaternion FindTurn(int[] part, Vector3 center)
        {
            var (diagonal, others, wanted) = (Vector3.Zero, Vector3.Zero, Vector3.Zero);
            foreach (var number in part)
            {
                var arm = places[number] - center;
                diagonal += new Vector3(arm.Y * arm.Y + arm.Z * arm.Z, arm.X * arm.X + arm.Z * arm.Z, arm.X * arm.X + arm.Y * arm.Y);
                others -= new Vector3(arm.X * arm.Y, arm.X * arm.Z, arm.Y * arm.Z);
                wanted += Vector3.Cross(arm, moves[number]);
            }

            // Thin parts can be turned around their own axis without a difference.
            diagonal += new Vector3((diagonal.X + diagonal.Y + diagonal.Z) * 0.01f + 1e-12f);
            var matrix = new Matrix4x4(diagonal.X, others.X, others.Y, 0f, others.X, diagonal.Y, others.Z, 0f, others.Y, others.Z, diagonal.Z,
                0f, 0f, 0f, 0f, 1f);
            // Inverting needs numbers that are not too small.
            var scale = 1f / (diagonal.X + diagonal.Y + diagonal.Z);
            matrix = matrix with
            {
                M11 = matrix.M11 * scale, M12 = matrix.M12 * scale, M13 = matrix.M13 * scale, M21 = matrix.M21 * scale, M22 = matrix.M22 * scale,
                M23 = matrix.M23 * scale, M31 = matrix.M31 * scale, M32 = matrix.M32 * scale, M33 = matrix.M33 * scale
            };
            if (!Matrix4x4.Invert(matrix, out var inverse))
                return Quaternion.Identity;

            var axis = Vector3.Transform(wanted * scale, inverse);
            var angle = axis.Length();
            return angle < 1e-6f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(axis / angle, MathF.Min(angle, 0.5f));
        }
    }
}
