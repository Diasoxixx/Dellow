using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI;

/// <summary> The button that makes a mod of only the skin of a look, for the 3D viewer and the page for exports. </summary>
internal sealed class SkinExport(Dellow dellow)
{
    public const string ButtonText = "Export skin and tattoos...";

    private const string PopupId = "Skin export##SkinExport";
    private const SkinModParts AllParts = SkinModParts.Body | SkinModParts.Face;

    private readonly PopupReturn _return = new();
    private volatile bool _isExporting;
    private string _openKey = string.Empty;
    private SkinModParts _chosen;
    private string _modName = string.Empty;

    /// <param name="name"> The name of the look. </param>
    /// <param name="key"> Changes when another look is shown. </param>
    /// <param name="available"> What of the skin can be exported. </param>
    /// <param name="prepare"> Is called right away, and gives the look once it is ready. </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    public void Draw(string name, string key, SkinModParts available, Func<Func<Task<SnapshotMixer.Look>>> prepare, string? problem = null, Vector2 size = default)
    {
        using var id = ImRaii.PushId("SkinExport");
        problem = _isExporting ? "The skin is being exported..."
            : problem ?? (available == 0 ? "This look has no skin from mods, and no picture on its skin." : null);
        if (AlbumUi.Button(ButtonText, FontAwesomeIcon.FileExport,
                problem ?? "Makes a mod for Penumbra with only the skin and the tattoos on it, without the gear and everything else.\nIn the game, a tattoo is a part of the skin texture, so the mod always has both.", size, disabled: problem != null))
        {
            (_openKey, _chosen, _modName) = (key, AllParts, string.Empty);
            ImGui.OpenPopup(PopupId);
        }

        _return.Open(PopupId);
        using var popup = ImRaii.Popup(PopupId);
        if (!popup)
            return;

        if (_openKey != key)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        Im.Text("What the mod should have"u8);
        DrawPart(SkinModParts.Body, "Body skin with tattoos", "The skin of the whole body below the neck. It works with all gear for the same kind of body.",
            "The body has no skin from mods, and no picture.");
        DrawPart(SkinModParts.Face, "Face with makeup and tattoos", "It is for characters with the same race and face.",
            "The face has no skin from mods, and no picture.");
        ImGui.Separator();

        var parts = _chosen & available;
        var kind = parts switch { SkinModParts.Body => "body skin", SkinModParts.Face => "face", _ => "skin" };
        var usualName = $"{name} - {kind}";
        if (dellow.ModExport.DrawAll(ref _modName, usualName, 420f * ImGuiHelpers.GlobalScale, "A mod for Penumbra with only the chosen skin.",
                problem ?? (parts == 0 ? "Choose the body or the face first." : null), _return.Ask) is not { } toFolder)
            return;

        Export(ModExport.GetName(_modName, usualName), parts, prepare(), toFolder);
        ImGui.CloseCurrentPopup();
        return;

        void DrawPart(SkinModParts part, string text, string tooltip, string missing)
        {
            var isAvailable = available.HasFlag(part);
            using (ImRaii.Disabled(!isAvailable))
            {
                var isChosen = isAvailable && _chosen.HasFlag(part);
                if (ImGui.Checkbox(text, ref isChosen))
                    _chosen = isChosen ? _chosen | part : _chosen & ~part;
            }

            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, isAvailable ? tooltip : missing);
        }
    }

    private void Export(string name, SkinModParts parts, Func<Task<SnapshotMixer.Look>> getLook, bool toFolder)
        => dellow.ModExport.Choose("Export Skin", name, target =>
            {
                if (_isExporting)
                {
                    target.Dispose();
                    Notify.Warning("Another skin is still being exported. Try it again when that is done.");
                    return;
                }

                _isExporting = true;
                dellow.ExecuteTrackedTask("Exporting the skin", async _ =>
                {
                    using var file = target;
                    try
                    {
                        var look = await getLook().ConfigureAwait(false);
                        var note = await Task.Run(() => new SkinModWriter(new LookFiles(GameRaceData.FromGame(), look)).Write(target.Path, parts)).ConfigureAwait(false);
                        var message = $"{await target.CompleteAsync().ConfigureAwait(false)}\nIf you have another skin mod, give this one a higher priority in Penumbra.";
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
            }, toFolder: toFolder, onCancelled: _return.Ask);
}
