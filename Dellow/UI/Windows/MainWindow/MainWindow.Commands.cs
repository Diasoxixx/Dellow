using Dellow.Services.SnapshotManager;
using Dellow.Services.World;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.UI.Windows;

/// <summary> What can be done from the chat or a macro, without the window. </summary>
public partial class MainWindow
{
    public const string CommandHelp = "wear <name of a look>\noutfit <name of a look>\ncharacter <name of a look>\n"
                                      + "random (one of your favorites, or any look if there are none)\n"
                                      + "random <words> (one of the looks that the search of the album finds)\n"
                                      + "next, previous (goes through your favorites, or all looks if there are none)\n"
                                      + "next <words>, previous <words> (goes through the looks that the search finds, such as next #raid)\n"
                                      + "mix <name of an outfit that you keep on the Mix page>, mix (a random one of them)\n"
                                      + "scene <name of a scene>\n"
                                      + "weather <name of a weather>, weather random, weather off\n"
                                      + "time <time of day, such as 18:30>, time off\n"
                                      + "targets (opens the list of who targeted you)\n"
                                      + "emotes (opens the list of the emotes that others used on you)\n"
                                      + "reply (uses the newest of these emotes on the one who used it on you)\n"
                                      + "visibility (opens the window for hiding and highlighting other players)\n"
                                      + "crowd, crowd on, crowd off (hides other players)\n"
                                      + "glow, glow on, glow off (an effect around people who target you)\n"
                                      + "auto, auto on, auto off (looks for jobs and places)\n"
                                      + "back (what was worn before)\nkeep (adds what you only tried on to your album)\noff (everyone's own look)\nsave (your look)";

    private const int ListedLookCount = 5;

    /// <summary> Returns false if there is no such command. Only for the main thread. </summary>
    public bool RunCommand(string text)
    {
        var parts = text.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Names with several words can be written with quotes, like in other commands of the game.
        var name = parts.Length > 1 ? parts[1].Trim('"').Trim() : string.Empty;
        switch (parts[0].ToLowerInvariant())
        {
            case "wear":
                WearByCommand(name, SnapshotLoadComponents.All, SnapshotLookPart.All);
                return true;
            case "outfit":
                WearByCommand(name, SnapshotLoadComponents.Files | SnapshotLoadComponents.Glamourer, SnapshotLookPart.Outfit);
                return true;
            case "character":
                WearByCommand(name, SnapshotLoadComponents.All, SnapshotLookPart.Character);
                return true;
            case "random":
                WearRandomLook(name);
                return true;
            case "next":
            case "previous":
                WearNeighbor(parts[0].Equals("next", StringComparison.OrdinalIgnoreCase), name);
                return true;
            case "mix":
                _dellow.ModelViewerWindow.PutOnKeptOutfit(name);
                return true;
            case "scene":
                _dellow.SceneWindow.LoadSceneByName(name);
                return true;
            case "weather":
                SetWeatherByCommand(name);
                return true;
            case "time":
                SetTimeByCommand(name);
                return true;
            case "crowd":
                HideCrowdByCommand(name);
                return true;
            case "glow":
                SetGlowByCommand(name);
                return true;
            case "auto":
                SetJobLooksByCommand(name);
                return true;
            case "back":
                if (GetCommandActor() is { } actor)
                {
                    if (GetWayBack(actor, actor.ObjectIndex) is { } wayBack)
                        wayBack.Run();
                    else
                        Notify.Info($"There is no look that {GetActorDisplayName(actor)} can go back to.");
                }

                return true;
            case "keep":
                if (GetCommandActor() is { } wearer)
                {
                    if (GetWayToKeep(wearer) is { } wayToKeep)
                        wayToKeep.Run();
                    else
                        Notify.Info($"{GetActorDisplayName(wearer)} wears nothing that is missing in your album.");
                }

                return true;
            case "off":
                _activeSnapshotManager.RevertAllSnapshots();
                return true;
            case "save":
                SaveOwnLook();
                return true;
            default:
                return false;
        }
    }

