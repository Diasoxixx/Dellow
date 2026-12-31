using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using Dellow.Services.ClippingFix;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Files;

namespace Dellow.Services.LookTools;

/// <param name="FitsHair"> Whether hair is pressed down below the hat. </param>
/// <param name="HeelHeight"> How far to lift the character, in meters, or null to leave it as it is. </param>
/// <param name="Stamps"> The pictures on the skin and the gear, from the lowest to the highest one. </param>
public sealed record LookAdjustments(bool FitsHair, float? HeelHeight, IReadOnlyList<SkinStamp> Stamps)
{
    public static readonly LookAdjustments None = new(false, null, []);

    /// <summary> The bodies that the gear is reshaped for. </summary>
    public IReadOnlyList<BodyTarget> Bodies { get; init; } = [];

    /// <summary> Other dyes for the gear. </summary>
    public IReadOnlyList<DyeChoice> Dyes { get; init; } = [];

    /// <summary> How the skin of the body gets the color of the face, or null to leave it as it is. </summary>
    public NeckMatch? Neck { get; init; }

    /// <summary> Which model is changed so that the face and the body fit together, or null to leave both as they are. </summary>
    public NeckSide? Seam { get; init; }

    public bool Equals(LookAdjustments? other)
        => other != null && FitsHair == other.FitsHair && HeelHeight == other.HeelHeight && Stamps.SequenceEqual(other.Stamps)
           && Bodies.SequenceEqual(other.Bodies) && Dyes.SequenceEqual(other.Dyes) && Neck == other.Neck && Seam == other.Seam;

    /// <summary> The viewer can draw pictures on its own, so the look only needs them when it is saved. </summary>
    public LookAdjustments WithoutStamps()
        => Stamps.Count == 0 ? this : this with { Stamps = [] };

    public override int GetHashCode()
        => HashCode.Combine(FitsHair, HeelHeight, Stamps.Count, Bodies.Count, Dyes.Count, Neck, Seam);
}

/// <param name="Look"> The changed look. </param>
/// <param name="HairNote"> What happened to the hair, or null if nothing was asked for. </param>
/// <param name="HeelNote"> Why the height could not be set, or null. </param>
/// <param name="StampNote"> Why pictures are not on the skin, or null. </param>
public sealed record AdjustedLook(OutfitLabLook Look, string? HairNote, string? HeelNote, string? StampNote = null)
{
    /// <summary> What happened to the gear for another body, or null if nothing was asked for. </summary>
    internal BodySwapResult? BodyResult { get; init; }

    /// <summary> What happened to the color of the neck, or null if nothing was asked for. </summary>
    public string? NeckNote { get; init; }

    /// <summary> What happened to the edges of the models at the neck, or null if nothing was asked for. </summary>
    public string? SeamNote { get; init; }
}

/// <summary> Changes the models of a look in ways that do not need anything from another one. </summary>
public static class LookAdjuster
{
    private const string TopHairAttribute = "atr_kam";
    // Ears and horns come out of a hat on purpose.
    private static readonly string[] KeptAttributes = ["atr_top", "atr_hrn", "atr_mim"];
    // Hair that loses more than this below a hat was not made for one.
    private const float LargestHiddenShare = 0.7f;
    private const float SmallestCoverage = 0.02f;

    /// <param name="open"> Creates a reader for a look. </param>
    /// <param name="shapes"> All bodies that are known, or null for the ones that Dellow comes with. </param>
    internal static async Task<AdjustedLook> ApplyAsync(OutfitLabLook look, LookAdjustments adjustments,
        Func<SnapshotMixer.Look, Task<SnapshotModelReader>> open, IReadOnlyList<KnownBody>? shapes = null)
    {
        if (adjustments.Dyes.Count > 0)
            look = new OutfitLabLook(look.Look with { Design = LookDyer.Apply(look.Look.Design, adjustments.Dyes) }, look.NewFiles, look.Problems);

        // First, since everything else depends on the shape of the gear.
        BodySwapResult? bodyResult = null;
        if (adjustments.Bodies.Count > 0)
        {
            bodyResult = BodySwapper.Apply(look, await open(look.Look).ConfigureAwait(false), adjustments.Bodies, shapes ?? KnownBody.Known);
            look = bodyResult.Look;
        }

        string? hairNote = null;
        string? heelNote = null;
        if (adjustments.HeelHeight is { } height)
            (look, heelNote) = SetHeels(look, height, await open(look.Look).ConfigureAwait(false));
        if (adjustments.FitsHair)
            (look, hairNote) = await FitHairAsync(look, open).ConfigureAwait(false);
        string? seamNote = null;
        if (adjustments.Seam is { } side)
            (look, seamNote) = JoinNeck(look, side, await open(look.Look).ConfigureAwait(false));
        string? neckNote = null;
        if (adjustments.Neck is { } neck)
            (look, neckNote) = MatchNeck(look, neck, await open(look.Look).ConfigureAwait(false));
        if (adjustments.Seam != null || adjustments.Neck != null)
            look = FixNeckRing(look, await open(look.Look).ConfigureAwait(false));
        string? stampNote = null;
        if (adjustments.Stamps.Count > 0)
            (look, stampNote) = await StampAsync(look, adjustments.Stamps, open).ConfigureAwait(false);
        return new AdjustedLook(look, hairNote, heelNote, stampNote) { BodyResult = bodyResult, NeckNote = neckNote, SeamNote = seamNote };
    }

