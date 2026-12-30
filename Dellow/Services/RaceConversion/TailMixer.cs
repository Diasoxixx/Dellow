using Dellow.Common.Utilities;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.Models;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Manipulations;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.RaceConversion;

/// <summary> Makes a mod that has the tail of one mod with the ears that are in the tail of another one. </summary>
/// <param name="to"> Who the new tail is for. </param>
/// <param name="toId"> The number of the tail that it replaces. </param>
public sealed class TailMixer(GameRaceData game, GenderRace to, PrimaryId toId)
{
    private const string EarSuffix = "_ears";
    private const string MaterialExtension = ".mtrl";

    /// <summary> What the user should know about the result. </summary>
    public IReadOnlyList<string> Problems
        => _problems;

    /// <summary> How the user moves and resizes the ears. </summary>
    public PartAdjustment EarAdjustment { get; init; } = PartAdjustment.None;

    private readonly List<string> _problems = [];
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _swaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly NewFiles _newFiles = new();
    private readonly MetaDictionary _changes = new();
    private readonly HashSet<string> _materials = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Writes the mod. </summary>
    /// <param name="tailSettings"> What is set for the mod of the tail in Penumbra, or null for what it starts with. </param>
    /// <param name="earSettings"> The same for the mod of the ears. </param>
    /// <exception cref="InvalidDataException"> There is no tail, or there are no ears. </exception>
    public void Write(string outputPath, TailChoice tail, ModOptionSettings? tailSettings, TailChoice ears, ModOptionSettings? earSettings)
    {
        var tailLook = TailMods.Read(tail, tailSettings);
        var earLook = TailMods.Read(ears, earSettings);
        var tailModel = ReadTail(tail, tailLook);
        var earModel = ReadEars(ears, earLook);
        EarAdjustment.Apply(earModel, TailEars.HeadBone);
        // The materials of the ears always get names of their own, so that both can come from the same mod or have the same names.
        MoveMaterials(tailModel, tail, tailLook, string.Empty);
        MoveMaterials(earModel, ears, earLook, EarSuffix);
        _files[SnapshotRaceConverter.GetTailModelPath(to, toId)] = _newFiles.Add(TailEars.Combine(tailModel, earModel).Write(), null);
        // Otherwise, Miqo'te would have the ears of their hair as well.
        foreach (var look in new[] { tailLook, earLook })
            foreach (var change in look.Manipulations.GlobalEqp.Where(change => change.Type == GlobalEqpType.HideMiqoteEars))
                _changes.TryAdd(change);
        WriteMod(outputPath, [tailLook, earLook]);
    }

    /// <summary> The tail without anything that is on the head, fitted to the new race. </summary>
    private MdlFile ReadTail(TailChoice choice, Look look)
    {
        var model = ReadModel(choice);
        TailSize.ApplyCustomizePlus(model, choice.Race, CustomizePlusUtil.GetProfileJson(look.CustomizePlus));
        TailEars.ApplySettings(model, name => IsShown(choice, look, name), IsSetting);
        TailEars.RemoveFrom(model, true);
        // Also leaves out the materials that only the ears had.
        model = TailEars.CopyParts(model) ?? throw new InvalidDataException($"'{choice.Name}' has only ears there, and no tail.");
        if (choice.Race == to)
            return model;

        SnapshotRaceConverter.KeepTailBones(game, to, model);
        if (!TailFitter.IsSame(choice.Race, to))
            new RacialModelDeformer(game.ReadDeformers(), choice.Race, to).Apply(model, "j_kosi",
                TailFitter.GetMatrices(choice.Race, to, SnapshotRaceConverter.TailRoots));
        var source = look.Design["Customize"] is JObject
            ? SnapshotRaceConverter.GetTailOwner(look.Design, look.Manipulations)
            : GetOwner(choice.Race);
        TailSize.KeepRaceSize(game, model, to, source, GetOwner(to) with { Length = source.Length });
        return model;
    }

    /// <summary> Someone with a tail of the usual length. </summary>
    private static TailSize.Owner GetOwner(GenderRace race)
    {
        const byte usualLength = 50;
        var clan = race switch
        {
            GenderRace.MiqoteMale or GenderRace.MiqoteFemale => SubRace.SeekerOfTheSun,
            GenderRace.AuRaMale or GenderRace.AuRaFemale => SubRace.Raen,
            GenderRace.HrothgarMale or GenderRace.HrothgarFemale => SubRace.Helion,
            _ => SubRace.Unknown
        };
        return new TailSize.Owner(new MetaDictionary(), clan, race is GenderRace.MiqoteFemale or GenderRace.AuRaFemale or GenderRace.HrothgarFemale, usualLength);
    }

    private MdlFile ReadEars(TailChoice choice, Look look)
    {
        var tail = ReadModel(choice);
        TailSize.ApplyCustomizePlus(tail, choice.Race, CustomizePlusUtil.GetProfileJson(look.CustomizePlus), false);
        var model = TailEars.TakeFrom(tail, name => IsShown(choice, look, name))
                    ?? throw new InvalidDataException($"'{choice.Name}' shows no ears there. An option for them may be off in Penumbra.");
        if (choice.Race == to)
            return model;

        // The heads of the races have different sizes, also where their tails are at the same place.
        var deformer = new RacialModelDeformer(game.ReadDeformers(), choice.Race, to);
        deformer.Apply(model, TailEars.HeadBone, new Dictionary<string, TransformMatrix>(TailEars.GetMatrices(model, deformer)));
        return model;
    }

