using Dellow.Common.Utilities;
using Dellow.Services;

namespace Dellow.UI;

/// <summary> Asks where to save an exported mod, or puts it straight into Penumbra if the user wants that. </summary>
internal sealed class ModExport(Dellow dellow)
{
    private const string DirectTooltip = "Adds the mod to your mods in Penumbra right away, instead of asking where to save a file.\n"
                                         + "This counts for every mod (.pmp) that Dellow exports. What is in Penumbra already is never replaced.";

    private const int MaximumNameLength = 100;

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

    /// <summary> A box for the name of the mod. There is none when a file is saved, because that window asks for the name. </summary>
    /// <param name="usual"> The name if nothing is typed. </param>
    public void DrawName(ref string name, string usual, float width)
    {
        if (!IsDirect)
            return;

        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##ModName", usual, ref name, MaximumNameLength);
        Im.Tooltip.OnHover("What the mod is called in Penumbra.");
    }

    /// <summary> The typed name if there is a box for it, or else the usual one. </summary>
    public string GetName(string typed, string usual)
        => IsDirect && !string.IsNullOrWhiteSpace(typed) ? typed.Trim() : usual;

    /// <param name="title"> What the window for a file is called. </param>
    /// <param name="name"> The name of the mod, without the end of a file. </param>
    /// <param name="export"> Is called on the main thread, and has to dispose what it gets. </param>
    /// <param name="folder"> Where the window for a file starts the first time. </param>
    public void Choose(string title, string name, Action<ModTarget> export, string? folder = null)
    {
        name = PathSanitizer.SanitizeFileSystemName(name, "Mod");
        if (IsDirect)
        {
            dellow.QueueAction(() => export(ModTarget.ToPenumbra(dellow.IpcManager, name)));
            return;
        }

        folder = Directory.Exists(_lastFolder) ? _lastFolder : Directory.Exists(folder) ? folder : null;
        dellow.FileDialogManager.SaveFileDialog(title, ModTarget.Extension, name + ModTarget.Extension, ModTarget.Extension, (isChosen, path) =>
        {
            if (!isChosen || string.IsNullOrEmpty(path))
                return;

            _lastFolder = Path.GetDirectoryName(path);
            export(ModTarget.ToFile(path));
        }, folder);
    }
}
