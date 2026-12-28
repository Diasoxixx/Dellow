using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Dellow.Services.RaceConversion;
using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Mapper;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Container.String;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Object;
using FFXIVClientStructs.Havok.Common.Base.System.IO.IStream;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Havok.Common.Serialize.Resource;
using FFXIVClientStructs.Havok.Common.Serialize.Util;
using Penumbra.GameData.Files;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// Reads skeletons and movements with the Havok code of the game.
/// Has to be called from the framework thread, because Havok only has its memory set up there.
/// A mistake in here crashes the game and can not be caught, so everything is checked before it is used,
/// and nothing native is kept after a call.
/// </summary>
internal static unsafe class HavokReader
{
    private const float SampleRate = 30;
    /// <summary> Enough for the viewer, and quick to read. </summary>
    public const float MaxShownSeconds = 60;
    /// <summary> Enough for the longest dances. </summary>
    public const float MaxExportedSeconds = 600;
    private const float MaxDuration = 3600;
    private const float MinDuration = 0.0001f;

    private const int MaxFileSize = 64 * 1024 * 1024;
    private const int MaxBones = 2048;
    private const int MaxFloats = 4096;
    private const int MaxAnimations = 1024;
    private const int MaxVariants = 64;
    private const int MaxNameLength = 256;

    /// <summary> How many transforms one call may return, about 80 MB. </summary>
    private const int MaxTransforms = 2_000_000;

    private const uint PapMagic = 0x20706170; // "pap "
    private const int PapHeaderSize = 26;
    private const int PapRaceOffset = 10;
    private const int PapEntrySize = 40;
    private const int PapNameSize = 32;

    // How long the game waits for a movement at once, so that a long one is not seen as a freeze.
    private static readonly TimeSpan LongestTurn = TimeSpan.FromMilliseconds(25);
    // Looking at the clock after every picture would take longer than some of the pictures.
    private const int FramesPerCheck = 8;

    /// <summary> One movement in the list of a pap file. </summary>
    private readonly record struct PapEntry(string Name, int HavokIndex);

