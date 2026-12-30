using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Text;
using Dellow.Features.Pmp;
using Dellow.Services.Bodies;
using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;

namespace Dellow.Services.ModelViewer;

public sealed partial class SnapshotModelReader
{
    // Less skin than this, in square meters, does not say anything about the shape of the body.
    private const float SmallestSkin = 0.01f;
    // How much of the skin has to be at the same places on the texture for two bodies to be of the same kind.
    private const float SmallestSharedSkin = 0.4f;
    private const float SmallestCertainSkin = 0.1f;
    private const float LargestCertainDistance = 0.015f;
    // With this much of the skin of another part in it, a piece of gear is worn instead of that part, such as a dress.
    private const float SmallestCover = 0.3f;
    // The body of the game is used unless another one is at least this much closer to the skin in the gear.
    private const float SmallestImprovement = 0.001f;
    // Bodies with many versions rarely have more than this many for one race.
    private const int MaximumBodies = 32;
    // How far the skin in the gear can be from hands or feet that go on with it, in meters. Mods change the size a little.
    private const float LargestSeam = 0.03f;

    private IReadOnlyDictionary<EquipSlot, WholeBody>? _wholeBodies;

    /// <summary> Where to find bodies for snapshots that do not have their own. Without it, holes are filled with the one of the game. </summary>
    internal BodyLibrary? Bodies { get; init; }

    /// <summary> The parts without gear that the look had a model of its own for, which is gone. </summary>
    internal IReadOnlySet<EquipSlot> LostBodies { get; set; } = new HashSet<EquipSlot>();

    /// <summary> A modded body for a slot where the snapshot only has the skin that its gear leaves visible. </summary>
    /// <param name="Piece"> Its model, at a path that only exists here. </param>
    /// <param name="Material"> The name of the material with the skin. </param>
    /// <param name="Offsets"> How its points move to get the shape of the character, for each mesh. </param>
    /// <param name="CoveredBy"> The parts that have to be hidden before this is visible. One of them is enough. </param>
    private sealed record WholeBody(ViewerPiece Piece, string Material, IReadOnlyDictionary<int, Vector3[]> Offsets,
        IReadOnlySet<ViewerPart> CoveredBy);

    private sealed record BodyCandidate(StoredBody Stored, MdlFile Model, string Material, List<ViewerMesh> Meshes)
    {
        public Vector3?[][]? Offsets { get; init; }

        /// <summary> Smaller is better, or null if there is no skin to compare it with. </summary>
        public float? Difference { get; init; }

        public string Description { get; init; } = string.Empty;

        /// <summary> The names of the body mods that it can be. </summary>
        public IReadOnlyList<string> Names { get; init; } = [];
    }

    /// <summary> The bodies that are visible with some parts hidden. </summary>
    private Dictionary<HumanSlot, WholeBody> GetWholeBodies(Func<ViewerPart, bool> isHidden)
    {
        if (LostBodies.Count == 0 && !_worn.Keys.Any(isHidden))
            return [];

        try
        {
            _wholeBodies ??= FindWholeBodies();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Viewer] No whole body could be made for the look: {ex}");
            _wholeBodies = new Dictionary<EquipSlot, WholeBody>();
        }