    /// <returns> The changed look, and a note for the user or null. </returns>
    /// <param name="open"> Creates a reader for a look. </param>
    internal static async Task<(OutfitLabLook Look, string? Note)> StampAsync(OutfitLabLook look, IReadOnlyList<SkinStamp> stamps,
        Func<SnapshotMixer.Look, Task<SnapshotModelReader>> open)
    {
        var reader = await open(look.Look).ConfigureAwait(false);
        var newFiles = look.NewFiles.Clone();
        string? sideNote = null;
        if (SkinStamper.SeparateSides(reader, ReadBodies(reader), stamps, newFiles) is var (separated, placed, problem))
        {
            (stamps, sideNote) = (placed, problem);
            reader = await open(separated).ConfigureAwait(false);
        }

        var (changed, note) = SkinStamper.Apply(reader, ReadBodies(reader), stamps, newFiles);
        return (new OutfitLabLook(changed, newFiles, look.Problems), sideNote ?? note);
    }

    private static (OutfitLabLook, string) JoinNeck(OutfitLabLook look, NeckSide side, SnapshotModelReader reader)
    {
        try
        {
            return NeckJoiner.Join(look, reader, ReadBodies(reader), side);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Neck] The seam could not be closed: {ex}");
            return (look, $"The seam could not be closed. {ex.Message}");
        }
    }

    private static OutfitLabLook FixNeckRing(OutfitLabLook look, SnapshotModelReader reader)
    {
        try
        {
            return NeckRing.Fix(look, reader, ReadBodies(reader));
        }
        catch (Exception ex)
        {
            // Everything else still helps.
            PluginLog.Error($"[Neck] The ring between the head and the body could not be changed: {ex}");
            return look;
        }
    }

    private static (OutfitLabLook, string) MatchNeck(OutfitLabLook look, NeckMatch match, SnapshotModelReader reader)
    {
        try
        {
            var newFiles = look.NewFiles.Clone();
            var (changed, note) = SkinStamper.MatchNeck(reader, ReadBodies(reader), match, newFiles);
            return (ReferenceEquals(changed, look.Look) ? look : new OutfitLabLook(changed, newFiles, look.Problems), note);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Neck] The colors could not be matched: {ex}");
            return (look, $"The colors could not be matched. {ex.Message}");
        }
    }

    /// <summary> The character as it is, and without clothes. </summary>
    private static ViewerModel[] ReadBodies(SnapshotModelReader reader)
    {
        var parts = reader.Parts.Where(part => part != ViewerPart.Weapons).ToHashSet();
        var dressed = reader.ReadCharacter(parts);
        parts.ExceptWith([ViewerPart.Body, ViewerPart.Hands, ViewerPart.Legs, ViewerPart.Feet]);
        var undressed = reader.ReadCharacter(parts);
        return [dressed, undressed];
    }

    private static (OutfitLabLook, string?) SetHeels(OutfitLabLook look, float height, SnapshotModelReader reader)
    {
        if (HeelHeight.Measure(reader) is not { } info)
            return (look, "This look has no shoes.");

        var model = reader.ReadOriginalModel(info.ModelPath).Model;
        return HeelHeight.TryWrite(model, height)
            ? (Replace(look, info.ModelPath, model), null)
            : (look, "These shoes have no room for a height.");
    }

    private static async Task<(OutfitLabLook, string)> FitHairAsync(OutfitLabLook look, Func<SnapshotMixer.Look, Task<SnapshotModelReader>> open)
    {
        var reader = await open(look.Look).ConfigureAwait(false);
        if (reader.HeadGear.Count == 0)
            return (look, "This look has no hat.");
        if (reader.HairPath is not { } path)
            return (look, "The hair could not be found.");

        var hats = reader.HeadGear.Select(piece => piece.ModelPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var model = reader.ReadOriginalModel(path).Model;
        var shown = Read(reader);
        var total = Enumerable.Range(model.Lods[0].MeshIndex, model.Lods[0].MeshCount).Sum(index => model.Meshes[index].IndexCount);
        var wasBald = shown.Meshes.Where(IsHair).Sum(mesh => (long)mesh.Indices.Length) < total * (1f - LargestHiddenShare);
        if (wasBald && ShowTopHair(model))
        {
            var changed = Replace(look, path, model);
            var changedReader = await open(changed.Look).ConfigureAwait(false);
            var changedModel = Read(changedReader);
            if (changedModel.Meshes.Any(IsHair))
                (look, reader, shown) = (changed, changedReader, changedModel);
            else
                wasBald = false;
        }
        else
        {
            wasBald = false;
        }

        if (!shown.Meshes.Any(IsHair))
            return (look, "This hat hides all of the hair, so nothing comes through it.");
        if (!shown.Meshes.Any(mesh => hats.Contains(mesh.ModelPath)))
            return (look, "The hat is not shown on this character.");

        var result = HatHairFitter.Fit(shown, hats, path, GetKeptPoints(model));
        if (result == null || result.Coverage < SmallestCoverage && result.Before == 0f)
            return (look, wasBald ? "The hair is back under the hat." : "Nothing comes through this piece.");
        // Hair that is below the hat already would only get flatter each time.
        if (result.Moves.Count > 0 && (result.Before > 0f || wasBald))
            look = GearReshaper.Apply(reader, result.Moves, look.Problems);

        var part = result.Before < 0.001f
            ? "Less than 0.1%"
            : string.Create(CultureInfo.InvariantCulture, $"{result.Before * 100f:0.#}%");
        return (look, result.Before > 0f
            ? $"{part} of the hair behind the hat came through it. Now it stays below.{(wasBald ? " The hair that was missing is back." : string.Empty)}"
            : wasBald ? "The hair is back under the hat." : "No hair came through the hat.");

        ViewerModel Read(SnapshotModelReader source)
            => source.ReadCharacter(source.Parts.Where(part => part is ViewerPart.Head or ViewerPart.Hair).ToHashSet());

        bool IsHair(ViewerMesh mesh)
            => string.Equals(mesh.ModelPath, path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary> Hats turn this part of the hair off. In some mods, that is all of it. </summary>
    private static bool ShowTopHair(MdlFile model)
    {
        var index = Array.IndexOf(model.Attributes, TopHairAttribute);
        if (index is < 0 or >= 32)
            return false;

        for (var i = 0; i < model.SubMeshes.Length; ++i)
            model.SubMeshes[i].AttributeIndexMask &= ~(1u << index);
        return true;
    }

    private static Dictionary<int, IReadOnlySet<int>> GetKeptPoints(MdlFile model)
    {
        var mask = 0u;
        for (var i = 0; i < Math.Min(model.Attributes.Length, 32); ++i)
            if (KeptAttributes.Contains(model.Attributes[i]))
                mask |= 1u << i;

        var result = new Dictionary<int, IReadOnlySet<int>>();
        for (var i = 0; i < model.Meshes.Length && mask != 0; ++i)
        {
            var mesh = model.Meshes[i];
            var points = new HashSet<int>();
            foreach (var part in model.SubMeshes.Skip(mesh.SubMeshIndex).Take(mesh.SubMeshCount).Where(part => (part.AttributeIndexMask & mask) != 0))
                for (var j = 0; j < part.IndexCount; ++j)
                    points.Add(BitConverter.ToUInt16(model.RemainingData, (int)(model.IndexOffset[0] + (part.IndexOffset + j) * sizeof(ushort))));
            if (points.Count > 0)
                result[i] = points;
        }

        return result;
    }

    private static OutfitLabLook Replace(OutfitLabLook look, string path, MdlFile model)
    {
        var newFiles = look.NewFiles.Clone();
        var files = new Dictionary<string, string>(look.Look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Look.Swaps, StringComparer.OrdinalIgnoreCase);
        files[path] = newFiles.Add(model.Write(), files.GetValueOrDefault(path));
        swaps.Remove(path);
        return new OutfitLabLook(look.Look with { Files = files, Swaps = swaps, NewFiles = newFiles }, newFiles, look.Problems);
    }
}
