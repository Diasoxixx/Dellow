using System.Buffers.Binary;
using Newtonsoft.Json.Linq;

namespace Dellow.Services.ModelViewer;

/// <summary> How all bones of a character move, compared to their parents. </summary>
/// <param name="Frames"> The transforms of all bones for the first frame, then for the second one, and so on. </param>
public sealed record SampledMotion(string Name, ViewerSkeleton Skeleton, float FramesPerSecond, BoneTransform[] Frames)
{
    public int FrameCount
        => Skeleton.Bones.Count == 0 ? 0 : Frames.Length / Skeleton.Bones.Count;
}

/// <summary> Writes movements as .glb files, which Blender and other 3D programs can open without an addon. </summary>
/// <remarks>
/// Programs only show the bones as a skeleton if there is a model on them, so each bone gets a simple shape, as in Blender.
/// </remarks>
internal static class MotionFile
{
    private const uint Magic = 0x46546C67, JsonChunk = 0x4E4F534A, BinaryChunk = 0x004E4942;
    private const int Float = 5126, UShort = 5123, UInt = 5125;
    private const int Points = 34962, Indices = 34963;
    // Less than this is noise from the way that the game stores movements.
    private const float Tolerance = 1e-5f;

    /// <exception cref="InvalidDataException"> There is nothing to write. </exception>
    public static byte[] Write(SampledMotion motion)
    {
        var (bones, count) = (motion.Skeleton.Bones, motion.Skeleton.Bones.Count);
        if (motion.FrameCount == 0)
            throw new InvalidDataException("There is no movement.");

        var file = new Builder();
        // With only turns and moves, all programs agree on where the bones rest.
        var rest = GetModelMatrices(bones);
        var nodes = new JArray();
        for (var i = 0; i < count; ++i)
        {
            var node = new JObject
            {
                ["name"] = bones[i].Name,
                ["translation"] = Write(bones[i].Rest.Position),
                ["rotation"] = Write(ViewerPose.Normalize(bones[i].Rest.Rotation)),
                ["scale"] = Write(bones[i].Rest.Scale)
            };
            var children = Enumerable.Range(i + 1, count - i - 1).Where(child => bones[child].Parent == i).ToArray();
            if (children.Length > 0)
                node["children"] = new JArray(children.Cast<object>().ToArray());
            nodes.Add(node);
        }

        nodes.Add(new JObject { ["name"] = "Bones", ["mesh"] = 0, ["skin"] = 0 });
        var roots = Enumerable.Range(0, count).Where(i => bones[i].Parent < 0).ToArray();
        var top = count;
        if (roots.Length > 1)
        {
            // All bones of a skin need one that they hang on.
            top = nodes.Count;
            nodes.Add(new JObject { ["name"] = "Character", ["children"] = new JArray(roots.Cast<object>().ToArray()) });
        }

        var inverse = new List<float>(count * 16);
        foreach (var matrix in rest)
        {
            if (!Matrix4x4.Invert(matrix, out var back))
                back = Matrix4x4.Identity;
            // The columns there are the rows here.
            inverse.AddRange([
                back.M11, back.M12, back.M13, 0f, back.M21, back.M22, back.M23, 0f, back.M31, back.M32, back.M33, 0f,
                back.M41, back.M42, back.M43, 1f
            ]);
        }

        var skin = new JObject
        {
            ["name"] = "Character", ["joints"] = new JArray(Enumerable.Range(0, count).Cast<object>().ToArray()),
            ["inverseBindMatrices"] = file.Add([.. inverse], 16, "MAT4")
        };
        skin["skeleton"] = roots.Length > 1 ? top : roots[0];

        var root = new JObject
        {
            ["asset"] = new JObject { ["version"] = "2.0", ["generator"] = "Dellow" },
            ["scene"] = 0,
            ["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(roots.Length > 1 ? top : roots[0], count) }),
            ["nodes"] = nodes,
            ["skins"] = new JArray(skin),
            ["meshes"] = new JArray(new JObject { ["name"] = "Bones", ["primitives"] = new JArray(AddShapes(file, bones, rest)) }),
            ["animations"] = new JArray(AddMovement(file, motion))
        };
        return file.Finish(root);
    }

    private static JObject AddMovement(Builder file, SampledMotion motion)
    {
        var (count, frames) = (motion.Skeleton.Bones.Count, motion.FrameCount);
        var times = file.Add(Enumerable.Range(0, frames).Select(frame => frame / motion.FramesPerSecond).ToArray(), 1, "SCALAR", hasRange: true);
        int? start = null;
        var channels = new JArray();
        var samplers = new JArray();
        for (var i = 0; i < count; ++i)
        {
            var bone = Enumerable.Range(0, frames).Select(frame => motion.Frames[frame * count + i]).ToArray();
            var turns = new Quaternion[frames];
            for (var frame = 0; frame < frames; ++frame)
            {
                turns[frame] = ViewerPose.Normalize(bone[frame].Rotation);
                // Both signs are the same turn, but programs would take the long way between them.
                if (frame > 0 && Quaternion.Dot(turns[frame - 1], turns[frame]) < 0f)
                    turns[frame] = -turns[frame];
            }

            Add(i, "translation", 3, bone.SelectMany(moment => Numbers(moment.Position)).ToArray());
            Add(i, "rotation", 4, turns.SelectMany(Numbers).ToArray());
            Add(i, "scale", 3, bone.SelectMany(moment => Numbers(moment.Scale)).ToArray());
        }

        return new JObject { ["name"] = motion.Name, ["channels"] = channels, ["samplers"] = samplers };

        void Add(int bone, string kind, int size, float[] values)
        {
            var first = values.AsSpan(0, size);
            var isStill = true;
            for (var i = size; i < values.Length && isStill; ++i)
                isStill = Math.Abs(values[i] - first[i % size]) < Tolerance;

            int input;
            if (isStill)
            {
                values = first.ToArray();
                input = start ??= file.Add([0f], 1, "SCALAR", hasRange: true);
            }
            else
            {
                input = times;
            }

            channels.Add(new JObject
            {
                ["sampler"] = samplers.Count, ["target"] = new JObject { ["node"] = bone, ["path"] = kind }
            });
            samplers.Add(new JObject
            {
                ["input"] = input, ["output"] = file.Add(values, size, size == 4 ? "VEC4" : "VEC3"), ["interpolation"] = "LINEAR"
            });
        }
    }

    /// <summary> A long diamond from each bone to each of the ones that hang on it. </summary>
    private static JObject AddShapes(Builder file, IReadOnlyList<ViewerBone> bones, Matrix4x4[] rest)
    {
        var positions = new List<float>();
        var joints = new List<ushort>();
        var indices = new List<uint>();
        for (var i = 0; i < bones.Count; ++i)
        {
            if (bones[i].Parent < 0)
                continue;

            var (start, end) = (rest[bones[i].Parent].Translation, rest[i].Translation);
            var length = Vector3.Distance(start, end);
            if (length > 0.005f)
                AddDiamond(start, end, length, bones[i].Parent);
        }

        // There has to be something to see.
        if (indices.Count == 0)
            AddDiamond(rest[0].Translation, rest[0].Translation + Vector3.UnitY * 0.1f, 0.1f, 0);

        var weights = new float[joints.Count];
        for (var i = 0; i < weights.Length; i += 4)
            weights[i] = 1f;
        return new JObject
        {
            ["attributes"] = new JObject
            {
                ["POSITION"] = file.Add([.. positions], 3, "VEC3", Points, true),
                ["JOINTS_0"] = file.Add([.. joints], 4),
                ["WEIGHTS_0"] = file.Add(weights, 4, "VEC4", Points)
            },
            ["indices"] = file.Add([.. indices])
        };

        void AddDiamond(Vector3 start, Vector3 end, float length, int bone)
        {
            var first = (uint)(positions.Count / 3);
            var along = (end - start) / length;
            var side = Vector3.Normalize(Vector3.Cross(along, Math.Abs(along.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            var other = Vector3.Cross(along, side);
            var (width, middle) = (Math.Min(length * 0.1f, 0.02f), start + (end - start) * 0.15f);
            foreach (var point in (Vector3[])[start, middle + side * width, middle + other * width, middle - side * width, middle - other * width, end])
            {
                positions.AddRange(Numbers(point));
                joints.AddRange([(ushort)bone, 0, 0, 0]);
            }

            for (var i = 0u; i < 4; ++i)
            {
                var (a, b) = (first + 1 + i, first + 1 + (i + 1) % 4);
                indices.AddRange([first, b, a, first + 5, a, b]);
            }
        }
    }

    private static Matrix4x4[] GetModelMatrices(IReadOnlyList<ViewerBone> bones)
    {
        var result = new Matrix4x4[bones.Count];
        for (var i = 0; i < result.Length; ++i)
        {
            var rest = bones[i].Rest;
            var own = Matrix4x4.CreateScale(rest.Scale) * Matrix4x4.CreateFromQuaternion(ViewerPose.Normalize(rest.Rotation))
                      * Matrix4x4.CreateTranslation(rest.Position);
            result[i] = bones[i].Parent < 0 ? own : own * result[bones[i].Parent];
        }

        return result;
    }

    private static float[] Numbers(Vector3 value)
        => [value.X, value.Y, value.Z];

    private static float[] Numbers(Quaternion value)
        => [value.X, value.Y, value.Z, value.W];

    private static JArray Write(Vector3 value)
        => new(value.X, value.Y, value.Z);

    private static JArray Write(Quaternion value)
        => new(value.X, value.Y, value.Z, value.W);

    /// <summary> Collects the numbers of a file, and where they are. </summary>
    private sealed class Builder
    {
        private readonly MemoryStream _data = new();
        private readonly JArray _views = [];
        private readonly JArray _accessors = [];

        public int Add(float[] values, int size, string type, int? target = null, bool hasRange = false)
        {
            if (values.Any(value => !float.IsFinite(value)))
                throw new InvalidDataException("The movement is damaged.");

            var accessor = Add(MemoryMarshalBytes(values), Float, values.Length / size, type, target);
            if (!hasRange)
                return accessor;

            var ends = Enumerable.Range(0, size)
                .Select(i => Enumerable.Range(0, values.Length / size).Select(number => values[number * size + i]).ToArray()).ToArray();
            _accessors[accessor]["min"] = new JArray(ends.Select(axis => (object)axis.Min()).ToArray());
            _accessors[accessor]["max"] = new JArray(ends.Select(axis => (object)axis.Max()).ToArray());
            return accessor;
        }

        public int Add(ushort[] values, int size)
            => Add(MemoryMarshalBytes(values), UShort, values.Length / size, "VEC4", Points);

        public int Add(uint[] values)
            => Add(MemoryMarshalBytes(values), UInt, values.Length, "SCALAR", Indices);

        private static ReadOnlySpan<byte> MemoryMarshalBytes<T>(T[] values) where T : struct
            => System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan());

        private int Add(ReadOnlySpan<byte> bytes, int kind, int count, string type, int? target)
        {
            var view = new JObject { ["buffer"] = 0, ["byteOffset"] = _data.Length, ["byteLength"] = bytes.Length };
            if (target != null)
                view["target"] = target;
            _data.Write(bytes);
            while (_data.Length % 4 != 0)
                _data.WriteByte(0);
            _accessors.Add(new JObject { ["bufferView"] = _views.Count, ["componentType"] = kind, ["count"] = count, ["type"] = type });
            _views.Add(view);
            return _accessors.Count - 1;
        }

        public byte[] Finish(JObject root)
        {
            root["bufferViews"] = _views;
            root["accessors"] = _accessors;
            root["buffers"] = new JArray(new JObject { ["byteLength"] = _data.Length });
            var json = Encoding.UTF8.GetBytes(root.ToString(Formatting.None));
            var jsonLength = (json.Length + 3) / 4 * 4;

            var result = new byte[12 + 8 + jsonLength + 8 + (int)_data.Length];
            var rest = result.AsSpan();
            Put(ref rest, Magic);
            Put(ref rest, 2);
            Put(ref rest, (uint)result.Length);
            Put(ref rest, (uint)jsonLength);
            Put(ref rest, JsonChunk);
            json.CopyTo(rest);
            rest[json.Length..jsonLength].Fill((byte)' ');
            rest = rest[jsonLength..];
            Put(ref rest, (uint)_data.Length);
            Put(ref rest, BinaryChunk);
            _data.GetBuffer().AsSpan(0, (int)_data.Length).CopyTo(rest);
            return result;

            static void Put(ref Span<byte> target, uint value)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(target, value);
                target = target[4..];
            }
        }
    }
}
