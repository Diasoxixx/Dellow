using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI;

/// <summary> The button that makes a mod of only the skin of a look, for the 3D viewer and the page for exports. </summary>
internal sealed class SkinExport(Dellow dellow)
{
    private const string PopupId = "Skin export##SkinExport";
    private const string Extension = ".pmp";
    private const SkinModParts AllParts = SkinModParts.Body | SkinModParts.Face;

    private static string? _lastFolder;
    private volatile bool _isExporting;

    /// <param name="name"> The name of the look. </param>
    /// <param name="available"> What of the skin can be exported. </param>
    /// <param name="prepare"> Is called right away, and gives the look once it is ready. </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    public void Draw(string name, SkinModParts available, Func<Func<Task<SnapshotMixer.Look>>> prepare, string? problem = null, Vector2 size = default)
    {
        using var id = ImRaii.PushId("SkinExport");
        problem = _isExporting ? "The skin is being exported..."
            : problem ?? (available == 0 ? "This look has no skin from mods, and no picture on its skin." : null);
        if (AlbumUi.Button("Export skin and tattoos...", FontAwesomeIcon.FileExport,
                problem ?? "Makes a mod for Penumbra with only the skin and the tattoos on it, without the gear and everything else.\nIn the game, a tattoo is a part of the skin texture, so the mod always has both.", size, disabled: problem != null))
            ImGui.OpenPopup(PopupId);

        using var popup = ImRaii.Popup(PopupId);
        if (!popup)
            return;

        if (DrawItem("Body skin with tattoos (.pmp)", "The skin of the whole body below the neck. It works with all gear for the same kind of body.",
                available.HasFlag(SkinModParts.Body) ? null : "The body has no skin from mods, and no picture."))
            Export(name, "body skin", SkinModParts.Body, prepare());
        if (DrawItem("Face with makeup and tattoos (.pmp)", "It is for characters with the same race and face.",
                available.HasFlag(SkinModParts.Face) ? null : "The face has no skin from mods, and no picture."))
            Export(name, "face", SkinModParts.Face, prepare());
        if (available == AllParts && DrawItem("Body and face (.pmp)", "Both in one mod."))
            Export(name, "skin", AllParts, prepare());
    }

    private static bool DrawItem(string text, string tooltip, string? problem = null)
    {
        bool isPicked;
        using (ImRaii.Disabled(problem != null))
            isPicked = ImGui.Selectable(text);
        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, problem ?? tooltip);
        return isPicked && problem == null;
    }

    private void Export(string name, string kind, SkinModParts parts, Func<Task<SnapshotMixer.Look>> getLook)
        => dellow.FileDialogManager.SaveFileDialog("Export Skin", Extension, PathSanitizer.SanitizeFileSystemName($"{name} - {kind}", "Skin") + Extension,
            Extension, (isChosen, path) =>
            {
                if (!isChosen || string.IsNullOrEmpty(path) || _isExporting)
                    return;

                _lastFolder = Path.GetDirectoryName(path);
                if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                    path += Extension;
                _isExporting = true;
                dellow.ExecuteTrackedTask("Exporting the skin", async _ =>
                {
                    try
                    {
                        var look = await getLook().ConfigureAwait(false);
                        var note = await Task.Run(() => new SkinModWriter(new LookFiles(GameRaceData.FromGame(), look)).Write(path, parts)).ConfigureAwait(false);
                        var message = $"Exported '{Path.GetFileName(path)}'.\nIf you have another skin mod, give this one a higher priority in Penumbra.";
                        if (note == null)
                            Notify.Success(message);
                        else
                            Notify.Warning($"{message}\n{note}");
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Error($"[Skin mod] The export failed: {ex}");
                        Notify.Error($"The skin could not be exported.\n{ex.Message}");
                    }
                    finally
                    {
                        _isExporting = false;
                    }
                });
            }, Directory.Exists(_lastFolder) ? _lastFolder : null);
}
