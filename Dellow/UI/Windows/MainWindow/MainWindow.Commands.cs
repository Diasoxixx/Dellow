using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.UI.Windows;

/// <summary> What can be done from the chat or a macro, without the window. </summary>
public partial class MainWindow
{
    public const string CommandHelp = "wear <name of a look>\noutfit <name of a look>\ncharacter <name of a look>\n"
                                      + "random (one of your favorites, or any look if there are none)\n"
                                      + "back (what was worn before)\noff (everyone's own look)\nsave (your look)";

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
                WearRandomLook();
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

    private void WearRandomLook()
    {
        if (GetCommandActor() is not { } actor)
            return;

        // Not the one that is worn already, as nothing would seem to happen.
        var worn = _activeSnapshotManager.GetSnapshotForCharacter(actor)?.GlamourerSnapshotPath;
        var looks = _snapshotList.Select(item => item.Value)
            .Where(look => !string.Equals(look.FullName, worn, StringComparison.OrdinalIgnoreCase)).ToArray();
        var favorites = Array.FindAll(looks, look => IsFavorite(look.Name));
        if (favorites.Length > 0)
            looks = favorites;
        if (looks.Length == 0)
            Notify.Info("There is no other look in your album.");
        else
            Wear(looks[Random.Shared.Next(looks.Length)].Name, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    private void Wear(string name, SnapshotLoadComponents components, SnapshotLookPart part)
    {
        if (GetCommandActor() is { } actor && Array.Find(_snapshotList, item => item.Value.Name == name) is { } look)
            LoadSnapshotOnto(actor, actor.ObjectIndex, look.Value.FullName, null, components, part);
    }

    /// <summary> The one that is chosen in the window in GPose, or the own character. Says what is wrong if it returns null. </summary>
    private ICharacter? GetCommandActor()
    {
        var isInGpose = PluginUtil.IsInGpose();
        if (_isSnapshotLoadInProgress)
            Notify.Warning("Another look is being loaded.");
        else if (!isInGpose && !(_dellow.Configuration.DisableAutomaticRevert && _dellow.Configuration.AllowOutsideGpose))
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
        else if (Player.Object is ICharacter own && own.IsValid() && _dellow.Configuration.IsValid())
            SaveLookOf(own);
        else
            Notify.Error("Your character or the folder of your looks is not there.");
    }
}
