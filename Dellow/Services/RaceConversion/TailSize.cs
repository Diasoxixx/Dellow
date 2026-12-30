using Dellow.Services.ModelViewer;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Keeps tails as large as they are in the look. The game makes the tails of each clan longer or shorter in its own way, and
/// Customize+ can change them on top of that. Neither is a part of the model.
/// </summary>
internal static class TailSize
{
    // Anything else would come from damaged files.
    private const float SmallestRatio = 0.3f;
    private const float LargestRatio = 3f;

    /// <summary> How the game shows a tail. </summary>
    /// <param name="Changes"> The settings of mods, which can change it. </param>
    /// <param name="Length"> The length from the character creation. </param>
    public readonly record struct Owner(MetaDictionary Changes, SubRace Clan, bool Female, byte Length)
    {
        public float GetScale(GameRaceData game)
            => BodyShape.GetTailScale(game, Changes, Clan, Female, Length);
    }

    /// <summary> Makes a tail that fits the new race look as large as it did before. </summary>
    /// <param name="to"> Who the tail is for now. </param>
    /// <returns> How much its size was changed. </returns>
    public static float KeepRaceSize(GameRaceData game, MdlFile model, GenderRace to, Owner source, Owner target)
    {
        var ratio = source.GetScale(game) / target.GetScale(game);
        if (!float.IsFinite(ratio) || ratio is < SmallestRatio or > LargestRatio || TailFitter.GetFrame(to, 0) is not { } frame)
            return 1f;

        if (MathF.Abs(ratio - 1f) < 0.001f)
            return 1f;

        // The game does this from the same place.
        var start = frame.Translation;
        var matrix = new TransformMatrix(Vector3.UnitX * ratio, Vector3.UnitY * ratio, Vector3.UnitZ * ratio, start * (1f - ratio));
        RacialModelDeformer.Transform(model, matrix, model.Bones.Where(TailFitter.IsTailBone).ToHashSet());
        return ratio;
    }

    /// <summary> Whether a Customize+ profile changes tails. </summary>
    public static bool ChangesTail(string profile)
        => BodyShape.ReadCustomizePlus(profile).Any(item => TailFitter.IsTailBone(item.Bone));

    /// <summary> Puts what a Customize+ profile does to the tail and the ears into the model. </summary>
    /// <param name="race"> Who the model is for. </param>
    /// <param name="withTail"> Whether to change the tail, or only the ears. </param>
    public static void ApplyCustomizePlus(MdlFile model, GenderRace race, string profile, bool withTail = true)
    {
        var changes = BodyShape.ReadCustomizePlus(profile).GroupBy(item => item.Bone).ToDictionary(group => group.Key, group => group.Last().Change);
        var matrices = new Dictionary<string, TransformMatrix>(StringComparer.Ordinal);
        var above = TransformMatrix.Identity;
        for (var i = 0; withTail && i < TailFitter.BoneCount && TailFitter.GetFrame(race, i) is { } frame; ++i)
        {
            var bone = TailFitter.GetBone(i);
            if (!changes.TryGetValue(bone, out var change))
            {
                matrices[bone] = above;
                continue;
            }

            matrices[bone] = above * Move(frame, TransformMatrix.Compose(change.Scale, change.Rotation, change.Translation));
            // The rest of the tail only follows in the ways that the profile asks for.
            above *= Move(frame, TransformMatrix.Compose(change.ScalesChildren ? change.ChildScale : Vector3.One,
                change.TurnsChildren ? change.Rotation : Quaternion.Identity, change.MovesChildren ? change.Translation : Vector3.Zero));
        }

        foreach (var bone in new[] { TailEars.EarBone + "_l", TailEars.EarBone + "_r" })
            if (changes.TryGetValue(bone, out var change) && model.Bones.Contains(bone) && TailEars.GetFrame(model, bone) is { } frame)
                matrices[bone] = Move(frame, TransformMatrix.Compose(change.Scale, change.Rotation, change.Translation));

        if (matrices.Values.Any(matrix => matrix != TransformMatrix.Identity))
            RacialModelDeformer.Transform(model, matrices);
    }

    /// <summary> Does something in the directions of a bone. </summary>
    private static TransformMatrix Move(TransformMatrix frame, TransformMatrix change)
        => frame * change * frame.Invert();
}
