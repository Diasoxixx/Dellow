using Dellow.Services.ModelViewer;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Penumbra.GameData.Enums;

namespace Dellow.Services.GameView;

/// <summary> Everything of a look that is put on the character of the game view. </summary>
/// <param name="GlamourerState"> The whole Glamourer look, with the hidden parts taken off. </param>
/// <param name="Files"> What each path of the game is replaced with: a file on the disk or another path of the game. </param>
/// <param name="CustomizePlusProfile"> As Customize+ takes it, or null without one. </param>
internal sealed record GameViewLook(string GlamourerState, IReadOnlyDictionary<string, string> Files, string Manipulations,
    string? CustomizePlusProfile, byte Race, byte Gender)
{
    /// <summary> The same look as far as the game knows it, without the exact colors of Glamourer. </summary>
    public CharaViewModelData ModelData { get; init; }

    /// <summary> The size of the whole body in the Customize+ profile, or null if it is not changed. </summary>
    public Vector3? RootScale { get; init; }

    /// <summary> What this cannot show the way it was asked for. </summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
}

/// <summary>
/// Puts looks on the character of the game view with Penumbra, Glamourer and Customize+. Only for the main thread.
/// </summary>
/// <remarks>
/// The other plugins remember what belongs to a character by its place in the object table. The places for the last cards of
/// the game are nobody else, so nothing that is set for them can reach the player. The character has to be made twice:
/// it must exist before anything can be set for it, and what was set is only used for characters that are made after that.
/// Penumbra does not redraw the characters in windows, so the scene has to do it.
/// </remarks>
internal sealed partial class GameViewDresser(IIpcManager ipcManager) : IDisposable
{
    private enum Step
    {
        Nothing,

        /// <summary> Waiting for a character without mods. </summary>
        Preparing,

        /// <summary> Waiting for the same one with everything. </summary>
        Dressing,
        Dressed,
        Failed
    }

    private const long Timeout = 15_000;
    // A new character does not know in its first moments that it still has to load something.
    private const int SettlingFrames = 3;
    // Customize+ changes the bones right before the game draws, so the first picture after that is the first with the shape.
    private const int BodyShapeFrames = 2;

    private Step _step;
    private GameViewLook? _look;
    private long _deadline;
    private int _frames;
    private int _bodyShapeFrame;
    private bool _hasBodyShape;
    private readonly List<string> _problems = [];

    private Guid? _collection;
    private Guid? _customizePlusProfile;
    private Action? _removeGlamourerState;

    /// <summary> Why the look is not complete, or null. </summary>
    public string? Problem
        => _problems.Count == 0 ? null : string.Join('\n', _problems);

    /// <summary> Whether the look is on the character and all of its files are loaded. </summary>
    public bool IsDressed
        => _step == Step.Dressed;

    /// <summary> Whether the look could not be put on at all. The problem says why. </summary>
    public bool HasFailed
        => _step == Step.Failed;

    /// <summary> Starts to put on a look. Returns false and sets the problem if that is not possible. </summary>
    public bool Dress(GameViewScene scene, GameViewLook look)
    {
        Undress(scene);
        if (!ipcManager.GetPluginStatus().GetValueOrDefault("Penumbra"))
            return Fail("The game view needs Penumbra to show mods.");

        _problems.AddRange(look.Problems);
        _look = look;
        // Any character of the same race is enough to set everything for its place.
        if (!scene.HasCharacter)
            return Fail(scene.Problem ?? "The game could not make the character.");

        Wait(Step.Preparing);
        return true;
    }

