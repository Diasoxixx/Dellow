using Dellow.Services;

namespace Dellow.UI;

/// <summary> Asks where to save an exported mod, or puts it straight into Penumbra or into the folder for mods if the user wants that. </summary>
internal sealed class ModExport(Dellow dellow)
{
    private const string DirectTooltip = "Adds the mod to your mods in Penumbra right away, instead of asking where to save a file.\n"
                                         + "This counts for every mod (.pmp) that Dellow exports. What is in Penumbra already is never replaced.";

    private const string FolderText = "Save to Folder";

    private string? _lastFolder;

    /// <summary> Whether exported mods go into Penumbra at the moment. </summary>
    public bool IsDirect
        => dellow.Configuration.ExportsIntoPenumbra && dellow.IpcManager.PenumbraIsLoaded();

    /// <summary> The checkbox for it. </summary>
    public void DrawOption(string text = "Straight into Penumbra")
    {
        var isLoaded = dellow.IpcManager.PenumbraIsLoaded();
        using (ImRaii.Disabled(!isLoaded))
        {
            // Also for as long as Penumbra is off, since files are saved then.
            var isDirect = dellow.Configuration.ExportsIntoPenumbra && isLoaded;
            if (ImGui.Checkbox(text, ref isDirect))
            {
                dellow.Configuration.ExportsIntoPenumbra = isDirect;
                dellow.Configuration.Save();
            }
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, isLoaded ? DirectTooltip : "Penumbra is not running, so mods are saved as files.");
    }

    /// <summary> A box for the name of the mod, which is also the name of the file. </summary>
    /// <param name="usual"> The name if nothing is typed. </param>
    public void DrawName(ref string name, string usual, float width)
    {
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##ModName", usual, ref name, ModTarget.MaximumNameLength);
        Im.Tooltip.OnHover("What the mod is called in Penumbra, and its file if you save one.");
    }

    /// <summary> The typed name, or else the usual one. </summary>
    public static string GetName(string typed, string usual)
        => !string.IsNullOrWhiteSpace(typed) ? typed.Trim() : usual;

    /// <summary> The button that saves a mod in the folder for mods without asking, and a small one that changes the folder. </summary>
    /// <param name="tooltip"> What the mod has. </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    /// <param name="height"> As high as other controls where it is 0. </param>
    /// <param name="onFolderClosed"> Is called when the window for the folder closes. That window also closes the popup that the button is in. </param>
    /// <returns> Whether to export now, with <see cref="Choose"/>. </returns>
    public bool DrawFolderButton(string tooltip, string? problem, float height = 0f, Action? onFolderClosed = null)
    {
        var folder = dellow.Configuration.ModFolder;
        var isClicked = AlbumUi.Button($"{FolderText}##ModFolder", FontAwesomeIcon.Save,
            problem ?? $"{tooltip}\n" + (folder.Length == 0 ? "You choose the folder once, and it is used from then on." : $"It is saved in {folder}")
            + "\nFiles that are there already are never replaced.", new Vector2(0f, height), disabled: problem != null);

        ImGui.SameLine();
        if (AlbumUi.Button("##ChangeModFolder", FontAwesomeIcon.FolderOpen,
                folder.Length == 0 ? $"Choose the folder for \"{FolderText}\"" : $"Change the folder for \"{FolderText}\"\nNow: {folder}",
                new Vector2(height > 0f ? height : ImGui.GetFrameHeight())))
            AskForFolder(_ => onFolderClosed?.Invoke());
        return isClicked;
    }

    /// <summary> The checkbox, the box for the name, and the buttons for both places. </summary>
    /// <param name="tooltip"> What the mod has. </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    /// <param name="onFolderClosed"> See <see cref="DrawFolderButton"/>. </param>
    /// <returns> Null if nothing was clicked, or whether the mod goes into the folder for mods. </returns>
    public bool? DrawAll(ref string name, string usual, float width, string tooltip, string? problem, Action onFolderClosed)
    {
        DrawOption();
        DrawName(ref name, usual, width);
        var isWanted = AlbumUi.Button(IsDirect ? "Add to Penumbra###SaveMod" : "Save as a mod (.pmp)...###SaveMod", FontAwesomeIcon.FileExport,
            problem ?? tooltip, disabled: problem != null);
        ImGui.SameLine();
        return DrawFolderButton(tooltip, problem, onFolderClosed: onFolderClosed) ? true : isWanted ? false : null;
    }

    /// <summary> How much room <see cref="DrawFolderButton"/> takes. </summary>
    public static float GetFolderButtonWidth(float height)
        => AlbumUi.GetButtonWidth(FolderText, FontAwesomeIcon.Save) + ImGui.GetStyle().ItemSpacing.X + height;

    /// <param name="onClosed"> Is called on the main thread, with whether a folder was chosen. </param>
    private void AskForFolder(Action<bool> onClosed, string title = "Where do you want to save mods?")
        => dellow.FileDialogManager.OpenFolderDialog(title, (isChosen, folder) =>
        {
            isChosen = isChosen && !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
            if (isChosen)
            {
                dellow.Configuration.ModFolder = folder;
                dellow.Configuration.Save();
            }

            onClosed(isChosen);
        }, dellow.Configuration.ModFolder is { Length: > 0 } current ? current : null);

    private void SaveToFolder(string name, Action<ModTarget> export, Action? onCancelled)
    {
        var folder = dellow.Configuration.ModFolder;
        // The disk can take a moment to answer.
        dellow.ExecuteBackgroundTask(() =>
        {
            var target = folder.Length > 0 && Directory.Exists(folder) ? ModTarget.ToFolder(folder, name) : null;
            dellow.QueueAction(() =>
            {
                if (target != null)
                    export(target);
                else
                    AskForFolder(isChosen =>
                    {
                        if (isChosen)
                            SaveToFolder(name, export, onCancelled);
                        else
                            onCancelled?.Invoke();
                    }, folder.Length > 0 ? "The folder for mods is gone. Where do you want to save them now?" : "Where do you want to save mods?");
            });
            return Task.CompletedTask;
        });
    }

    /// <param name="title"> What the window for a file is called. </param>
    /// <param name="name"> The name of the mod, without the end of a file. </param>
    /// <param name="export"> Is called on the main thread, and has to dispose what it gets. </param>
    /// <param name="folder"> Where the window for a file starts the first time. </param>
    /// <param name="toFolder"> Whether it goes into the folder for mods, see <see cref="DrawFolderButton"/>. </param>
    /// <param name="onCancelled"> Is called on the main thread if the user closes the window for the file or folder. </param>
    /// <param name="isDirect"> Whether the mod goes into Penumbra, or null for what the user chose for all mods. </param>
    public void Choose(string title, string name, Action<ModTarget> export, string? folder = null, bool toFolder = false, bool? isDirect = null,
        Action? onCancelled = null)
    {
        name = ModTarget.GetFileName(name, "Mod");
        if (toFolder)
        {
            SaveToFolder(name, export, onCancelled);
            return;
        }

        if (isDirect ?? IsDirect)
        {
            dellow.QueueAction(() => export(ModTarget.ToPenumbra(dellow.IpcManager, name, dellow.Configuration.ModFolder)));
            return;
        }

        dellow.FileDialogManager.SaveFileDialog(title, ModTarget.Extension, name + ModTarget.Extension, ModTarget.Extension, (isChosen, path) =>
        {
            if (!isChosen || string.IsNullOrEmpty(path))
            {
                onCancelled?.Invoke();
                return;
            }

            _lastFolder = Path.GetDirectoryName(path);
            export(ModTarget.ToFile(path));
        }, _lastFolder ?? folder);
    }
}