    /// <summary> A file of the game whose Havok part is on the disk, because the game only reads it from there. </summary>
    /// <remarks>
    /// Made before the framework thread is needed, as the game stops until that is done and virus scanners can make writing slow.
    /// </remarks>
    public sealed class PreparedFile : IDisposable
    {
        private PreparedFile(byte[] source, ReadOnlySpan<byte> havok)
        {
            if (!IsHavokData(havok))
                throw new InvalidDataException("The file has no Havok data that is known.");

            Source = source;
            try
            {
                File.WriteAllBytes(HavokPath, havok);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public static PreparedFile FromSkeleton(byte[] sklb)
            => new(sklb, SkeletonData(sklb));

        public static PreparedFile FromAnimation(byte[] pap)
            => new(pap, ParsePap(pap).Havok.Span);

        /// <summary> The whole file, as the game has it. </summary>
        public byte[] Source { get; }

        public string HavokPath { get; } = Path.Combine(Path.GetTempPath(), $"dellow_{Guid.NewGuid():N}.hkx");

        public void Dispose()
            => DeleteQuietly(HavokPath);
    }

    /// <summary> The bones of a sklb file. Only on the framework thread. </summary>
    public static IReadOnlyList<ViewerBone> ReadSkeleton(PreparedFile sklb)
    {
        RequireReady();
        var resource = Load(sklb);
        try
        {
            return ReadBones(FirstSkeleton(resource));
        }
        finally
        {
            resource->RemoveReference();
        }
    }

    /// <summary> What is known of a movement that takes several turns to read. Has nothing of the game in it. </summary>
    public sealed class Progress
    {
        /// <summary> The one in the list of the file, as several can have the same name. </summary>
        internal int Entry { get; private set; }

        /// <summary> The bones that it was made for, and how many there were to choose from. </summary>
        internal (int Number, int Count)? Body { get; set; }

        internal BoneTransform[]? Frames { get; set; }
        internal int NextFrame { get; set; }

        internal void SkipEntry()
        {
            ++Entry;
            Body = null;
            Frames = null;
            NextFrame = 0;
        }
    }

    /// <summary>
    /// A movement of a pap file, read out 30 times per second.
    /// A long one is read in several turns, so that the game can go on in between.
    /// Only on the framework thread.
    /// </summary>
    /// <param name="skeletons">
    /// The skeleton of the character comes first, and then others that the movements may be for. All of them can also have the
    /// bones of races that they share movements with.
    /// </param>
    /// <param name="name"> The whole name of the movement. </param>
    /// <param name="maxSeconds"> Longer movements are cut off there. </param>
    /// <param name="progress"> The same one with the same files for every turn. </param>
    /// <returns> Null if it needs another turn. </returns>
    public static AnimationClip? ReadAnimation(PreparedFile pap, IReadOnlyList<PreparedFile> skeletons, string name, float maxSeconds,
        Progress progress)
    {
        RequireReady();
        var start = Stopwatch.GetTimestamp();
        var entries = ParsePap(pap.Source).Entries
            .Where(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (entries.Count == 0)
            throw new InvalidDataException("The movement is not in the file.");

        var resources = new List<nint>();
        try
        {
            var race = ReadAnimationRace(pap.Source);
            var bodies = new List<Body>();
            Body? character = null;
            foreach (var sklb in skeletons)
            {
                try
                {
                    var resource = Load(sklb);
                    resources.Add((nint)resource);
                    var skeleton = FirstSkeleton(resource);
                    bodies.AddRange(ReadBodies(resource, sklb.Source, race));
                    // Mods can move bones that only the character has, and still have the lengths of the other body.
                    if (character != null)
                        bodies.Add(WithRest(character, ReadBones(skeleton)));
                    else
                        character = new Body((nint)skeleton, ReadBones(skeleton));
                }
                catch (Exception ex) when (character != null)
                {
                    PluginLog.Warning($"[Viewer] The skeleton of another race could not be read: {ex.Message}");
                }
            }

            var papResource = Load(pap);
            resources.Add((nint)papResource);
            var bindings = Items(FindAnimationContainer(papResource)->Bindings, MaxAnimations, "animations");

            Exception? lastError = null;
            while (progress.Entry < entries.Count)
            {
                var entry = entries[progress.Entry];
                try
                {
                    if (entry.HavokIndex < 0 || entry.HavokIndex >= bindings.Length)
                        throw new InvalidDataException("It is not in the Havok data.");

                    var binding = bindings[entry.HavokIndex].ptr;
                    // The pictures before would not fit to those of other bones.
                    if (progress.Body is { } known && known.Count != bodies.Count)
                        throw new InvalidDataException("The skeletons are not the same anymore.");

                    progress.Body ??= (FindBody(entry.Name, binding, bodies), bodies.Count);
                    var body = bodies[progress.Body.Value.Number];
                    return Sample(entry.Name, binding, (hkaSkeleton*)body.Skeleton, body.Bones, maxSeconds, progress);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    progress.SkipEntry();
                    PluginLog.Warning($"[Viewer] The movement '{entry.Name}' could not be read: {ex.Message}");
                }
            }

            throw new InvalidDataException($"The movement could not be read. {lastError?.Message}", lastError);
        }
        finally
        {
            for (var i = resources.Count - 1; i >= 0; --i)
                ((hkResource*)resources[i])->RemoveReference();
            if (Stopwatch.GetElapsedTime(start) is { TotalMilliseconds: >= 100 } duration)
                PluginLog.Warning($"[Speed] The game waited {duration.TotalMilliseconds:0} ms for an animation.");
        }
    }

    /// <summary> Bones that a movement may have been made for. </summary>
    /// <param name="Skeleton"> Only valid until its file is released. </param>
    private sealed record Body(nint Skeleton, IReadOnlyList<ViewerBone> Bones);

    /// <summary> The bones in a skeleton file, starting with the ones of the race that a movement says it is for. </summary>
    private static List<Body> ReadBodies(hkResource* resource, byte[] sklb, ushort race)
    {
        var skeleton = FirstSkeleton(resource);
        var result = new List<Body> { new((nint)skeleton, ReadBones(skeleton)) };
        foreach (var parent in ParentSkeletons(resource))
            result.Add(new Body(parent, ReadBones((hkaSkeleton*)parent)));

        var first = FindParent(sklb, race) + 1;
        if (first > 0 && first < result.Count)
        {
            var body = result[first];
            result.RemoveAt(first);
            result.Insert(0, body);
        }

        return result;
    }

    /// <summary> The bones of a character, but as far apart as in another skeleton. </summary>
    private static Body WithRest(Body body, IReadOnlyList<ViewerBone> bones)
    {
        var other = new ViewerSkeleton(bones);
        return body with
        {
            Bones = body.Bones
                .Select(bone => other.Find(bone.Name) is var number and >= 0 ? bone with { Rest = other.Bones[number].Rest } : bone)
                .ToList()
        };
    }

    /// <summary> Finds the body that a movement was made for. </summary>
    /// <remarks>
    /// Neither the folder of a file nor the race inside is reliable with mods, as many copy one file for all races, and some
    /// skeletons have the races in another order. But most bones only turn, so their distances tell the bodies apart.
    /// </remarks>
    /// <returns> Its number in the list. </returns>
    private static int FindBody(string name, hkaAnimationBinding* binding, IReadOnlyList<Body> bodies)
    {
        var best = -1;
        var bestCount = -1;
        Exception? problem = null;
        foreach (var (number, body) in bodies.Index())
        {
            try
            {
                // Always finished, since it is only one picture.
                var start = Sample(name, binding, (hkaSkeleton*)body.Skeleton, body.Bones, 0f, new Progress())!;
                if (start.IsAdditive)
                    return number;

                var count = start.CountFittingBones();
                if (count > bestCount)
                    (best, bestCount) = (number, count);
            }
            catch (Exception ex)
            {
                problem ??= ex;
            }
        }

        return best >= 0 ? best : throw new InvalidDataException(problem?.Message ?? "There is no skeleton for it.", problem);
    }

    /// <summary> The names of the movements in a pap file. Does not use the game, so it works on every thread. </summary>
    public static IReadOnlyList<string> ReadAnimationNames(byte[] pap)
        => ParsePap(pap).Entries.Select(e => e.Name).ToList();

    /// <summary> The race that a pap file says it is for, which can be another one than its folder. </summary>
    public static ushort ReadAnimationRace(byte[] pap)
        => pap.Length < PapHeaderSize ? (ushort)0 : BinaryPrimitives.ReadUInt16LittleEndian(pap.AsSpan(PapRaceOffset));

    #region Files

    private static (List<PapEntry> Entries, ReadOnlyMemory<byte> Havok) ParsePap(byte[] pap)
    {
        if (pap.Length is < PapHeaderSize or > MaxFileSize || BinaryPrimitives.ReadUInt32LittleEndian(pap) != PapMagic)
            throw new InvalidDataException("This is not a pap file.");

        // Magic, version, number of movements, model, model type, variant, and then the three offsets.
        var data = pap.AsSpan();
        int count = BinaryPrimitives.ReadInt16LittleEndian(data[8..]);
        var info = BinaryPrimitives.ReadInt32LittleEndian(data[14..]);
        var havok = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
        var footer = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
        if (count is < 0 or > MaxAnimations
         || info < PapHeaderSize
         || (long)info + count * PapEntrySize > havok
         || havok >= footer
         || footer > pap.Length)
            throw new InvalidDataException("The header of the pap file is damaged.");

        var entries = new List<PapEntry>(count);
        for (var i = 0; i < count; ++i)
        {
            var entry = data.Slice(info + i * PapEntrySize, PapEntrySize);
            var name = entry[..PapNameSize];
            var end = name.IndexOf((byte)0);
            entries.Add(new PapEntry(Encoding.UTF8.GetString(end < 0 ? name : name[..end]),
                BinaryPrimitives.ReadInt16LittleEndian(entry[(PapNameSize + 2)..])));
        }

        return (entries, pap.AsMemory(havok..footer));
    }

    private static byte[] SkeletonData(byte[] sklb)
    {
        if (sklb.Length is < 16 or > MaxFileSize)
            throw new InvalidDataException("This is not a sklb file.");

        return SkeletonFile.GetHavokData(sklb);
    }

    /// <summary> Which one of the races that a skeleton shares movements with this is, or -1. </summary>
    internal static int FindParent(byte[] sklb, ushort race)
    {
        // Magic, version, two offsets, the bone that it hangs on, its own race, and then up to four others.
        // The older kinds of files are different, but the characters of players do not have them.
        const int start = 24, count = 4;
        if (sklb.Length < start + count * sizeof(uint)
            || (SklbFile.SklbVersion)BinaryPrimitives.ReadUInt32LittleEndian(sklb.AsSpan(4))
                is not (SklbFile.SklbVersion.V1300 or SklbFile.SklbVersion.V1301))
            return -1;

        for (var i = 0; i < count; ++i)
            if (BinaryPrimitives.ReadUInt32LittleEndian(sklb.AsSpan(start + i * sizeof(uint))) == race)
                return i;
        return -1;
    }

    /// <summary> Whether data starts like one of the two kinds of Havok files that the game has. </summary>
    private static bool IsHavokData(ReadOnlySpan<byte> data)
    {
        if (data.Length < 64)
            return false;

        var start = BinaryPrimitives.ReadUInt64LittleEndian(data);
        return start is 0xD011FACECAB00D1E or 0x10C0C01057E0E057;
    }

    #endregion

    #region Loading

    /// <summary> Throws unless this is the framework thread and every used function of the game was found. </summary>
    private static void RequireReady()
    {
        if (!Svc.Framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("Havok data can only be read on the framework thread.");

        if (hkBuiltinTypeRegistry.StaticAddressPointers.ppInstance == null
         || hkSerializeUtil.MemberFunctionPointers.Load == null
         || hkIstream.MemberFunctionPointers.Ctor2 == null
         || hkIstream.MemberFunctionPointers.Dtor == null
         || hkReferencedObject.MemberFunctionPointers.RemoveReference == null
         || hkaAnimatedSkeleton.MemberFunctionPointers.Ctor1 == null
         || hkaAnimatedSkeleton.MemberFunctionPointers.Dtor == null
         || hkaAnimatedSkeleton.MemberFunctionPointers.addAnimationControl == null
         || hkaAnimatedSkeleton.MemberFunctionPointers.removeAnimationControl == null
         || hkaAnimatedSkeleton.MemberFunctionPointers.sampleAndCombineAnimations == null
         || hkaAnimationControl.MemberFunctionPointers.Ctor1 == null)
            throw new NotSupportedException("The Havok functions were not found in this version of the game.");
    }

    /// <summary> Loads Havok data from its temporary file, like Penumbra. The caller has to release the result. </summary>
    private static hkResource* Load(PreparedFile file)
    {
        var registry = hkBuiltinTypeRegistry.Instance();
        Check(registry, "type registry");
        var types = registry->GetTypeInfoRegistry();
        var classes = registry->GetClassNameRegistry();
        Check(types, "type list");
        Check(classes, "class list");
        if (!File.Exists(file.HavokPath))
            throw new FileNotFoundException("The temporary file with the Havok data is gone.");

        var options = stackalloc hkSerializeUtil.LoadOptions[1];
        *options = default;
        options->Flags.Storage = (int)hkSerializeUtil.LoadOptionBits.Default;
        options->ClassNameRegistry = classes;
        options->TypeInfoRegistry = types;

        hkResource* resource = null;
        fixed (byte* path = Encoding.UTF8.GetBytes(file.HavokPath + '\0'))
        {
            var stream = stackalloc hkIstream[1];
            *stream = default;
            stream->Ctor2(path);
            if (stream->StreamReader.ptr != null)
                resource = hkSerializeUtil.Load(stream->StreamReader.ptr, null, options);
            stream->Dtor();
        }

        if (resource == null)
            throw new InvalidDataException("The game could not load the Havok data.");

        Check(resource, "resource");
        return resource;
    }

    private static void DeleteQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Viewer] Could not delete a temporary file: {ex.Message}");
        }
    }