        return _wholeBodies.Where(item => item.Value.CoveredBy.Any(isHidden) || LostBodies.Contains(item.Key))
            .ToDictionary(item => item.Key.ToHumanSlot(), item => item.Value);
    }

    private Source CreateSource(WholeBody body, OutfitRules rules)
    {
        var slot = GetHumanSlot(body.Piece);
        // The versions of the item that it is stored as have nothing to do with the look.
        return CreateSource(body.Piece, attribute => rules.IsHidden(slot, attribute)) with
        {
            IsHidden = attribute => rules.IsHidden(slot, attribute)
        };
    }

    /// <summary> Only the skin, since the rest of a body mod is not what the character uses. </summary>
    private List<ViewerMesh> ReadMeshes(WholeBody body, Source source, Func<string, bool> isShapeShown)
    {
        var hiddenPartCount = 0;
        return ReadMeshes(source, isShapeShown, ref hiddenPartCount, body.Material).ConvertAll(mesh =>
        {
            if (!body.Offsets.TryGetValue(mesh.MeshIndex, out var offsets))
                return mesh;

            var vertices = (ViewerVertex[])mesh.Vertices.Clone();
            for (var i = 0; i < vertices.Length; ++i)
                vertices[i] = vertices[i] with { Position = vertices[i].Position + offsets[i] };
            return mesh with { Vertices = vertices };
        });
    }

    /// <summary> The name of the material with the most skin. The others are additions to the body. </summary>
    private static string? FindSkinMaterialName(MdlFile model)
        => GetMeshIndices(model).Where(index => model.Meshes[index].MaterialIndex < model.Materials.Length)
            .GroupBy(index => model.Materials[model.Meshes[index].MaterialIndex])
            .Where(group => SkinMaterialNameRegex().IsMatch(GamePathUtil.Normalize(group.Key)) && !BodyKinds.IsAddition(GetBodyKind(group.Key)))
            .MaxBy(group => group.Sum(index => model.Meshes[index].IndexCount))?.Key;

    /// <summary> What kind of body a material is for. Bodies of the same kind have the same texture. </summary>
    private static string GetBodyKind(string material)
        => GetSkinName(SideTextures.GetOriginalName(material));

    /// <summary> The end of the name of a skin material. </summary>
    private static string GetSkinName(string material)
        => SkinMaterialNameRegex().Match(GamePathUtil.Normalize(material)).Groups["suffix"].Value.ToLowerInvariant();

    /// <summary> The model of the face, or null without one. </summary>
    internal CharacterModel? Face
        => _appearance.Models.FirstOrDefault(model => model.Slot == HumanSlot.Face);

    /// <summary> The materials of the face, by the end of their names, such as "iri_a". </summary>
    internal IReadOnlyDictionary<string, string> GetFaceMaterials()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Face is not { } face)
            return result;

        foreach (var name in ReadModel(face.ModelPath).Materials)
            if (FaceMaterialNameRegex().Match(name) is { Success: true } match && _appearance.FindMaterial(face, name) is { } path)
                result.TryAdd(match.Groups["suffix"].Value, path);
        return result;
    }

    /// <summary> The materials with the skin of the body in everything that is worn and below it, by the kind of body. </summary>
    internal IReadOnlyDictionary<string, string> GetSkinMaterials()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in WornClothes)
        {
            if (TryRead(() => ReadModel(piece.ModelPath)) is not { } model)
                continue;

            foreach (var name in model.Materials)
                if (SkinMaterialNameRegex().Match(GamePathUtil.Normalize(name)) is { Success: true } match)
                    Add(match.Groups["suffix"].Value);
        }

        // The body that is there without gear, which can be a modded one.
        foreach (var path in _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys))
            if (SkinMaterialNameRegex().Match(Path.GetFileName(path)) is { Success: true } match)
                Add(match.Groups["suffix"].Value);
        Add("a");
        return result;

        void Add(string kind)
        {
            // Without this kind of body, another one is found.
            if (!result.ContainsKey(kind) && FindSkinMaterial(kind) is { } path && GetSkinName(Path.GetFileName(path)) == kind.ToLowerInvariant())
                result[kind] = path;
        }
    }

    /// <summary> The material for a kind of body, also if nothing that is worn has it. </summary>
    internal string? FindBodyMaterial(string kind)
        => FindSkinMaterial(kind) is { } path && GetSkinName(Path.GetFileName(path)) == kind.ToLowerInvariant() ? path : null;

    [GeneratedRegex(@"mt_c\d{4}f\d{4}_(?<suffix>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex FaceMaterialNameRegex();

    private Dictionary<EquipSlot, WholeBody> FindWholeBodies()
    {
        var result = new Dictionary<EquipSlot, WholeBody>();
        // Lalafell keep the body and underwear of the game.
        if (Bodies == null || _race is GenderRace.LalafellMale or GenderRace.LalafellFemale)
            return result;

        var slots = SkinSlots.Where(slot => FindBodyWithoutGear(slot) is { IsModded: false }).ToArray();
        var worn = new Dictionary<EquipSlot, (MdlFile Model, string Material)>();
        foreach (var slot in SkinSlots)
            if (_worn.GetValueOrDefault(GetPart(slot))?.FirstOrDefault(piece => piece.IsModded) is { } piece
                && TryRead(() => ReadAdjustedModel(piece)) is { } model && FindSkinMaterialName(model) is { } material)
                worn[slot] = (model, material);
        // The parts that the look has without gear say the most about the others.
        foreach (var slot in SkinSlots.Where(slot => !worn.ContainsKey(slot)))
            if (FindBodyWithoutGear(slot) is { IsModded: true } bare
                && TryRead(() => ReadAdjustedModel(bare)) is { } model && FindSkinMaterialName(model) is { } material)
                worn[slot] = (model, material);
        if (slots.Length == 0 || worn.Count == 0)
            return result;

        var kinds = worn.GroupBy(item => GetBodyKind(item.Value.Material))
            .Select(group => new WornSkin(group.Key, group.ToDictionary(item => item.Key, item => ReadShape(item.Value.Model, item.Value.Material))))
            .OrderByDescending(group => BodyCover.GetArea(group.Meshes.SelectMany(item => item.Value))).ToArray();
        result = FindWholeBodies(slots, worn, kinds[0], string.Empty);
        if (kinds.Length == 1)
            return result;

        // Pieces can be made for different bodies. Hands and feet have to go on with the skin that is next to them. The rest is
        // of one kind, since it is mostly visible together.
        var others = new Dictionary<string, Dictionary<EquipSlot, WholeBody>>();
        foreach (var slot in slots)
        {
            // Without a whole body of the most used kind, the skin in the piece itself still says more than the game.
            var next = slot is EquipSlot.Hands or EquipSlot.Feet ? FindKindNextTo(slot, kinds)
                : result.ContainsKey(slot) ? null : Array.Find(kinds, kind => kind.Kind != BodyKinds.Game && kind.Meshes.ContainsKey(slot));
            if (next == null || next == kinds[0])
                continue;

            if (!others.TryGetValue(next.Kind, out var bodies))
                others[next.Kind] = bodies = FindWholeBodies(slots, worn, next, $"{others.Count + 2}");
            if (bodies.TryGetValue(slot, out var body))
                result[slot] = body;
            else if (next.Kind == BodyKinds.Game)
                result.Remove(slot);
        }

        return result;
    }

    /// <summary> The skin of one kind of body in everything that is worn. </summary>
    private sealed record WornSkin(string Kind, Dictionary<EquipSlot, List<ViewerMesh>> Meshes);

    /// <summary> The kind of the skin that hands or feet go on with, or null if there is only cloth. </summary>
    private WornSkin? FindKindNextTo(EquipSlot slot, IEnumerable<WornSkin> kinds)
    {
        if (TryRead(() => FindBodyWithoutGear(slot) is { } piece && ReadAdjustedModel(piece) is { } model
                          && FindSkinMaterialName(model) is { } material ? ReadShape(model, material) : null) is not { } bare)
            return null;

        var end = bare.SelectMany(mesh => mesh.Indices.Distinct().Select(index => mesh.Vertices[index].Position)).ToArray();
        if (end.Length == 0)
            return null;

        var reach = new Vector3(LargestSeam);
        var (minimum, maximum) = (end.Aggregate(Vector3.Min) - reach, end.Aggregate(Vector3.Max) + reach);
        return kinds.Select(kind => (Kind: kind, Count: kind.Meshes.Where(item => item.Key != slot).SelectMany(item => item.Value)
                .SelectMany(mesh => mesh.Indices.Distinct().Select(index => mesh.Vertices[index].Position))
                .Where(point => Vector3.Min(point, minimum) == minimum && Vector3.Max(point, maximum) == maximum)
                .Count(point => Array.Exists(end, other => Vector3.DistanceSquared(point, other) < LargestSeam * LargestSeam))))
            .Where(item => item.Count > 0).OrderByDescending(item => item.Count).Select(item => item.Kind).FirstOrDefault();
    }

    /// <summary> Finds the parts of one kind of body, which fit to each other and to the skin of this kind. </summary>
    /// <param name="slots"> The parts to find. </param>
    /// <param name="folder"> Keeps the models of several kinds apart. </param>
    private Dictionary<EquipSlot, WholeBody> FindWholeBodies(EquipSlot[] slots, Dictionary<EquipSlot, (MdlFile Model, string Material)> worn,
        WornSkin skins, string folder)
    {
        var result = new Dictionary<EquipSlot, WholeBody>();
        var knownBones = worn.SelectMany(item => item.Value.Model.Bones).ToHashSet(StringComparer.Ordinal);
        var skeletons = new Lazy<List<string>>(ReadSkeletonTexts);
        var fits = skins.Meshes.ToDictionary(item => item.Key, item => new BodyFit(item.Value));
        var recognizer = new BodyRecognizer(KnownBody.Known);
        var stored = SkinSlots.ToDictionary(slot => slot, slot => FindCandidates(slot, skins.Kind, HasBone, recognizer).ToArray());
        var candidates = SkinSlots.ToDictionary(slot => slot, slot => !skins.Meshes.TryGetValue(slot, out var skin) ? stored[slot]
            : stored[slot].Select(candidate => Compare(candidate, fits[slot], skin)).OfType<BodyCandidate>().ToArray() is { Length: > 0 } fitting ? fitting
            : IsOfOtherPart(slot, skin) ? stored[slot] : []);

        // Older body mods use the same texture as the game, which already has a whole body.
        if (skins.Kind == BodyKinds.Game && !skins.Meshes.Any(item => IsBetterThanGame(item.Key, item.Value)))
            return result;

        var names = ReadBody(recognizer).Pieces.Values.Where(piece => piece.Kind == skins.Kind).SelectMany(piece => GetNames(piece.Parts)).ToHashSet();
        var chosen = new Dictionary<EquipSlot, BodyCandidate>();
        var moves = new Dictionary<EquipSlot, Vector3[][]>();
        var edges = new List<(Vector3 Position, Vector3 Offset)>();
        // The best fit says where the parts without any skin to compare are from, since the parts of one mod fit together.
        foreach (var slot in new[] { EquipSlot.Body, EquipSlot.Legs, EquipSlot.Hands, EquipSlot.Feet }
                     .OrderBy(slot => slot is EquipSlot.Hands or EquipSlot.Feet)
                     .ThenBy(slot => candidates[slot].Min(candidate => candidate.Difference) ?? float.MaxValue))
        {
            var folders = chosen.Values.Select(candidate => candidate.Stored.Folder).ToList();
            // Hands and feet have another pose in gloves and shoes, so they only follow the arms and legs, and have to fit to them.
            var isEnd = slot is EquipSlot.Hands or EquipSlot.Feet;
            if (candidates[slot].OrderBy(candidate => isEnd ? MathF.Round(BodyFit.MeasureGap(candidate.Meshes, edges) * 1000f) : 0f)
                    .ThenBy(candidate => candidate.Difference ?? 0f)
                    .ThenBy(candidate => !candidate.Names.Any(names.Contains))
                    .ThenBy(candidate => folders.IndexOf(candidate.Stored.Folder) is >= 0 and var index ? index : folders.Count)
                    .FirstOrDefault() is not { } best)
                continue;

            chosen[slot] = best;
            moves[slot] = BodyFit.Spread(best.Meshes.Select((mesh, index) => (mesh,
                isEnd ? null : FindOffsets(slot, mesh, best.Offsets?[index]))).ToArray(), edges);
            edges.AddRange(BodyFit.FindEdge(best.Meshes, moves[slot]));
        }

        // Only a mod has a skin with a name of its own, so its body is right even without enough skin to compare the shape.
        if (chosen.Values.All(candidate => candidate.Difference == null) && (skins.Kind == BodyKinds.Game || FindBodyMaterial(skins.Kind) == null))
        {
            PluginLog.Information($"[Viewer] No whole body of the kind '{skins.Kind}' fits the look, "
                                  + $"out of {candidates.Sum(item => item.Value.Length)}. The one of the game fills the holes.");
            return result;
        }

        var rules = new OutfitRules(_files, _race, SkinSlots.Where(slot => _worn.ContainsKey(GetPart(slot)))
            .ToDictionary(slot => slot.ToHumanSlot(), slot => _worn[GetPart(slot)][0].Gear.Id));
        foreach (var slot in slots)
        {
            if (!chosen.TryGetValue(slot, out var candidate) || FindCovers(slot, candidate) is not { Count: > 0 } covers)
                continue;

            var path = $"chara/equipment/e0000/model/dellow{folder}/{Path.GetFileName(GamePaths.Mdl.Gear(default, _race, slot))}";
            var offsets = candidate.Meshes.Zip(moves[slot]).ToDictionary(item => item.First.MeshIndex, item => item.Second);
            var material = SeparateSides(candidate, offsets);
            _models[(path, false)] = _models[(path, true)] = candidate.Model;
            result[slot] = new WholeBody(new ViewerPiece("Body", new GearModel(default, slot), slot, new Variant(1), path, true),
                material, offsets, covers);
            PluginLog.Information($"[Viewer] The {GetPart(slot)} without gear is from {candidate.Stored.Source}, "
                                  + $"kind '{skins.Kind}', {(candidate.Description.Length > 0 ? candidate.Description : "without any skin to compare")}.");
        }

        return result;

        // Boots can have some skin of the legs in them, which says nothing about the feet.
        bool IsOfOtherPart(EquipSlot slot, List<ViewerMesh> skin)
            => stored.Where(item => item.Key != slot).SelectMany(item => item.Value).Any(candidate =>
            {
                var body = new BodyFit(candidate.Meshes);
                var (area, shared, _) = BodyFit.Measure(skin.Select(mesh => (mesh, body.FindOffsets(mesh))));
                return shared >= area * SmallestSharedSkin;
            });

        bool HasBone(string bone)
            => bone.StartsWith("j_", StringComparison.Ordinal) || bone.StartsWith("n_", StringComparison.Ordinal)
               || knownBones.Contains(bone) || skeletons.Value.Count == 0
               || skeletons.Value.Any(text => text.Contains(bone, StringComparison.Ordinal));

        bool IsBetterThanGame(EquipSlot slot, List<ViewerMesh> skin)
        {
            if (candidates[slot].Min(candidate => candidate.Difference) is not { } best)
                return false;

            var game = TryRead(() => FindBodyWithoutGear(slot) is { IsModded: false } piece && ReadAdjustedModel(piece) is { } model
                                     && FindSkinMaterialName(model) is { } material
                ? Compare(new BodyCandidate(null!, model, material, ReadShape(model, material)), fits[slot], skin)
                : null);
            return game?.Difference is not { } difference || best + SmallestImprovement < difference;
        }

        // A dress can have the skin of the legs in it, too.
        Vector3?[] FindOffsets(EquipSlot slot, ViewerMesh mesh, Vector3?[]? own)
        {
            var offsets = own ?? new Vector3?[mesh.Vertices.Length];
            foreach (var other in fits.Where(item => item.Key != slot && item.Key is EquipSlot.Body or EquipSlot.Legs))
                offsets = offsets.Zip(other.Value.FindOffsets(mesh), (first, second) => first ?? second).ToArray();
            return offsets;
        }

        HashSet<ViewerPart> FindCovers(EquipSlot slot, BodyCandidate candidate)
        {
            // The model of what is worn can be lost.
            if (LostBodies.Contains(slot) || _worn.ContainsKey(GetPart(slot)) || (WornItems.TryGetValue(slot, out var item) && item.Id.Id != 0))
                return [GetPart(slot)];

            var covers = new HashSet<ViewerPart>();
            foreach (var (other, fit) in fits)
            {
                var (area, shared, _) = BodyFit.Measure(candidate.Meshes.Select(mesh => (mesh, fit.FindOffsets(mesh))));
                if (shared >= area * SmallestCover)
                    covers.Add(GetPart(other));
            }

            if (covers.Count == 0 && rules.IsHidden(slot.ToHumanSlot()))
                covers.Add(ViewerPart.Body);
            return covers;
        }
    }

    /// <summary> The look can have a skin with its own texture for each side. </summary>
    /// <returns> The name of the material to show. </returns>
    private string SeparateSides(BodyCandidate candidate, Dictionary<int, Vector3[]> offsets)
    {
        var name = SideTextures.GetName(candidate.Material);
        if (FindBodyMaterial(GetSkinName(name)) == null)
            return candidate.Material;

        try
        {
            foreach (var (index, copies) in SideTextures.Separate(candidate.Model, Array.IndexOf(candidate.Model.Materials, candidate.Material), name))
                if (offsets.TryGetValue(index, out var own))
                    offsets[index] = [.. own, .. copies.Select(point => own[point])];
            return name;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Viewer] The body has the same skin on both sides: {ex.Message}");
            return candidate.Material;
        }
    }

    // Every look with modded gear asks for these, and someone can have hundreds of bodies. By the hash of the model.
    private static readonly ConcurrentDictionary<string, string?> KnownBodyKinds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(string Hash, GenderRace Race), string[]> KnownBodyNames = new();

    /// <summary> The bodies of a kind, in the shape of the race. The ones that are made for it come first. </summary>
    private IEnumerable<BodyCandidate> FindCandidates(EquipSlot slot, string kind, Func<string, bool> hasBone, BodyRecognizer recognizer)
    {
        var races = _race.Dependencies().Prepend(_race).ToList();
        var isFemale = _race.Split().Item1 == Gender.Female;
        var known = new HashSet<string>();
        var count = 0;
        foreach (var stored in Bodies!.Find(slot).Where(body => (int)body.Race / 100 % 2 == 0 == isFemale
                                                               && body.Race is not (GenderRace.LalafellMale or GenderRace.LalafellFemale))
                     .OrderBy(body => races.IndexOf(body.Race) is >= 0 and var index ? index : races.Count))
        {
            if (count >= MaximumBodies)
                yield break;

            var candidate = TryRead(() =>
            {
                // Models can have many megabytes, and most are of another kind. Their names are at the start.
                if (ReadBodyKind(stored.FilePath) != kind)
                    return null;

                var hash = FileHashes.Get(stored.FilePath);
                if (!known.Add(hash) || (KnownBodyKinds.TryGetValue(hash, out var knownKind) && knownKind != kind))
                    return null;

                var content = File.ReadAllBytes(stored.FilePath);
                // Stays like this for a file that cannot be read.
                KnownBodyKinds[hash] = null;
                var model = new MdlFile(content);
                var material = model.LodCount == 0 ? null : FindSkinMaterialName(model);
                KnownBodyKinds[hash] = material == null ? null : GetBodyKind(material);
                if (material == null || GetBodyKind(material) != kind || !model.Bones.All(hasBone))
                    return null;

                // Bodies are known in the shape of the race that they are made for.
                if (!KnownBodyNames.TryGetValue((hash, stored.Race), out var names))
                    KnownBodyNames[(hash, stored.Race)] = names = GetNames(recognizer.Find(BodyPoints.Read(ReadShape(model, material)), stored.Race)).ToArray();
                if (stored.Race != _race)
                    new RacialModelDeformer(_deformers.Value, stored.Race, _race).Apply(model, SnapshotRaceConverter.GetDefaultBone(slot));
                return new BodyCandidate(stored, model, material, ReadShape(model, material)) { Names = names };
            });
            if (candidate == null)
                continue;

            ++count;
            yield return candidate;
        }
    }

    private static readonly ConcurrentDictionary<string, (long Length, DateTime ChangedUtc, string? Kind)> KnownFileKinds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The kind of body in a file, without reading all of it. </summary>
    private static string? ReadBodyKind(string path)
    {
        var file = new FileInfo(path);
        var (length, changed) = (file.Length, file.LastWriteTimeUtc);
        if (KnownFileKinds.TryGetValue(path, out var known) && known.Length == length && known.ChangedUtc == changed)
            return known.Kind;

        // Stays like this for a file that cannot be read.
        KnownFileKinds[path] = (length, changed, null);
        var model = LookFiles.ReadNames(path);
        var kind = model.LodCount > 0 && FindSkinMaterialName(model) is { } material ? GetBodyKind(material) : null;
        KnownFileKinds[path] = (length, changed, kind);
        return kind;
    }

    private static IEnumerable<string> GetNames(IEnumerable<BodyPart> parts)
        => parts.Where(part => part.IsKnown).SelectMany(part => part.Shapes).Select(shape => shape.Name).Distinct();

    /// <summary> Finds out how well a body fits the skin in the gear, or returns null if it is of another kind. </summary>
    private static BodyCandidate? Compare(BodyCandidate candidate, BodyFit fit, List<ViewerMesh> skin)
    {
        var skinArea = BodyCover.GetArea(skin);
        if (skinArea < SmallestSkin)
            return candidate;

        var offsets = candidate.Meshes.Select(fit.FindOffsets).ToArray();
        var (area, shared, distance) = BodyFit.Measure(candidate.Meshes.Zip(offsets));
        var share = area <= 0f ? 0f : shared / Math.Min(area, skinArea);
        // Little of it can be left under armor. By chance, points at the same place on the texture are far from each other.
        if (share < SmallestSharedSkin && (share < SmallestCertainSkin || distance > LargestCertainDistance))
            return null;

        return candidate with
        {
            Offsets = offsets,
            // A little more of the skin is only worth it if the shape is the same.
            Difference = distance + (1f - shared / area) * 0.01f,
            Description = string.Create(CultureInfo.InvariantCulture,
                $"{shared / area:P0} of it is in the gear, {distance * 1000f:0.0} mm apart")
        };
    }

    /// <summary> The skin of a model with everything that can be turned off, without its material. </summary>
    internal static List<ViewerMesh> ReadShape(MdlFile model, string material)
    {
        var result = new List<ViewerMesh>();
        var hiddenPartCount = 0;
        foreach (var index in GetMeshIndices(model))
            if (model.Meshes[index].MaterialIndex < model.Materials.Length && model.Materials[model.Meshes[index].MaterialIndex] == material
                && model.Meshes[index].VertexCount > 0)
                result.Add(new ViewerMesh(ReadPlaces(index), ReadIndices(model, index, 0, [], ref hiddenPartCount), null!)
                {
                    MeshIndex = index
                });
        return result;

        // Bodies are recognized by their places on the texture that all of them have.
        ViewerVertex[] ReadPlaces(int index)
        {
            var vertices = ReadVertices(model, index);
            if (SideTextures.IsSeparate(material))
                for (var i = 0; i < vertices.Length; ++i)
                    vertices[i] = vertices[i] with { Uv = SideTextures.GetOriginalUv(vertices[i].Uv) };
            return vertices;
        }
    }

    /// <summary> The names of the bones are written in the skeletons as they are. </summary>
    private List<string> ReadSkeletonTexts()
    {
        var ids = _appearance.Models.Where(model => model.Slot != HumanSlot.Unknown).ToDictionary(model => model.Slot, model => model.Id);
        if (_worn.GetValueOrDefault(ViewerPart.Body)?.FirstOrDefault() is { } top)
            ids[HumanSlot.Body] = top.Gear.Id;
        return new CharacterSkeletons(_files, _race, ids).Read().Select(file => Encoding.Latin1.GetString(file.Data)).ToList();
    }

    private static ViewerPart GetPart(EquipSlot slot)
        => GearParts.First(item => item.Slot == slot).Part;

    private static T? TryRead<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Viewer] A body was skipped: {ex.Message}");
            return null;
        }
    }
}
