using System.Buffers.Binary;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace Dellow.Services.RaceConversion;

/// <summary> The bones of a character. </summary>
internal sealed class SkeletonFile
{
    private const int MaximumSize = 32 * 1024 * 1024;

    private readonly byte[] _data;
    private readonly Dictionary<string, string?> _parents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Vector3> _positions = new(StringComparer.Ordinal);

    private SkeletonFile(byte[] data)
        => _data = data;

    /// <summary> The names of all bones, or nothing if they could not be read. </summary>
    public IReadOnlyCollection<string> Bones
        => _parents.Keys;

    /// <summary> The races whose animations this skeleton can use, or null if that is not known. </summary>
    public IReadOnlyList<GenderRace>? AnimationRaces { get; private init; }

    public static SkeletonFile Read(byte[] data)
    {
        var result = new SkeletonFile(data) { AnimationRaces = ReadAnimationRaces(data) };
        try
        {
            if (data.Length <= MaximumSize)
                result.ReadBones();
        }
        catch (Exception ex)
        {
            result._parents.Clear();
            result._positions.Clear();
            PluginLog.Debug($"The bones of a skeleton could not be read: {ex.Message}");
        }

        return result;
    }

    private void ReadBones()
    {
        const string skeletonType = "hkaSkeleton";
        var file = new HavokTagFile(GetHavokData(_data));
        // The others are of the races that it shares animations with.
        var skeletons = file.Objects.FirstOrDefault(item => item.Type == "hkaAnimationContainer")?.GetValueOrDefault("skeletons");
        var skeleton = file.Find((skeletons as object[])?.FirstOrDefault(), skeletonType)
                       ?? file.Objects.FirstOrDefault(item => item.Type == skeletonType)
                       ?? throw new InvalidDataException("There is no skeleton in it.");
        var names = ((object[])skeleton["bones"])
            .Select(bone => (bone as HavokTagFile.HavokObject)?.GetValueOrDefault("name") as string ?? string.Empty).ToArray();
        var parents = (object[])skeleton["parentIndices"];
        for (var i = 0; i < names.Length; ++i)
            _parents.TryAdd(names[i], i < parents.Length && parents[i] is int parent and >= 0 && parent < names.Length ? names[parent] : null);
        ReadPositions(names, parents, skeleton.GetValueOrDefault("referencePose") as object[]);
    }

    /// <summary> Every bone is saved relative to the one that it hangs on. </summary>
    private void ReadPositions(string[] names, object[] parents, object[]? pose)
    {
        // Position, rotation and scale, with four numbers each.
        const int rotationStart = 4, scaleStart = 8, length = 12;
        if (pose == null || pose.Length != names.Length)
            return;

        var matrices = new Matrix4x4[names.Length];
        for (var i = 0; i < names.Length; ++i)
        {
            // Parents always come first. Without a whole pose, it is better to know nothing.
            if (pose[i] is not float[] { Length: >= length } values || i >= parents.Length || parents[i] is not int parent || parent >= i)
            {
                _positions.Clear();
                return;
            }

            matrices[i] = Matrix4x4.CreateScale(values[scaleStart], values[scaleStart + 1], values[scaleStart + 2])
                          * Matrix4x4.CreateFromQuaternion(new Quaternion(values[rotationStart], values[rotationStart + 1],
                              values[rotationStart + 2], values[rotationStart + 3]))
                          * Matrix4x4.CreateTranslation(values[0], values[1], values[2]);
            if (parent >= 0)
                matrices[i] *= matrices[parent];
            _positions.TryAdd(names[i], matrices[i].Translation);
        }
    }

    /// <summary> Where a bone is on a character that does not move, or null if that is not known. </summary>
    public Vector3? GetPosition(string bone)
        => _positions.TryGetValue(bone, out var position) && float.IsFinite(position.LengthSquared()) ? position : null;

    /// <summary> The part of a skeleton file that Havok can read. </summary>
    internal static byte[] GetHavokData(byte[] data)
    {
        // Newer files say in four bytes where it starts. The reader makes that much room, even if the file is far shorter.
        if (data.Length >= 16
            && (SklbFile.SklbVersion)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4))
                is SklbFile.SklbVersion.V1300 or SklbFile.SklbVersion.V1301
            && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12)) > data.Length)
            throw new InvalidDataException("The skeleton file is damaged.");

        return new SklbFile(data).Skeleton;
    }

    public bool Has(string bone)
        // Names are saved as plain text in all kinds of skeletons.
        => _parents.Count > 0 ? _parents.ContainsKey(bone) : _data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(bone)) >= 0;

    /// <summary> The bones that a bone hangs on, starting with the closest one. </summary>
    public IEnumerable<string> GetParents(string bone)
    {
        // Broken files could go around in circles.
        for (var i = 0; i < _parents.Count && _parents.GetValueOrDefault(bone) is { } parent; ++i)
            yield return bone = parent;
    }

    private static IReadOnlyList<GenderRace>? ReadAnimationRaces(byte[] data)
    {
        // Magic, version, two offsets, the bone that it hangs on, its own race, and then up to four that it shares animations
        // with. The older kinds of files are different, but the characters of players do not have them.
        const int ownRace = 20, count = 5;
        if (data.Length < ownRace + count * sizeof(uint)
            || (SklbFile.SklbVersion)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4))
                is not (SklbFile.SklbVersion.V1300 or SklbFile.SklbVersion.V1301))
            return null;

        return Enumerable.Range(0, count)
            .Select(i => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(ownRace + i * sizeof(uint))))
            .Where(race => race is > 0 and <= ushort.MaxValue).Select(race => (GenderRace)race).Distinct().ToArray();
    }
}