    private static hkaAnimationContainer* FindAnimationContainer(hkResource* resource)
    {
        var registry = hkBuiltinTypeRegistry.Instance();
        Check(registry, "type registry");
        var root = (hkRootLevelContainer*)resource->GetContentsPointer("hkRootLevelContainer", registry->GetTypeInfoRegistry());
        Check(root, "root");

        foreach (var variant in Items(root->NamedVariants, MaxVariants, "contents"))
        {
            if (ReadName(variant.ClassName) != "hkaAnimationContainer")
                continue;

            var container = (hkaAnimationContainer*)variant.Variant.ptr;
            Check(container, "animation container");
            return container;
        }

        throw new InvalidDataException("The Havok data has no animation container.");
    }

    private static hkaSkeleton* FirstSkeleton(hkResource* resource)
    {
        var skeletons = Items(FindAnimationContainer(resource)->Skeletons, MaxVariants, "skeletons");
        if (skeletons.Length == 0)
            throw new InvalidDataException("The file has no skeleton.");

        var skeleton = skeletons[0].ptr;
        Check(skeleton, "skeleton");
        return skeleton;
    }

    /// <summary>
    /// The bones of the other races, from what the file has to bring their movements over to this one.
    /// There are two for every race, and both start from the same bones.
    /// </summary>
    private static List<nint> ParentSkeletons(hkResource* resource)
    {
        var registry = hkBuiltinTypeRegistry.Instance();
        Check(registry, "type registry");
        var root = (hkRootLevelContainer*)resource->GetContentsPointer("hkRootLevelContainer", registry->GetTypeInfoRegistry());
        Check(root, "root");

        var result = new List<nint>();
        var number = 0;
        foreach (var variant in Items(root->NamedVariants, MaxVariants, "contents"))
        {
            if (ReadName(variant.ClassName) != "hkaSkeletonMapper" || number++ % 2 != 0)
                continue;

            var mapper = (hkaSkeletonMapper*)variant.Variant.ptr;
            Check(mapper, "mapper");
            var skeleton = mapper->Mapping.SkeletonA.ptr;
            Check(skeleton, "skeleton of another race");
            result.Add((nint)skeleton);
        }

        return result;
    }

