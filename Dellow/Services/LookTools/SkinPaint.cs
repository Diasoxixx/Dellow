using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Dellow.Services.Bodies;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using static Dellow.Services.SnapshotManager.SnapshotMixer;

namespace Dellow.Services.LookTools;

/// <summary>
/// Puts the eyes, the makeup or the tattoos of one look on another. The shape of the face and the body stay the ones of the
/// character, so only the colors on the skin are taken.
/// </summary>
internal static partial class SkinPaint
{
    private const string FaceSkin = "fac_a";
    private const ushort SecondClanOffset = 100;
    private const byte NumberMask = 0x7F;

    private static readonly CustomizeIndex[] EyeOptions =
        [CustomizeIndex.EyeColorRight, CustomizeIndex.EyeColorLeft, CustomizeIndex.EyeShape, CustomizeIndex.SmallIris];

    private static readonly CustomizeIndex[] LipOptions = [CustomizeIndex.Lipstick, CustomizeIndex.LipColor];

    private static readonly CustomizeIndex[] FacePaintOptions =
        [CustomizeIndex.FacePaint, CustomizeIndex.FacePaintReversed, CustomizeIndex.FacePaintColor];

    // The names that Glamourer has for its exact colors.
    private static readonly string[] EyeColors = ["RightEye", "LeftEye", "RightLimbalIntensity", "LeftLimbalIntensity"];
    private static readonly string[] FacePaintColors = ["DecalColor", "FacePaintUvMultiplier", "FacePaintUvOffset"];

    /// <summary> What a file of a mod is for, as far as its path tells. </summary>
    public static RaceConversionParts GetPart(string path)
        => EyePathRegex().IsMatch(path) ? RaceConversionParts.Eyes
            : MakeupPathRegex().IsMatch(path) ? RaceConversionParts.Makeup
            : TattooPathRegex().IsMatch(path) ? RaceConversionParts.Tattoos
            : RaceConversionParts.None;

    /// <param name="source"> The look with the eyes, makeup or tattoos. </param>
    /// <param name="wearer"> The look that gets them. </param>
    /// <param name="newFiles"> Gets the changed files by their content hash. </param>
    public static (Look Result, IReadOnlyList<string> Problems) PutOn(GameRaceData game, SnapshotModelReader source, SnapshotModelReader wearer,
        RaceConversionParts parts, NewFiles newFiles)
        => new Painter(game, source, wearer, newFiles).Run(parts);

    private sealed class Painter
    {
        private readonly GameRaceData _game;
        private readonly SnapshotModelReader _source;
        private readonly SnapshotModelReader _wearer;
        private readonly NewFiles _newFiles;
        private readonly Look _from;
        private readonly Look _to;
        private readonly JObject _design;
        private readonly Dictionary<string, string> _files;
        private readonly Dictionary<string, string> _swaps;
        private readonly LookTextures _textures;
        private readonly List<string> _problems = [];

        public Painter(GameRaceData game, SnapshotModelReader source, SnapshotModelReader wearer, NewFiles newFiles)
        {
            (_game, _source, _wearer, _newFiles) = (game, source, wearer, newFiles);
            (_from, _to) = (source.Files.Look, wearer.Files.Look);
            _design = (JObject)_to.Design.DeepClone();
            _files = new Dictionary<string, string>(_to.Files, StringComparer.OrdinalIgnoreCase);
            _swaps = new Dictionary<string, string>(_to.Swaps, StringComparer.OrdinalIgnoreCase);
            _textures = new LookTextures(_from, _files, _swaps, newFiles, game.ReadFile, game.FileExists);
        }

        public (Look, IReadOnlyList<string>) Run(RaceConversionParts parts)
        {
            if (parts.HasFlag(RaceConversionParts.Eyes))
                Try("The eyes", PutEyes);
            if (parts.HasFlag(RaceConversionParts.Makeup))
                Try("The makeup", PutMakeup);
            if (parts.HasFlag(RaceConversionParts.Tattoos))
                Try("The tattoos", PutTattoos);
            return (_to with { Design = _design, Files = _files, Swaps = _swaps }, _problems);
        }

        private void Try(string name, Action put)
        {
            try
            {
                put();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Outfit lab] {name} could not be taken over: {ex}");
                _problems.Add($"{name} could not be taken over completely. {ex.Message}");
            }
        }

        private void PutEyes()
        {
            CopyOptions(EyeOptions);
            CopyColors(EyeColors);
            // Au Ra have rings around their eyes in the color that others have for tattoos.
            if (IsAuRa(_source) && IsAuRa(_wearer))
                CopyFeatureColor();

            var sources = _source.GetFaceMaterials().Where(item => IsEye(item.Key)).ToArray();
            var targets = _wearer.GetFaceMaterials().Where(item => IsEye(item.Key)).ToArray();
            if (sources.Length == 0 || targets.Length == 0)
            {
                _problems.Add("Only the color of the eyes was taken, because their material is missing.");
                return;
            }

            foreach (var (suffix, target) in targets)
                CopyMaterial(sources.FirstOrDefault(item => item.Key.Equals(suffix, StringComparison.OrdinalIgnoreCase)).Value ?? sources[0].Value, target);

            static bool IsEye(string suffix)
                => suffix.StartsWith("iri", StringComparison.OrdinalIgnoreCase);
        }

