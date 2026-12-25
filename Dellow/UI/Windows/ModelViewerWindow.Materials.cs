using System.Threading;
using Dellow.Common;
using Dellow.Services.MaterialFixes;
using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

/// <summary> Lists the materials that are missing, and lets people pick something else for them. </summary>
public sealed partial class ModelViewerWindow
{
    private const string MaterialsPopupId = "Missing materials##ModelViewer";

    private static readonly Vector2 MaterialsPopupSize = new(460f, 420f);

    private IReadOnlyList<MissingMaterial> _missingMaterials = [];
    private IReadOnlyList<MaterialFix> _materialFixes = [];

    // The one that something is being picked for.
    private MissingMaterial? _fixedMaterial;
    private IReadOnlyList<MaterialOffer> _similarMaterials = [];
    private IReadOnlyList<MaterialOffer>? _foundMaterials;
    private CancellationTokenSource? _materialSearch;
    private bool _isSavingMaterial;
    private string? _materialError;

    private bool HasMaterialNotes
        => _missingMaterials.Count > 0 || _materialFixes.Count > 0;

    private bool CanFixMaterials
        // The lab puts looks together that are only saved later.
        => _labCharacter == null;

    private void SetMissingMaterials(IReadOnlyList<MissingMaterial> missing)
    {
        StopPickingMaterial();
        _missingMaterials = missing;
        _materialFixes = CanFixMaterials && _snapshotPath is { } path ? MaterialFixStore.Read(SnapshotPaths.From(path)) : [];
    }

    private void StopPickingMaterial()
    {
        _materialSearch?.Cancel();
        _materialSearch = null;
        _fixedMaterial = null;
        _similarMaterials = [];
        _foundMaterials = null;
        _materialError = null;
    }

    private void DrawMaterialsButton()
    {
        var label = _missingMaterials.Count > 0 ? $"Missing materials ({_missingMaterials.Count})" : $"Replaced materials ({_materialFixes.Count})";
        if (UiHelpers.ButtonEx($"{label}###Materials", "See which parts have no material in this look, and pick something for them", default))
            ImGui.OpenPopup(MaterialsPopupId);
    }

    private void DrawMaterialsPopup()
    {
        // The search makes the list longer, and popups that grow can leave the screen.
        var size = MaterialsPopupSize * ImGuiHelpers.GlobalScale;
        size.Y = Math.Min(size.Y, ImGui.GetMainViewport().WorkSize.Y);
        ImGui.SetNextWindowSizeConstraints(size, size);
        using var popup = ImRaii.Popup(MaterialsPopupId);
        if (!popup)
            return;

        using var wrap = ImRaii.TextWrapPos(0f);
        if (_isSavingMaterial || _isLoading || _reader is not { } reader)
        {
            UiHelpers.DrawLoadingText("Loading...");
            return;
        }

        if (_missingMaterials.Count > 0)
        {
            ImGui.TextUnformatted("These parts have no material, neither in the look nor in the game. The game does not show such parts, "
                              + "so they are left out here too. Mods often turn parts off that way.");
            ImGui.Spacing();
        }

        foreach (var (index, missing) in _missingMaterials.Index())
        {
            using var id = ImRaii.PushId(index);
            DrawMissingMaterial(reader, missing);
        }

        if (_materialFixes.Count > 0)
        {
            ImGui.Separator();
            ImGui.TextDisabled("Replaced by you");
        }

        foreach (var (index, fix) in _materialFixes.Index())
        {
            using var id = ImRaii.PushId($"Fix{index}");
            if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Take this back, so that the part is left out again"))
                ChangeMaterials(paths => MaterialFixStore.Remove(paths, fix));
            DrawNextToButton($"Uses {fix.Source}", $"for {fix.Name}");
        }

        if (!CanFixMaterials)
            ImGui.TextDisabled("To pick something for them, open the look itself.");
        if (_materialError != null)
            ImGui.TextColored(new Vector4(1f, 0.5f, 0.4f, 1f), _materialError);
    }