    #endregion

    #region Reading

    private static List<ViewerBone> ReadBones(hkaSkeleton* skeleton)
    {
        var bones = Items(skeleton->Bones, MaxBones, "bones");
        var parents = Items(skeleton->ParentIndices, MaxBones, "parents");
        var pose = Items(skeleton->ReferencePose, MaxBones, "rest pose");
        if (bones.Length == 0 || parents.Length != bones.Length || pose.Length != bones.Length)
            throw new InvalidDataException("The lists of the skeleton do not fit together.");

        var result = new List<ViewerBone>(bones.Length);
        for (var i = 0; i < bones.Length; ++i)
        {
            if (parents[i] < -1 || parents[i] >= i)
                throw new InvalidDataException("The bones of the skeleton are in a wrong order.");

            result.Add(new ViewerBone(ReadName(bones[i].Name), parents[i], Convert(pose[i])));
        }

        return result;
    }

    /// <summary> Reads out one movement. Expects a skeleton that <see cref="ReadBones"/> accepted. </summary>
    /// <returns> Null if it is not finished yet. </returns>
    private static AnimationClip? Sample(string name, hkaAnimationBinding* binding, hkaSkeleton* skeleton,
        IReadOnlyList<ViewerBone> bones, float maxSeconds, Progress progress)
    {
        Check(binding, "binding");
        var animation = binding->Animation.ptr;
        Check(animation, "animation");

        // The other kinds need more than the binding to be read, and would crash the game without it.
        if (animation->Type is not (hkaAnimation.AnimationType.InterleavedAnimation
            or hkaAnimation.AnimationType.SplineCompressedAnimation))
            throw new NotSupportedException($"Movements of the kind {animation->Type} are not supported.");

        var duration = animation->Duration;
        if (!float.IsFinite(duration) || duration is < MinDuration or > MaxDuration)
            throw new InvalidDataException($"The length of {duration} seconds is not possible.");

        if (Items(binding->PartitionIndices, MaxBones, "partitions").Length > 0)
            throw new NotSupportedException("Movements for parts of a skeleton are not supported.");

        var floatSlots = Items(skeleton->FloatSlots, MaxFloats, "float slots").Length;
        var tracks = TrackTargets(binding->TransformTrackToBoneIndices, animation->NumberOfTransformTracks, bones.Count,
            MaxBones);
        TrackTargets(binding->FloatTrackToFloatSlotIndices, animation->NumberOfFloatTracks, floatSlots, MaxFloats);
        if (tracks.Length == 0)
            throw new InvalidDataException("It does not move any bones.");

        var frameCount = (int)(MathF.Min(duration, maxSeconds) * SampleRate + 0.01f) + 1;
        if ((long)frameCount * tracks.Length > MaxTransforms)
            throw new InvalidDataException("The movement is too long to read.");

        var hint = (hkaAnimationBinding.BlendHintEnum)binding->BlendHint.Storage;
        if (hint is < hkaAnimationBinding.BlendHintEnum.Normal or > hkaAnimationBinding.BlendHintEnum.Additive)
            throw new InvalidDataException("The way it is blended is unknown.");

        // Havok would add an additive movement to the rest pose. As a normal one, it gives out what is stored.
        // This only changes our own copy.
        binding->BlendHint.Storage = (sbyte)hkaAnimationBinding.BlendHintEnum.Normal;
        try
        {
            var frames = progress.Frames ??= new BoneTransform[frameCount * tracks.Length];
            if (frames.Length != frameCount * tracks.Length)
                throw new InvalidDataException("The movement is not the same anymore.");

            progress.NextFrame = SampleFrames(binding, skeleton, duration, tracks, bones.Count, floatSlots, frames, progress.NextFrame);
            if (progress.NextFrame < frameCount)
                return null;

            return new AnimationClip(name, SampleRate, Array.ConvertAll(tracks, t => bones[t].Name), frames,
                hint is not hkaAnimationBinding.BlendHintEnum.Normal, Array.ConvertAll(tracks, t => bones[t].Rest));
        }
        finally
        {
            binding->BlendHint.Storage = (sbyte)hint;
        }
    }