        private void PutMakeup()
        {
            // Hrothgar have the pattern of their fur instead of a lipstick.
            if (IsHrothgar(_source) == IsHrothgar(_wearer))
            {
                CopyOptions(LipOptions);
                CopyColors(["LipDiffuse"]);
            }

            CopyOptions(FacePaintOptions);
            CopyColors(FacePaintColors);
            var paint = SnapshotRaceConverter.ReadCustomize((JObject)_from.Design["Customize"]!, CustomizeIndex.FacePaint) & NumberMask;
            if (paint != 0)
                CopyTexture(GamePaths.Tex.FaceDecal((byte)paint));

            if (_source.Race != _wearer.Race)
            {
                _problems.Add("Only lipstick and face paint were taken, because the faces of other races have another layout.");
                return;
            }

            if (_source.GetFaceMaterials().GetValueOrDefault(FaceSkin) is not { } source
                || _wearer.GetFaceMaterials().GetValueOrDefault(FaceSkin) is not { } target)
            {
                _problems.Add("Only lipstick and face paint were taken, because the material of a face is missing.");
                return;
            }

            CopyColorTextures(source, target, true);
            if (GetFaceNumber(_source) != GetFaceNumber(_wearer))
                _problems.Add("The makeup was made for another face, so look closely if it fits.");
        }

        private void PutTattoos()
        {
            CopyOptions([CustomizeIndex.LegacyTattoo]);
            if (!IsAuRa(_source) && !IsAuRa(_wearer))
                CopyFeatureColor();
            CopyTexture(GamePaths.Tex.LegacyDecal);

            // The colors would end up all over the wrong places.
            if (!HasSameBodyLayout(_source, _wearer))
            {
                _problems.Add("The tattoos in the skin were not taken, because the two bodies have another layout.");
                return;
            }

            var isPainted = false;
            Exception? failure = null;
            var targets = _wearer.GetSkinMaterials();
            foreach (var (kind, target) in targets)
            {
                if (_source.FindBodyMaterial(kind) is not { } source || !IsSkin(_source, source) || !IsSkin(_wearer, target))
                    continue;

                try
                {
                    // The bumps are the ones of the character, such as scales. The same race has the same ones.
                    if (_source.Race == _wearer.Race && SnapshotRaceConverter.GetClan(_from.Design).Clan == SnapshotRaceConverter.GetClan(_to.Design).Clan)
                        CopyMaterial(source, target);
                    else
                        CopyColorTextures(source, target, false);
                }
                catch (Exception ex)
                {
                    // The other kinds of skin can still get them.
                    failure = ex;
                    continue;
                }

                // Only a body mod can have another one for the same path.
                isPainted |= kind != "a" || !targets.Keys.Any(other => other != "a");
            }

            if (failure != null)
                ExceptionDispatchInfo.Throw(failure);
            if (!isPainted)
                _problems.Add(GetOtherBodyProblem(targets.Keys));
        }

        private string GetOtherBodyProblem(IEnumerable<string> targets)
        {
            var made = GetNames(_source.GetSkinMaterials().Keys, _source);
            var own = GetNames(targets, _wearer);
            return made.Length == 0 || own.Length == 0
                ? "The tattoos are for another kind of body mod, so they do not fit."
                : $"The tattoos are for {made} textures, and the character has {own}, so they do not fit.";

            static string GetNames(IEnumerable<string> kinds, SnapshotModelReader reader)
                => string.Join(" or ", kinds.Where(kind => !kind.Equals(BodyKinds.Game, StringComparison.OrdinalIgnoreCase) && !BodyKinds.IsAddition(kind))
                    .Select(kind => BodyKinds.GetName(kind, reader.Race.Split().Item1 == Gender.Female)).Distinct());
        }

        private static bool IsSkin(SnapshotModelReader reader, string path)
            => reader.Files.Read(path) is { } data
               && CharacterAppearance.GetSurface(new MtrlFile(data), reader.Race, path) is ViewerSurface.Skin or ViewerSurface.Fur;

        /// <summary> The bodies of one gender share a layout, apart from Lalafell and male Hrothgar, which have their own. </summary>
        private static bool HasSameBodyLayout(SnapshotModelReader first, SnapshotModelReader second)
        {
            return first.Race == second.Race
                   || (first.Race.Split().Item1 == second.Race.Split().Item1 && !HasOwnBody(first.Race) && !HasOwnBody(second.Race));

            static bool HasOwnBody(GenderRace race)
                => race is GenderRace.LalafellMale or GenderRace.LalafellFemale or GenderRace.HrothgarMale;
        }