    private void DrawMissingMaterial(SnapshotModelReader reader, MissingMaterial missing)
    {
        var isPicked = _fixedMaterial == missing;
        using (ImRaii.Disabled(!CanFixMaterials || missing.GamePaths.Count == 0))
        {
            if (UiHelpers.IconButton(isPicked ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight, "Pick a material for this part"))
            {
                StopPickingMaterial();
                if (!isPicked)
                    StartPickingMaterial(reader, missing);
            }
        }

        DrawNextToButton(missing.PieceName, missing.Name);
        if (_fixedMaterial != missing)
            return;

        using var indent = ImRaii.PushIndent();
        if (_similarMaterials.Count > 0)
        {
            ImGui.TextDisabled("From the same item:");
            DrawOffers(reader, missing, _similarMaterials);
        }

        ImGui.TextDisabled("In your other looks and mods:");
        if (_foundMaterials == null)
            UiHelpers.DrawLoadingText("Searching...");
        else if (_foundMaterials.Count == 0)
            ImGui.TextUnformatted("Nothing found.");
        else
            DrawOffers(reader, missing, _foundMaterials);

        if (ImGui.Button("Open a .mtrl file..."))
            OpenMaterialFile(reader, missing);
        ImGui.Spacing();
    }

    private static void DrawNextToButton(string text, string details)
    {
        ImGui.SameLine();
        using var group = ImRaii.Group();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(text);
        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextUnformatted(details);
    }

    private void DrawOffers(SnapshotModelReader reader, MissingMaterial missing, IReadOnlyList<MaterialOffer> offers)
    {
        foreach (var (index, offer) in offers.Index())
            if (ImGui.Selectable($"{offer.Title}##{index}", false, ImGuiSelectableFlags.DontClosePopups))
                UseMaterial(reader, missing, () => offer);
    }

    private void StartPickingMaterial(SnapshotModelReader reader, MissingMaterial missing)
    {
        if (_snapshotPath is not { } snapshotPath)
            return;

        _fixedMaterial = missing;
        var search = _materialSearch = new CancellationTokenSource();
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var modDirectory = _dellow.IpcManager.PenumbraGetModDirectory();
        _dellow.ExecuteBackgroundTask(() =>
        {
            Run(() =>
            {
                lock (reader)
                    return reader.GetSimilarMaterials(missing);
            }, offers => _similarMaterials = offers);
            Run(() => MaterialSearch.Find(missing, snapshotPath, workingDirectory, modDirectory, search.Token),
                offers => _foundMaterials = offers);
            return Task.CompletedTask;
        });

        void Run(Func<IReadOnlyList<MaterialOffer>> find, Action<IReadOnlyList<MaterialOffer>> show)
        {
            IReadOnlyList<MaterialOffer> offers = [];
            string? error = null;
            try
            {
                offers = find();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] Could not search for '{missing.Name}': {ex}");
                error = $"The search did not work: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                if (_materialSearch != search)
                    return;

                show(offers);
                _materialError = error ?? _materialError;
            });
        }
    }

    private void OpenMaterialFile(SnapshotModelReader reader, MissingMaterial missing)
        => _dellow.FileDialogManager.OpenFileDialog("Open Material", "Materials{.mtrl}", (isPicked, paths) =>
        {
            if (isPicked && paths.Count > 0 && _reader == reader)
                UseMaterial(reader, missing, () => MaterialOffer.FromFile(paths[0]));
        }, 1);

    private void UseMaterial(SnapshotModelReader reader, MissingMaterial missing, Func<MaterialOffer> getOffer)
        => ChangeMaterials(paths =>
        {
            var offer = getOffer();
            lock (reader)
            {
                var (fix, contents, notFound) = reader.CreateFix(missing, offer);
                MaterialFixStore.Save(paths, fix, contents);
                if (notFound.Count > 0)
                    Notify.Warning($"The material is used now, but these files of it were not found: {string.Join(", ", notFound)}");
            }
        });

    private void ChangeMaterials(Action<SnapshotPaths> change)
    {
        if (_snapshotPath is not { } snapshotPath || _isSavingMaterial)
            return;

        _isSavingMaterial = true;
        _dellow.ExecuteBackgroundTask(() =>
        {
            string? error = null;
            try
            {
                // Otherwise deleting a version could clean up the new files before the list of them is written.
                using var block = _dellow.SnapshotFileService.BlockChanges();
                var paths = SnapshotPaths.From(snapshotPath);
                if (!File.Exists(paths.SnapshotFile))
                    throw new InvalidOperationException("The look is not there anymore.");

                change(paths);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The materials of '{snapshotPath}' could not be changed: {ex}");
                error = $"This did not work: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                _isSavingMaterial = false;
                _materialError = error;
                if (error == null && _snapshotPath == snapshotPath)
                    OpenSnapshot(snapshotPath);
            });
            return Task.CompletedTask;
        });
    }
}
