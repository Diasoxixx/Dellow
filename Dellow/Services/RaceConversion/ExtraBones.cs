using Dellow.Features.Pmp;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Many bodies and clothes of mods use bones that the game does not have, such as for single toes. These come from a modded
/// skeleton, which is another file for each race. Without it, the game does not know where to put these parts.
/// </summary>
internal sealed class ExtraBones
{
    private const int MaximumThreads = 4;

    private readonly GameRaceData _game;
    private readonly SkeletonLibrary? _library;
    private readonly Look _source;
    private readonly Look? _wearer;
    private readonly Look _result;
    private readonly NewFiles _newFiles;
    private readonly LookFiles _sourceFiles;
    private readonly LookFiles _files;
    private readonly GenderRace _from;
    private readonly GenderRace _to;

    private ExtraBones(GameRaceData game, SkeletonLibrary? library, Look source, Look? wearer, Look result, NewFiles newFiles)
    {
        (_game, _library, _source, _wearer, _result, _newFiles) = (game, library, source, wearer, result, newFiles);
        _sourceFiles = new LookFiles(game, source);
        _files = new LookFiles(game, result);
        _from = SnapshotRaceConverter.GetGenderRace(source.Design);
        _to = SnapshotRaceConverter.GetGenderRace(result.Design);
    }

    /// <summary>
    /// Gives a character the bones that the models of another look need. What no skeleton has moves with the closest bone.
    /// </summary>
    /// <param name="library"> Where to find skeletons for the race of the character, or null to only use those of the looks. </param>
    /// <param name="wearer"> The look of the character, or null if all of it is from the source. </param>
    /// <param name="result"> The combined look. Gets the changed files. </param>
    /// <returns> What the user should know, or null if there is nothing. </returns>
    public static string? Keep(GameRaceData game, SkeletonLibrary? library, Look source, Look? wearer, Look result,
        NewFiles newFiles)
    {
        try
        {
            return new ExtraBones(game, library, source, wearer, result, newFiles).Keep();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not bring the bones of a look along: {ex}");
            return null;
        }
    }

    private string? Keep()
    {
        if (!_sourceFiles.IsModded(GetSkeletonPath(_from)) || _sourceFiles.Read(GetSkeletonPath(_from)) is not { } sourceData
            || (_files.Read(GetSkeletonPath(_to)) ?? _game.ReadFile(GetSkeletonPath(_to))) is not { } currentData)
            return null;

        var source = SkeletonFile.Read(sourceData);
        var current = SkeletonFile.Read(currentData);
        // The bones of a race, like those of a tail, are nothing that another one needs.
        var extra = FindModded(source, _from);
        if (extra.All(current.Has))
            return null;

        // The character may also have some of its own.
        var wanted = new HashSet<string>(extra, StringComparer.Ordinal);
        wanted.UnionWith(FindModded(current, _to));
        var candidates = FindCandidates().ToArray();
        var best = _wearer == null
            ? candidates.Where(item => wanted.All(item.Skeleton.Has)).MinBy(item => GetDifference(item.Skeleton, source))
            : null;
        if (best == null)
        {
            var used = FindUsedBones();
            used.IntersectWith(wanted);
            if (_wearer != null && used.All(current.Has))
                return null;

            best = candidates.MinBy(GetRank);
            // Skeletons of others can also be slightly different, so there has to be a reason to use one.
            if (best != null && GetRank(best).CompareTo(GetRank(current)) >= 0)
                best = null;

            if (best != null)
                UseSkeleton(best, source, current);
            KeepRacialShape(used);
            return MoveBones(source, best?.Skeleton ?? current, used);

            (int, int, int) GetRank(object item)
            {
                var skeleton = item as SkeletonFile ?? ((StoredSkeleton)item).Skeleton;
                return (used.Count(bone => !skeleton.Has(bone)), wanted.Count(bone => !skeleton.Has(bone)),
                    ReferenceEquals(item, current) ? 0 : GetDifference(skeleton, source));
            }
        }

        UseSkeleton(best, source, current);
        return null;
    }

    private static int GetDifference(SkeletonFile skeleton, SkeletonFile other)
        => Math.Abs(skeleton.Bones.Count - other.Bones.Count);

    private static string GetSkeletonPath(GenderRace race)
        => GamePaths.Sklb.Customization(race, "base", new PrimaryId(1));

    private static string GetPhysicsPath(GenderRace race)
        => GamePaths.Phyb.Customization(race, "base", new PrimaryId(1));

    /// <summary> The bones that the skeleton of the game does not have. </summary>
    private string[] FindModded(SkeletonFile skeleton, GenderRace race)
        => _game.ReadFile(GetSkeletonPath(race)) is { } data && SkeletonFile.Read(data) is var original
            ? skeleton.Bones.Where(bone => !original.Has(bone)).ToArray()
            : [];

    private IEnumerable<StoredSkeleton> FindCandidates()
    {
        // The source can have the files for more than its own race.
        if (_sourceFiles.IsModded(GetSkeletonPath(_to)) && _sourceFiles.Read(GetSkeletonPath(_to)) is { } data
            && SkeletonFile.Read(data) is { Bones.Count: > 0 } skeleton)
            yield return new StoredSkeleton(skeleton, data, "the same look", []);
        foreach (var stored in _library?.Find(_to) ?? [])
            yield return stored;
    }

    /// <summary> The bones of all models that the character shows. </summary>
    private HashSet<string> FindUsedBones()
        => FindModels().AsParallel().WithDegreeOfParallelism(MaximumThreads).SelectMany(path => ReadModel(path)?.Bones ?? [])
            .ToHashSet(StringComparer.Ordinal);