    /// <summary> Reads pictures until the turn is over. </summary>
    /// <returns> The first picture that is still missing. </returns>
    private static int SampleFrames(hkaAnimationBinding* binding, hkaSkeleton* skeleton, float duration, short[] tracks,
        int boneCount, int floatSlots, BoneTransform[] frames, int firstFrame)
    {
        // Havok works on four bones at once, so the buffers have some room at the end.
        hkQsTransformf* pose = null;
        float* floats = null;
        hkaAnimatedSkeleton* player = null;
        hkaDefaultAnimationControl* control = null;
        var playerMade = false;
        var controlMade = false;
        var controlAdded = false;
        try
        {
            pose = (hkQsTransformf*)Allocate((boneCount + 16) * sizeof(hkQsTransformf));
            floats = (float*)Allocate((floatSlots + 16) * sizeof(float));
            player = (hkaAnimatedSkeleton*)Allocate(sizeof(hkaAnimatedSkeleton));
            control = (hkaDefaultAnimationControl*)Allocate(sizeof(hkaDefaultAnimationControl));

            // The player reads its controls as the bigger default ones, whose other fields stay zero,
            // which means that there is no mapper to another skeleton.
            control->hkaAnimationControl.Ctor1(binding);
            controlMade = true;
            var weights = Items(control->hkaAnimationControl.TransformTrackWeights, MaxBones, "weights");
            if (control->hkaAnimationControl.Binding.ptr != binding || weights.Length != tracks.Length)
                throw new NotSupportedException("The animation control of the game is not as expected.");

            weights.Fill(byte.MaxValue);
            control->hkaAnimationControl.Weight = 1;
            control->hkaAnimationControl.LocalTime = 0;
            control->MasterWeight = 1;
            control->PlaybackSpeed = 1;

            player->Ctor1(skeleton);
            playerMade = true;
            if (player->Skeleton != skeleton || player->AnimationControls.Length != 0)
                throw new NotSupportedException("The animation player of the game is not as expected.");

            player->addAnimationControl(&control->hkaAnimationControl);
            controlAdded = true;
            if (player->AnimationControls.Length != 1)
                throw new NotSupportedException("The animation player did not take the movement.");

            var frameCount = frames.Length / tracks.Length;
            var start = Stopwatch.GetTimestamp();
            var frame = firstFrame;
            for (; frame < frameCount; ++frame)
            {
                if (frame > firstFrame && (frame - firstFrame) % FramesPerCheck == 0 && Stopwatch.GetElapsedTime(start) >= LongestTurn)
                    break;

                control->hkaAnimationControl.LocalTime = MathF.Min(frame / SampleRate, duration);
                player->sampleAndCombineAnimations(pose, floats);
                for (var track = 0; track < tracks.Length; ++track)
                    frames[frame * tracks.Length + track] = Convert(pose[tracks[track]]);
            }

            return frame;
        }
        finally
        {
            // Zero means that only the contents are released, because the memory is ours.
            if (controlAdded && player->AnimationControls.Length == 1)
                player->removeAnimationControl(&control->hkaAnimationControl);
            if (playerMade)
                player->Dtor();
            if (controlMade)
                control->hkaAnimationControl.VirtDtor(0);

            NativeMemory.AlignedFree(control);
            NativeMemory.AlignedFree(player);
            NativeMemory.AlignedFree(floats);
            NativeMemory.AlignedFree(pose);
        }
    }