        private static bool IsAuRa(SnapshotModelReader reader)
            => reader.Race is GenderRace.AuRaFemale or GenderRace.AuRaMale;

        private static bool IsHrothgar(SnapshotModelReader reader)
            => reader.Race is GenderRace.HrothgarFemale or GenderRace.HrothgarMale;

        private static int GetFaceNumber(SnapshotModelReader reader)
            => (reader.Face?.Id.Id ?? 0) % SecondClanOffset;

        /// <summary> Shows a material of the other look with its own textures. </summary>
        private void CopyMaterial(string source, string target)
        {
            CopyFile(source, target);
            _textures.Keep(source, [target]);
        }

        /// <summary> Keeps the material of the character, but with the colors of the other one. </summary>
        /// <param name="hasMask"> Whether to take what shines as well. </param>
        private void CopyColorTextures(string source, string target, bool hasMask)
        {
            var from = new MtrlFile(_source.Files.Read(source) ?? throw new FileNotFoundException("A material is missing."));
            var to = new MtrlFile(_wearer.Files.Read(target) ?? throw new FileNotFoundException("A material is missing."));
            var isChanged = false;
            foreach (var id in hasMask ? new[] { ShpkFile.DiffuseSamplerId, ShpkFile.MaskSamplerId } : [ShpkFile.DiffuseSamplerId])
            {
                if (Find(from, id) is not { } sourceIndex || Find(to, id) is not { } targetIndex)
                    continue;

                GamePaths.Tex.HandleDx11Path(from.Textures[sourceIndex], out var path);
                if (!_source.Files.Exists(path))
                    path = from.Textures[sourceIndex].Path;
                if (!_source.Files.Exists(path))
                    continue;

                var ownPath = CopyToOwnPath(path);
                to.Textures[targetIndex].Path = ownPath;
                to.Textures[targetIndex].DX11 = false;
                isChanged = true;
            }

            if (!isChanged)
                throw new InvalidDataException("The textures of the skin are missing.");

            _files[target] = _newFiles.Add(to.Write(), _to.Files.GetValueOrDefault(target));
            _swaps.Remove(target);

            static int? Find(MtrlFile material, uint id)
            {
                foreach (var sampler in material.ShaderPackage.Samplers)
                    if (sampler.SamplerId == id && sampler.TextureIndex < material.Textures.Length)
                        return sampler.TextureIndex;
                return null;
            }
        }

        /// <summary> Other materials of the character can use the same path for something else. </summary>
        private string CopyToOwnPath(string path)
        {
            if (!_from.Files.ContainsKey(path) && !_from.Swaps.ContainsKey(path) && !_files.ContainsKey(path) && !_swaps.ContainsKey(path))
                return path;

            var ownPath = LookTextures.GetPrivatePath(_from, path);
            if (_from.Files.TryGetValue(path, out var hash))
                _files[ownPath] = hash;
            else
                _swaps[ownPath] = _from.Swaps.GetValueOrDefault(path, path);
            return ownPath;
        }

        /// <summary> Pictures that the game loads by itself, without a material. </summary>
        private void CopyTexture(string path)
            => CopyFile(path, path);

        private void CopyFile(string source, string target)
        {
            _files.Remove(target);
            _swaps.Remove(target);
            if (_from.Files.TryGetValue(source, out var hash))
                _files[target] = hash;
            else if (_from.Swaps.GetValueOrDefault(source, source) is var original
                     && !string.Equals(original, target, StringComparison.OrdinalIgnoreCase))
                _swaps[target] = original;
        }

        private void CopyFeatureColor()
        {
            CopyOptions([CustomizeIndex.TattooColor]);
            CopyColors(["FeatureColor"]);
        }

        private void CopyOptions(IEnumerable<CustomizeIndex> options)
            => Copy("Customize", options.Select(option => option.ToString()));

        private void CopyColors(IEnumerable<string> names)
            => Copy("Parameters", names);

        private void Copy(string section, IEnumerable<string> keys)
        {
            if (_design[section] is not JObject target)
                _design[section] = target = [];
            foreach (var key in keys)
            {
                target.Remove(key);
                if (_from.Design[section]?[key] is { } value)
                    target[key] = value.DeepClone();
            }
        }
    }

    [GeneratedRegex(@"^chara/common/texture/eye/|/obj/face/.*_iri_", RegexOptions.IgnoreCase)]
    private static partial Regex EyePathRegex();

    [GeneratedRegex(@"^chara/common/texture/decal_face/|/obj/face/.*_fac(_a\.mtrl|(_a)?_(base|d)\.tex)$", RegexOptions.IgnoreCase)]
    private static partial Regex MakeupPathRegex();

    [GeneratedRegex(@"_(base|d)\.tex$(?<!/obj/(face|hair|tail|zear)/.*)(?<!^chara/(equipment|accessory|weapon|monster|demihuman|common)/.*)", RegexOptions.IgnoreCase)]
    private static partial Regex TattooPathRegex();
}