    private static MdlFile ReadModel(TailChoice choice)
        => new(File.ReadAllBytes(choice.FilePath));

    private static bool IsShown(TailChoice choice, Look look, string attribute)
        => SnapshotRaceConverter.IsShown(look.Manipulations, attribute, HumanSlot.Ear, choice.Id, choice.Race);

    private static bool IsSetting(string attribute)
        => ShapeAttributeString.TryRead(attribute, out var name) && name.ValidateCustomAttributeString();

    /// <summary> Brings the materials of a model along with their textures, at the paths where the new tail looks for them. </summary>
    /// <param name="suffix"> What their names get at the end. </param>
    private void MoveMaterials(MdlFile model, TailChoice choice, Look look, string suffix)
    {
        for (var i = 0; i < model.Materials.Length; ++i)
        {
            var name = model.Materials[i];
            if (SnapshotMixer.IsFullPath(name))
            {
                // These are at the same place for everyone, so the other mod may have something else there.
                model.Materials[i] = _files.ContainsKey(name) || _swaps.ContainsKey(name) ? LookTextures.GetPrivatePath(look, name) : name;
                CopyMaterial(name, [model.Materials[i]], look, choice);
                continue;
            }

            if (!name.StartsWith('/'))
                continue;

            var newName = GetFreeName(SnapshotRaceConverter.TailMaterialRegex().Replace(name, $"/mt_c{to.ToRaceCode()}t{toId.Id:D4}_"), suffix);
            model.Materials[i] = newName;
            CopyMaterial(FindMaterial(choice, look, name, false), SnapshotRaceConverter.GetTailMaterialPaths(to, toId, newName).ToArray(), look, choice);
            if (SnapshotRaceConverter.HasSecondClanMaterials(to, toId))
                CopyMaterial(FindMaterial(choice, look, name, true), [SnapshotRaceConverter.GetSecondClanMaterialPath(to, toId, newName)], look, choice);
        }
    }

    private string GetFreeName(string name, string suffix)
    {
        var start = (name.EndsWith(MaterialExtension, StringComparison.OrdinalIgnoreCase) ? name[..^MaterialExtension.Length] : name) + suffix;
        var result = start + MaterialExtension;
        for (var number = 2; !_materials.Add(result); ++number)
            result = $"{start}{number}{MaterialExtension}";
        return result;
    }

    /// <summary> The path of the material that a character with this mod shows. </summary>
    /// <param name="isSecondClan"> Whether to prefer the one of Xaela, which have materials of their own. </param>
    private string FindMaterial(TailChoice choice, Look look, string name, bool isSecondClan)
    {
        var files = new LookFiles(game, look);
        var paths = SnapshotRaceConverter.GetTailMaterialPaths(choice.Race, choice.Id, name).ToList();
        if (SnapshotRaceConverter.HasSecondClanMaterials(choice.Race, choice.Id))
            paths.Insert(isSecondClan ? 0 : paths.Count, SnapshotRaceConverter.GetSecondClanMaterialPath(choice.Race, choice.Id, name));
        return paths.Find(files.IsModded) ?? paths.Find(game.FileExists) ?? paths[0];
    }

    private void CopyMaterial(string source, string[] targets, Look look, TailChoice choice)
    {
        if (!new LookFiles(game, look).Exists(source))
        {
            var problem = $"Some materials of '{choice.Name}' are missing, so parts of it may be invisible.";
            if (!_problems.Contains(problem))
                _problems.Add(problem);
            return;
        }

        foreach (var target in targets)
            if (look.Files.TryGetValue(source, out var token))
                _files[target] = token;
            else if (look.Swaps.GetValueOrDefault(source, source) is var original && !original.Equals(target, StringComparison.OrdinalIgnoreCase))
                _swaps[target] = original;
        new LookTextures(look, _files, _swaps, _newFiles, game.ReadFile, game.FileExists).Keep(source, targets);
    }

    private void WriteMod(string outputPath, IReadOnlyList<Look> looks)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(outputPath);
        try
        {
            Directory.CreateDirectory(folder);
            var plan = new PmpExportPlan(new Dictionary<string, string>(), _swaps, _changes, folder);
            var written = new Dictionary<string, string?>();
            foreach (var (gamePath, token) in _files)
            {
                if (!written.TryGetValue(token, out var file))
                {
                    if (_newFiles.TryGetValue(token, out var data))
                        File.WriteAllBytes(file = Path.Combine(folder, token), data);
                    else
                        file = looks.Select(look => look.FindFile(token)).FirstOrDefault(File.Exists);
                    written[token] = file;
                }

                // Looks of friends can know files only by their name.
                if (file != null)
                    plan.OtherFiles[gamePath] = file;
                else
                    _problems.Add($"The file '{Path.GetFileName(gamePath)}' is missing.");
            }

            using (var archive = new ZipWriter(temporaryPath))
            {
                plan.Write(archive, ModMetadataBuilder.BuildSnapshotMetadata(Path.GetFileNameWithoutExtension(outputPath)),
                    new PmpDefaultMod { FileSwaps = plan.Swaps, Manipulations = PenumbraMetaCodec.ConvertToJObjects(plan.Manipulations) });
                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryPath, outputPath);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }
}