    /// <summary> Which bone or slot every track moves. An empty list means that they are in the same order. </summary>
    private static short[] TrackTargets(hkArray<short> indices, int trackCount, int targetCount, int limit)
    {
        if (trackCount < 0 || trackCount > limit)
            throw new InvalidDataException($"It has {trackCount} tracks, which is not possible.");

        var targets = Items(indices, limit, "tracks").ToArray();
        if (targets.Length == 0)
            targets = Enumerable.Range(0, trackCount).Select(i => (short)i).ToArray();

        if (targets.Length != trackCount || targets.Any(t => t < 0 || t >= targetCount))
            throw new InvalidDataException("It was made for a different skeleton.");

        return targets;
    }

    #endregion

    #region Checks

    /// <summary> Zeroed memory that is aligned like Havok needs it. </summary>
    private static void* Allocate(int size)
    {
        var memory = NativeMemory.AlignedAlloc((nuint)size, 16);
        NativeMemory.Clear(memory, (nuint)size);
        return memory;
    }

    /// <summary> Throws if a pointer can not be one to an object of the game. </summary>
    private static void Check(void* pointer, string what)
    {
        var address = (ulong)pointer;
        if (address is < 0x10000 or > 0x7FFF_FFFE_FFFF || (address & 7) != 0)
            throw new InvalidDataException($"The Havok data has no valid {what}.");
    }