    private string[] FindModels()
        => _result.Files.Keys.Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
                                            && (path.StartsWith($"chara/human/c{_to.ToRaceCode()}/", StringComparison.OrdinalIgnoreCase)
                                                || (GearModel.Parse(path) is { IsWeapon: false, Slot: not EquipSlot.Unknown } gear
                                                    && string.Equals(path,
                                                        GamePaths.Mdl.Gear(gear.Id, _files.FindGearRace(_to, gear.Id, gear.Slot), gear.Slot),
                                                        StringComparison.OrdinalIgnoreCase)))).ToArray();

    private MdlFile? ReadModel(string path)
    {
        try
        {
            return _files.Read(path) is { } data ? new MdlFile(data) : null;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"The bones of '{path}' could not be read: {ex.Message}");
            return null;
        }
    }

    private void UseSkeleton(StoredSkeleton skeleton, SkeletonFile source, SkeletonFile current)
    {
        PluginLog.Information($"The skeleton with the extra bones for {_to} is from {skeleton.Source}.");
        Set(GetSkeletonPath(_to), _newFiles.Add(skeleton.Data, null));

        var path = GetPhysicsPath(_to);
        if (_wearer != null && _files.IsModded(path) && Fits(_files.Read(path), current))
            return;

        // The body of a Lalafell is much smaller than all others, so what moves would hit something else.
        if (IsLalafell(_from) == IsLalafell(_to) && _sourceFiles.IsModded(GetPhysicsPath(_from))
            && _sourceFiles.Read(GetPhysicsPath(_from)) is { } data && Fits(data, source))
            Set(path, _newFiles.Add(data, null));
        else if (skeleton.PhysicsPaths.Select(TryRead).FirstOrDefault(found => found != null) is { } physics)
            Set(path, _newFiles.Add(physics, null));
        else
        {
            _result.Files.Remove(path);
            _result.Swaps.Remove(path);
        }

        return;

        // Physics can only move bones that are there, but mods also have some for bones that never were.
        bool Fits(byte[]? physics, SkeletonFile original)
        {
            try
            {
                return physics != null && FindBones(new PhybFile(physics)).All(bone => skeleton.Skeleton.Has(bone) || !original.Has(bone));
            }
            catch (Exception ex)
            {
                PluginLog.Debug($"The physics of a skeleton could not be read: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary> The skeleton is already in use when this is needed, so it goes on without a file that cannot be read. </summary>
    private static byte[]? TryRead(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Debug($"The physics '{path}' could not be read: {ex.Message}");
            return null;
        }
    }

    private static bool IsLalafell(GenderRace race)
        => race is GenderRace.LalafellMale or GenderRace.LalafellFemale;

    private static IEnumerable<string> FindBones(PhybFile physics)
        => physics.Simulators.SelectMany(simulator => simulator.Chains.SelectMany(chain => chain.Nodes.Select(node => node.BoneName))
                .Concat(simulator.Attracts.Select(item => item.BoneName)).Concat(simulator.Pins.Select(item => item.BoneName)))
            .Concat(physics.Collision.Capsules.SelectMany(item => new[] { item.StartBone, item.EndBone }))
            .Concat(physics.Collision.Ellipsoids.Select(item => item.Bone)).Concat(physics.Collision.Spheres.Select(item => item.Bone))
            .Select(bone => bone.ToString()).Where(bone => bone.Length > 0).Distinct();

    /// <summary> The file that says how the game fits models of other races also has to know the bones. </summary>
    private void KeepRacialShape(IReadOnlySet<string> used)
    {
        if (_wearer == null || !_sourceFiles.IsModded(GamePaths.Pbd.Path) || !_files.IsModded(GamePaths.Pbd.Path)
            || !_source.Files.TryGetValue(GamePaths.Pbd.Path, out var hash))
            return;

        var next = CountKnown(_sourceFiles.ReadDeformers());
        if (next > CountKnown(_files.ReadDeformers()))
            Set(GamePaths.Pbd.Path, hash);

        int CountKnown(PbdFile file)
            => file.Deformers.FirstOrDefault(item => item.GenderRace == _to).RacialDeformer?.DeformMatrices.Keys.Count(used.Contains) ?? 0;
    }

    /// <summary> Lets the parts of missing bones move with what they hang on. </summary>
    private string? MoveBones(SkeletonFile source, SkeletonFile skeleton, IReadOnlySet<string> used)
    {
        var missing = used.Where(bone => !skeleton.Has(bone))
            .Select(bone => (Bone: bone, Parent: source.GetParents(bone).FirstOrDefault(skeleton.Has)))
            .Where(item => item.Parent != null).ToDictionary(item => item.Bone, item => item.Parent!, StringComparer.Ordinal);
        if (missing.Count == 0)
            return null;

        foreach (var path in FindModels())
        {
            if (ReadModel(path) is not { } model || !model.Bones.Any(missing.ContainsKey))
                continue;

            for (var i = 0; i < model.Bones.Length; ++i)
                model.Bones[i] = missing.GetValueOrDefault(model.Bones[i], model.Bones[i]);
            Set(path, _newFiles.Add(model.Write(), _result.Files.GetValueOrDefault(path)));
        }

        var (clan, isFemale) = SnapshotRaceConverter.GetClan(_result.Design);
        return $"{missing.Count} extra bones: None of your looks and installed mods has a skeleton with them for "
               + $"{(isFemale ? "female" : "male")} {clan.ToRace().ToName()}, so these parts move with the rest of the body.";
    }

    private void Set(string path, string hash)
    {
        _result.Files[path] = hash;
        _result.Swaps.Remove(path);
    }
}
