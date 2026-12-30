using Dalamud.Interface.Textures;
using Dellow.Common;
using Dellow.Services;
using Dellow.Services.LookCards;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Saves all looks that are chosen in the album as files. </summary>
public partial class MainWindow
{
    private const string ExportChosenPopupId = "ExportChosenLooks";
    private const int MaximumListedExportProblems = 6;

    private bool _isExportingLooks;
    private bool _isMakingSheet;

    private void DrawExportChosenPopup(Snapshot[] looks)
    {
        using var popup = ImRaii.Popup(ExportChosenPopupId);
        if (!popup)
            return;

        if (ImGui.Selectable("One backup of all looks (.zip)"))
            _dellow.ConfigWindow.AskWhereToBackUp(looks.Select(look => look.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        Im.Tooltip.OnHover("With all versions and pictures, for example to move them to another computer with Dellow.");
        var characterFlags = _isExportingLooks ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None;
        if (ImGui.Selectable("A character file for each look (.mcdf)", false, characterFlags))
            AskWhereToExport(looks, ".mcdf", (path, file, progress) => _mcdfManager.WriteMcdfAsync(path, file, null, null, progress));
        Im.Tooltip.OnHover("The newest version of each look, for example for Brio or a sync plugin.");
        if (ImGui.Selectable("A Penumbra character pack for each look (.pcp)", false, characterFlags))
            AskWhereToExport(looks, ".pcp", _pcpManager.WritePcpAsync);
        Im.Tooltip.OnHover("The newest version of each look, to import in Penumbra.");
        var isDirect = _dellow.ModExport.IsDirect;
        if (ImGui.Selectable(isDirect ? "Add a mod for each look to Penumbra" : "A mod for each look (.pmp)", false,
                _isExportingLooks || IsExportingPmp ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
        {
            if (isDirect)
                AddToPenumbra(looks);
            else
                AskWhereToExport(looks, ModTarget.Extension, _pmpExportManager.WritePmpAsync);
        }

        Im.Tooltip.OnHover("The newest version of each look, with the toggles that are chosen on the Export page.\n"
                           + (isDirect ? "To save files instead, turn off \"Straight into Penumbra\" there."
                               : "They can also go straight into Penumbra if you turn that on there."));
        var hasTooMany = looks.Length > LookSheet.MaximumPhotos;
        if (ImGui.Selectable("One picture with all photos (.png)", false,
                hasTooMany || _isMakingSheet ? ImGuiSelectableFlags.Disabled : ImGuiSelectableFlags.None))
            MakeSheet(looks);
        Im.Tooltip.OnHover(hasTooMany ? $"Choose up to {LookSheet.MaximumPhotos} looks for this."
            : "Puts their photos and names next to each other, copies the picture, and saves it with your other photos.\n"
              + "Names of characters are left out. The colors are the ones that you chose for the look card.");
    }

    private void MakeSheet(Snapshot[] looks)
    {
        var title = _albumTag != null && looks.All(HasAlbumTag) ? $"#{_albumTag}" : string.Empty;
        MakeSheet(title, "My looks", Array.ConvertAll(looks, look => (look.FullName, look.Name)), async (path, name) =>
        {
            var info = await JsonUtil.DeserializeAsync<SnapshotInfo>(SnapshotPaths.From(path).SnapshotFile).ConfigureAwait(false);
            return NamesPlayer(name, info?.SourceActor) ? string.Empty : name;
        });
    }

    /// <param name="fileName"> What the picture is called in the folder for photos. </param>
    /// <param name="looks"> The folders of the looks with their names. </param>
    /// <param name="getShownName"> Finds out what to write below the photo of a look, or nothing. </param>
    private void MakeSheet(string title, string fileName, IReadOnlyList<(string Folder, string Name)> looks,
        Func<string, string, Task<string>> getShownName)
    {
        _isMakingSheet = true;
        var style = _dellow.Configuration.LookCardStyle;
        var folder = PhotoFiles.GetFolder(_dellow.Configuration.Photo);
        var isSmall = _dellow.Configuration.Photo.SavesSmallFiles;
        _dellow.ExecuteTrackedTask("Making the picture", async _ =>
        {
            try
            {
                var photos = new List<LookSheetPhoto>();
                foreach (var (lookFolder, name) in looks)
                {
                    var preview = SnapshotPaths.From(lookFolder).PreviewFile;
                    photos.Add(new LookSheetPhoto(await getShownName(lookFolder, name).ConfigureAwait(false), File.Exists(preview) ? preview : null));
                }

                var drawn = LookCardRenderer.Draw(new LookSheet(title, photos, style));
                using var picture = await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Bgra32(drawn.Width, drawn.Height), drawn.Pixels,
                    "Dellow.LookSheet").ConfigureAwait(false);
                var file = await PhotoFiles.SaveAsync(folder, fileName, Task.FromResult(picture.CreateWrapSharingLowLevelResource()), isSmall)
                    .ConfigureAwait(false);
                await Svc.TextureReadback.CopyToClipboardAsync(picture, fileName, true).ConfigureAwait(false);
                Notify.Success($"The picture was copied, and saved.\n{file}");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not make a picture of {looks.Count} looks: {ex}");
                Notify.Error($"Could not make the picture.\n{ex.Message}");
            }
            finally
            {
                _dellow.QueueAction(() => _isMakingSheet = false);
            }
        });
    }

    private void AskWhereToExport(Snapshot[] looks, string extension, Func<string, string, Action<float>, Task<string?>> write)
        => _dellow.FileDialogManager.OpenFolderDialog($"Where do you want to save the {looks.Length} files?", (isChosen, folder) =>
        {
            if (isChosen && !string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                ExportLooks(looks, folder, extension, write);
        }, extension == ModTarget.Extension && _dellow.Configuration.ModFolder is { Length: > 0 } modFolder ? modFolder : null);

    private void ExportLooks(Snapshot[] looks, string folder, string extension, Func<string, string, Action<float>, Task<string?>> write)
        => ExportLooks(looks, (look, progress) => write(look.FullName, ModTarget.GetFreeFile(folder, look.Name, extension), progress),
            count => $"Saved {count} of {looks.Length} looks in {folder}.");

    private void AddToPenumbra(Snapshot[] looks)
        => ExportLooks(looks, (look, progress) => AddToPenumbraAsync(look.FullName, GetExportName(look), progress),
            count => $"Penumbra is adding {count} of {looks.Length} looks to your mods.");

    private async Task<string?> AddToPenumbraAsync(string path, string name, Action<float> progress)
    {
        using var target = ModTarget.ToPenumbra(_dellow.IpcManager, ModTarget.GetFileName(name, "Look"));
        var problem = await _pmpExportManager.WritePmpAsync(path, target.Path, progress).ConfigureAwait(false);
        await target.CompleteAsync().ConfigureAwait(false);
        return problem;
    }

    private void ExportLooks(Snapshot[] looks, Func<Snapshot, Action<float>, Task<string?>> export, Func<int, string> describe)
        => ExportLooks(looks, look => look.Name, export, describe);

    /// <param name="export"> Gives what is missing in the export of a look, or null. </param>
    /// <param name="describe"> Says what happened to that many looks. </param>
    private void ExportLooks<T>(T[] looks, Func<T, string> getName, Func<T, Action<float>, Task<string?>> export, Func<int, string> describe)
    {
        if (_isExportingLooks)
        {
            Notify.Warning("Other looks are still being exported. Try it again when that is done.");
            return;
        }

        _isExportingLooks = true;
        _dellow.ExecuteTrackedTask($"Exporting {looks.Length} looks", async task =>
        {
            var problems = new List<string>();
            var count = 0;
            foreach (var (index, look) in looks.Index())
                try
                {
                    var missingFiles = await export(look, progress => task.Report((index + progress) / looks.Length)).ConfigureAwait(false);
                    ++count;
                    if (missingFiles != null)
                        problems.Add($"{getName(look)}: {missingFiles}");
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"Could not export '{getName(look)}': {ex}");
                    problems.Add($"{getName(look)}: {ex.Message}");
                }

            _dellow.QueueAction(() => _isExportingLooks = false);
            var text = describe(count);
            if (problems.Count == 0)
                Notify.Success(text);
            else
                Notify.Warning($"{text}\n{string.Join('\n', problems.Take(MaximumListedExportProblems))}"
                               + (problems.Count > MaximumListedExportProblems ? $"\nand {problems.Count - MaximumListedExportProblems} more" : string.Empty));
        });
    }
}