    /// <summary> The items of a Havok list, if its length is possible. Only valid until the resource is released. </summary>
    private static Span<T> Items<T>(hkArray<T> array, int limit, string what) where T : unmanaged
    {
        if (array.Length < 0 || array.Length > limit)
            throw new InvalidDataException($"The Havok data has {array.Length} {what}, which is not possible.");

        if (array.Length == 0)
            return [];

        var address = (ulong)array.Data;
        if (address is < 0x10000 or > 0x7FFF_FFFE_FFFF)
            throw new InvalidDataException($"The Havok data has no valid {what}.");

        return new Span<T>(array.Data, array.Length);
    }

    /// <summary> Reads a name, without going on forever if it has no end. The lowest bit of the pointer is a flag. </summary>
    private static string ReadName(hkStringPtr name)
    {
        var text = (byte*)((ulong)name.StringAndFlag & ~1ul);
        if (text == null)
            return string.Empty;

        if ((ulong)text is < 0x10000 or > 0x7FFF_FFFE_FFFF)
            throw new InvalidDataException("The Havok data has no valid name.");

        var length = 0;
        while (length < MaxNameLength && text[length] != 0)
            ++length;

        return length < MaxNameLength
            ? Encoding.UTF8.GetString(text, length)
            : throw new InvalidDataException("A name in the Havok data is too long.");
    }

    private static BoneTransform Convert(in hkQsTransformf transform)
    {
        var position = new Vector3(transform.Translation.X, transform.Translation.Y, transform.Translation.Z);
        var rotation = new Quaternion(transform.Rotation.X, transform.Rotation.Y, transform.Rotation.Z, transform.Rotation.W);
        var scale = new Vector3(transform.Scale.X, transform.Scale.Y, transform.Scale.Z);
        var length = rotation.LengthSquared();
        if (!float.IsFinite(position.LengthSquared()) || !float.IsFinite(scale.LengthSquared()) || !float.IsFinite(length))
            throw new InvalidDataException("A bone has a transform that is not a number.");

        return new BoneTransform(position, length > 1e-6f ? Quaternion.Normalize(rotation) : Quaternion.Identity, scale);
    }

    #endregion
}