    /// <summary>
    /// Changes what is hidden while the character stays as it is. Returns false if it has to be made again for the look.
    /// </summary>
    public bool Change(GameViewScene scene, GameViewLook look)
    {
        if (_step != Step.Dressed || _look is not { } old || _removeGlamourerState == null
            || (old.Race, old.Gender, old.Manipulations, old.CustomizePlusProfile) !=
            (look.Race, look.Gender, look.Manipulations, look.CustomizePlusProfile)
            || old.Files.Count != look.Files.Count
            || old.Files.Any(file => look.Files.GetValueOrDefault(file.Key) != file.Value)
            || scene.GetActor() is not { } actor || !IsOwnPlace(actor.ObjectIndex))
            return false;

        if (ipcManager.ApplyTemporaryGlamourerState(look.GlamourerState, actor) is not { } remove)
            return false;

        _removeGlamourerState = remove;
        foreach (var problem in old.Problems)
            _problems.Remove(problem);
        foreach (var problem in look.Problems)
            AddProblem(problem);
        _look = look;
        return true;
    }

    /// <summary> Has to be called in every frame of the game while the picture is shown. </summary>
    public void Update(GameViewScene scene)
    {
        if (_look is not { } look || _step is Step.Nothing or Step.Failed)
            return;

        ++_frames;
        var isLoaded = _frames > SettlingFrames && IsLoaded(scene, look);
        switch (_step)
        {
            case Step.Preparing when isLoaded:
                PutOn(scene, look);
                break;
            case Step.Preparing when IsTooLate:
                Abandon("The game did not make the character.");
                break;
            case Step.Dressing when isLoaded:
                if (!_hasBodyShape)
                    PutOnBodyShape(scene, look);
                else if (_frames > _bodyShapeFrame + BodyShapeFrames)
                    Finish(scene);
                break;
            case Step.Dressing when IsTooLate:
                if (scene.HasCharacter)
                {
                    if (!_hasBodyShape)
                        PutOnBodyShape(scene, look);
                    AddProblem("Some of the look is still loading.");
                    Finish(scene);
                }
                else
                {
                    Abandon("The game did not make the character with its mods.");
                }

                break;
            // Everything stays set, so it is on the next character as well.
            case Step.Dressed when !scene.HasCharacter:
                Wait(Step.Dressing);
                break;
        }

        if (_step == Step.Dressed)
            KeepRootScale(scene, look);
    }

    /// <summary> Gives everything back to the other plugins. Has to be called before the scene is stopped. </summary>
    public void Undress(GameViewScene scene)
        => Release();

    /// <summary> Also gives everything back if the character is already gone. </summary>
    public void Dispose()
    {
        Release();
        DeleteTemporaryFiles();
    }

    private bool IsTooLate
        => Environment.TickCount64 > _deadline;

    private void Wait(Step step)
    {
        _step = step;
        _frames = 0;
        _hasBodyShape = false;
        _deadline = Environment.TickCount64 + Timeout;
    }

    private void PutOn(GameViewScene scene, GameViewLook look)
    {
        try
        {
            if (scene.GetActor() is not { } actor || !IsOwnPlace(actor.ObjectIndex) || scene.ObjectIndex != actor.ObjectIndex)
            {
                LogActor(scene);
                Abandon("The character is not where it should be.");
                return;
            }

            // Also without any mods, since the ones of the user would be on the character otherwise.
            if (!ipcManager.PenumbraSetTempMods(actor, actor.ObjectIndex, new Dictionary<string, string>(look.Files),
                    look.Manipulations, out var collection))
            {
                Abandon("Penumbra did not accept the mods of the look.");
                return;
            }

            _collection = collection;
            _removeGlamourerState = ipcManager.ApplyTemporaryGlamourerState(look.GlamourerState, actor);
            if (_removeGlamourerState == null)
                AddProblem("The exact colors of the look need Glamourer.");

            if (scene.Restart(look.ModelData))
                Wait(Step.Dressing);
            else
                Abandon(scene.Problem ?? "The game could not make the character with its mods.");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[GameView] The look could not be put on: {ex}");
            Abandon($"The look could not be put on: {ex.Message}");
        }
    }