    private void SetWeatherByCommand(string name)
    {
        var world = _dellow.WorldWeather;
        if (world.Problem is { } problem)
            Notify.Error(problem);
        else if (name.Length == 0)
            Notify.Error("Write the name of a weather behind the command, or \"random\" or \"off\".");
        else if (name.Equals("off", StringComparison.OrdinalIgnoreCase))
            world.SetWeather(null);
        else if (name.Equals("random", StringComparison.OrdinalIgnoreCase))
            world.SetRandomWeather();
        else if (world.Find(name) is { } kind)
            world.SetWeather(kind.Id);
        else
            Notify.Error($"No weather is called '{name}'.");
    }

    private void HideCrowdByCommand(string text)
    {
        bool? isOn = text.ToLowerInvariant() switch
        {
            "" => !_dellow.Configuration.HidesCrowd,
            "on" => true,
            "off" => false,
            _ => null
        };
        if (isOn is not { } value)
        {
            Notify.Error("Write 'crowd on', 'crowd off', or only 'crowd' to change it.");
            return;
        }

        _dellow.CrowdHider.SetOn(value);
        Notify.Info(value ? "Other players are hidden, apart from those you chose to keep." : "You see everyone again.");
    }

    private void SetGlowByCommand(string text)
    {
        var settings = _dellow.Configuration.TargeterGlow;
        bool? isOn = text.ToLowerInvariant() switch
        {
            "" => !settings.IsOn,
            "on" => true,
            "off" => false,
            _ => null
        };
        if (isOn is not { } value)
        {
            Notify.Error("Write 'glow on', 'glow off', or only 'glow' to change it.");
            return;
        }

        settings.IsOn = value;
        _dellow.Configuration.Save();
        Notify.Info(value ? "People who target you get an effect around them." : "People who target you have no effect around them anymore.");
    }

    private void SetTimeByCommand(string text)
    {
        var world = _dellow.WorldWeather;
        if (world.Problem is { } problem)
            Notify.Error(problem);
        else if (text.Equals("off", StringComparison.OrdinalIgnoreCase))
            world.SetTime(null);
        else if (WorldTime.Parse(text) is { } minute)
            world.SetTime(world.Time.WithMinute(minute));
        else
            Notify.Error("Write a time of day behind the command, such as 18:30, or \"off\".");
    }

    private void WearByCommand(string name, SnapshotLoadComponents components, SnapshotLookPart part)
    {
        if (name.Length == 0)
        {
            Notify.Error("Write the name of the look behind the command.");
            return;
        }

        var found = LookNames.Find(Array.ConvertAll(_snapshotList, item => item.Value.Name), name);
        if (found.Count == 1)
            Wear(found[0], components, part);
        else
            Notify.Error(found.Count == 0
                ? $"No look is called '{name}'."
                : $"Several looks fit to '{name}':\n{string.Join('\n', found.Take(ListedLookCount))}"
                  + (found.Count > ListedLookCount ? $"\nand {found.Count - ListedLookCount} more" : string.Empty));
    }

    /// <param name="search"> Words to choose the looks by, or nothing for the favorites. </param>
    private void WearRandomLook(string search)
    {
        if (GetCommandActor() is not { } actor)
            return;

        var known = Array.ConvertAll(_snapshotList, item => item.Value);
        if (search.Length > 0)
        {
            known = SearchByCommand(search);
            if (known.Length == 0)
                return;
        }

        var usesFavorites = false;
        if (search.Length == 0 && Array.FindAll(known, look => IsFavorite(look.Name)) is { Length: > 0 } favorites)
            (known, usesFavorites) = (favorites, true);
        // Not the one that is worn already, as nothing would seem to happen.
        var worn = _activeSnapshotManager.GetSnapshotForCharacter(actor)?.GlamourerSnapshotPath;
        var looks = Array.FindAll(known, look => !string.Equals(look.FullName, worn, StringComparison.OrdinalIgnoreCase));
        if (looks.Length == 0)
            Notify.Info(search.Length > 0 ? $"No other look fits to '{search}'."
                : usesFavorites ? "There is no other look among your favorites."
                : "There is no other look in your album.");
        else
            Wear(LookWearTimes.PickRandom(looks, Random.Shared).Name, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    /// <summary> Says what is wrong if it finds nothing. </summary>
    private Snapshot[] SearchByCommand(string search)
    {
        ReadAlbumForSearch();
        var found = Array.FindAll(Array.ConvertAll(_snapshotList, item => item.Value),
            look => AlbumSearch.IsMatch(search, look.FullName, $"{look.Name} {look.Note}"));
        if (found.Length > 0)
            return found;

        if (AlbumSearch.IsReading)
            Notify.Info("Dellow is still reading what your looks wear. Try it again in a moment.");
        else
            Notify.Error($"No look fits to '{search}'.");
        return found;
    }

    /// <summary> Goes through the looks in the order of the album. </summary>
    /// <param name="search"> Words to choose the looks by, or nothing for the favorites. </param>
    private void WearNeighbor(bool isForward, string search)
    {
        if (GetCommandActor() is not { } actor)
            return;

        var looks = search.Length > 0 ? SearchByCommand(search) : Array.ConvertAll(_snapshotList, item => item.Value);
        if (search.Length > 0 && looks.Length == 0)
            return;

        if (search.Length == 0 && Array.FindAll(looks, look => IsFavorite(look.Name)) is { Length: > 0 } favorites)
            looks = favorites;
        var worn = _activeSnapshotManager.GetSnapshotForCharacter(actor)?.GlamourerSnapshotPath;
        if (LookNames.GetNeighbor(Array.ConvertAll(looks, look => look.Name), worn == null ? null : Path.GetFileName(worn), isForward) is { } name)
            Wear(name, SnapshotLoadComponents.All, SnapshotLookPart.All);
        else
            Notify.Info("There is no other look to go to.");
    }

    private void Wear(string name, SnapshotLoadComponents components, SnapshotLookPart part)
    {
        if (GetCommandActor() is { } actor && Array.Find(_snapshotList, item => item.Value.Name == name) is { } look)
            LoadSnapshotOnto(actor, actor.ObjectIndex, look.Value.FullName, null, components, part);
    }

    /// <summary> Who puts on an outfit that is not saved, for a button. Null if that is not possible now. </summary>
    internal string? GetWearerName()
    {
        if (!PluginUtil.IsInGpose())
            return CanWearOutsideGpose && Player.Object != null ? "your character" : null;

        return TryGetSelectedActor(out var selected) && selected.ObjectIndex >= ObjectIndex.GPosePlayer.Index ? GetActorDisplayName(selected) : "your character";
    }

    /// <summary> Says what is wrong if nothing can be put on now. </summary>
    internal bool CanWearNow()
        => GetCommandActor() != null;

    /// <param name="path"> A look that is not in the album. </param>
    internal void WearUnsavedLook(string path)
        => WearUnsavedLook(path, SnapshotLoadComponents.All, SnapshotLookPart.All);

    private void WearUnsavedLook(string path, SnapshotLoadComponents components, SnapshotLookPart part)
    {
        if (GetCommandActor() is { } actor)
            LoadSnapshotOnto(actor, actor.ObjectIndex, path, null, components, part);
    }

    /// <summary> The one that is chosen in the window in GPose, or the own character. Says what is wrong if it returns null. </summary>
    private ICharacter? GetCommandActor()
    {
        var isInGpose = PluginUtil.IsInGpose();
        if (_isSnapshotLoadInProgress)
            Notify.Warning("Another look is being loaded.");
        else if (!isInGpose && !CanWearOutsideGpose)
            Notify.Error("Enter GPose to wear looks. Settings has an option to allow it on your character outside of GPose.");
        else if (isInGpose && TryGetSelectedActor(out var selected) && selected.ObjectIndex >= ObjectIndex.GPosePlayer.Index)
            return selected;
        else if ((isInGpose ? Svc.Objects[ObjectIndex.GPosePlayer.Index] : Player.Object) is ICharacter own && own.IsValid())
            return own;
        else
            Notify.Error("Your character is not there.");
        return null;
    }

    private void SaveOwnLook()
    {
        if (PluginUtil.IsInGpose())
            Notify.Error("Looks cannot be saved in GPose.");
        else if (_snapshotSaveTask != null)
            Notify.Warning("A look is already being saved.");
        else if (Player.Object is ICharacter own && own.IsValid() && _dellow.Configuration.HasLookFolder)
            SaveLookOf(own);
        else
            Notify.Error("Your character or the folder of your looks is not there.");
    }
}