    /// <summary>
    /// Customize+ forgets what was set for a character in a window as soon as that character is gone, so unlike the rest, this
    /// can only be put on once the last character is there.
    /// </summary>
    private void PutOnBodyShape(GameViewScene scene, GameViewLook look)
    {
        _hasBodyShape = true;
        _bodyShapeFrame = _frames;
        _customizePlusProfile = null;
        if (look.CustomizePlusProfile is not { } profile)
            return;

        try
        {
            if (scene.GetActor() is { } actor && IsOwnPlace(actor.ObjectIndex) && ipcManager.IsCustomizePlusAvailable())
                _customizePlusProfile = ipcManager.SetCustomizePlusScale(actor.Address, profile);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[GameView] The body shape could not be put on: {ex}");
        }

        if (_customizePlusProfile == null)
            AddProblem("The body shape of the look needs Customize+.");
    }

    /// <summary> Customize+ does everything but the size of the whole body for characters in windows. </summary>
    private unsafe void KeepRootScale(GameViewScene scene, GameViewLook look)
    {
        if (_customizePlusProfile == null || look.RootScale is not { } scale)
            return;

        var character = scene.GetCharacter();
        if (character != null && character->GameObject.DrawObject != null)
            character->GameObject.DrawObject->Object.Scale = scale;
    }

    private void Finish(GameViewScene scene)
    {
        // While a window of the game shows a group or a card match, Penumbra uses these places for its members.
        if (scene.ObjectIndex is { } index && ipcManager.PenumbraGetCollectionId(index) != _collection)
            AddProblem("Another window of the game uses this character, so it may have the wrong mods.");
        _step = Step.Dressed;
    }

    /// <summary> The places that only cards and groups use. The ones before them stand for the player. </summary>
    private static bool IsOwnPlace(int index)
        => index is >= (int)ScreenActor.Card6 and <= (int)ScreenActor.Card8;

    private static unsafe bool IsLoaded(GameViewScene scene, GameViewLook look)
    {
        // Its models can only be asked for once the game has put it into the picture.
        var character = scene.IsReady ? scene.GetCharacter() : null;
        if (character == null || character->DrawData.CustomizeData.Race != look.ModelData.CustomizeData.Race
                              || character->DrawData.CustomizeData.Sex != look.ModelData.CustomizeData.Sex)
            return false;

        var drawObject = (CharacterBase*)character->GameObject.DrawObject;
        return drawObject != null && drawObject->HasModelInSlotLoaded == 0 && drawObject->HasModelFilesInSlotLoaded == 0;
    }

    /// <summary> What kind of character it is decides whether other plugins accept it. </summary>
    private static unsafe void LogActor(GameViewScene scene)
    {
        var character = scene.GetCharacter();
        var actor = scene.ObjectIndex is { } index ? Svc.Objects[index] : null;
        PluginLog.Warning(character == null
            ? "[GameView] There is no character."
            : $"[GameView] The character has the kind {character->ObjectKind} and index {character->ObjectIndex}, and was found as {actor?.GetType().Name ?? "nothing"}.");
    }

    private void AddProblem(string problem)
    {
        if (!_problems.Contains(problem))
            _problems.Add(problem);
    }

    private bool Fail(string problem)
    {
        AddProblem(problem);
        _look = null;
        _step = Step.Failed;
        return false;
    }

    private void Abandon(string problem)
    {
        Release();
        Fail(problem);
    }

    /// <summary> Each of them is given back, even if another one fails. </summary>
    private void Release()
    {
        _step = Step.Nothing;
        _look = null;
        _problems.Clear();

        var (remove, profile, collection) = (_removeGlamourerState, _customizePlusProfile, _collection);
        (_removeGlamourerState, _customizePlusProfile, _collection) = (null, null, null);
        if (remove != null)
            Try("Glamourer", remove);
        if (profile is { } profileId)
            Try("Customize+", () => ipcManager.RevertCustomizePlusScale(profileId));
        if (collection is { } collectionId)
            Try("Penumbra", () => ipcManager.PenumbraRemoveTemporaryCollection(collectionId));

        static void Try(string name, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[GameView] {name} could not take back the look: {ex}");
            }
        }
    }
}
