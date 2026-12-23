using System.Threading;
using Dalamud.Interface.Colors;
using Dalamud.Utility;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp.ChangedItems;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const int MaximumListedMods = 8;

    /// <summary> The pieces that were last searched for. The list of mods belongs to them. </summary>
    private SnapshotChangedItemSet? _modSearchItems;

    private IReadOnlyList<LookPiece> _lookPieces = [];
    private CancellationTokenSource? _modSearch;
    private float _modSearchProgress;
    private bool _modSearchHasModFolder;
    private string? _modSearchError;

    private void DrawModsTab()
    {
        if (!DrawLookSelection("Select a snapshot to see its mods."))
            return;

        if (!ReferenceEquals(_modSearchItems, _pmpChangedItems))
            SearchMods();

        if (_modSearch != null)
        {
            UiHelpers.DrawLoadingText("Comparing with your installed mods...", Volatile.Read(ref _modSearchProgress));
            return;
        }

        if (_modSearchError != null)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            Im.TextWrapped(_modSearchError);
        }

        if (Im.Button("Search Again"))
        {
            SearchMods();
            return;
        }

        Im.Tooltip.OnHover("Look through your installed mods again, for example after you installed another one.");
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.Text(_modSearchHasModFolder
                ? $"Found the mod for {_lookPieces.Count(piece => piece.Mods.Count > 0)} of {_lookPieces.Count} pieces"
                : "Penumbra is not available, so only mods that were saved with the snapshot are shown");

        DrawLookPieces();
    }

    private void DrawLookPieces()
    {
        using var table = ImRaii.Table("LookPieces", 4,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable,
            new Vector2(0, Math.Max(0, ImGui.GetContentRegionAvail().Y)));
        if (!table)
            return;

        ImGui.TableSetupColumn("Piece", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn("Creator", ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableSetupColumn("##Link", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, ImGui.GetFrameHeight());
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        for (var i = 0; i < _lookPieces.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            var piece = _lookPieces[i];
            if (piece.Mods.Count == 0)
            {
                DrawPieceName(piece);
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                    Im.Text("Not found"u8);
                Im.Tooltip.OnHover("None of your installed mods has these files. The mod may not be installed, or its files were changed.");
                continue;
            }

            for (var j = 0; j < piece.Mods.Count; j++)
            {
                using var modId = ImRaii.PushId(j);
                if (j == 0)
                {
                    DrawPieceName(piece);
                }
                else
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                }

                DrawPieceMod(piece, piece.Mods[j]);
            }
        }
    }

    private static void DrawPieceName(LookPiece piece)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(piece.Name);
        Im.Tooltip.OnHover(piece.Details.Length > 0 ? $"{piece.Name}\n{piece.Details}" : piece.Name);
    }

    private static void DrawPieceMod(LookPiece piece, PieceMod mod)
    {
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(mod.Others.Count > 0 ? $"{mod.Mod.Name} (+{mod.Others.Count})" : mod.Mod.Name);
        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover(GetPieceModTooltip(piece, mod));

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(mod.Mod.Author);
        if (mod.Mod.Author.Length > 0)
            Im.Tooltip.OnHover(mod.Mod.Author);

        ImGui.TableNextColumn();
        var link = mod.Mod.Link;
        if (UiHelpers.IconButton(FontAwesomeIcon.ExternalLinkAlt,
                link == null ? "The creator did not add a link to this mod." : $"Open the page of this mod:\n{link}",
                default, link == null))
            Util.OpenLink(link!);
    }

    private static string GetPieceModTooltip(LookPiece piece, PieceMod mod)
    {
        var text = new StringBuilder($"{mod.Mod.Name}\n{mod.FileCount} of {piece.FileCount} file(s) of this piece are from this mod.\n");
        text.Append(mod.IsSaved ? "The name was saved with the snapshot." : "Found by comparing the files with your installed mods.");
        if (mod.Others.Count == 0)
            return text.ToString();

        text.Append("\n\nThe same files are also in:");
        foreach (var other in mod.Others.Take(MaximumListedMods))
            text.Append($"\n- {other.Name}");
        if (mod.Others.Count > MaximumListedMods)
            text.Append($"\n- {mod.Others.Count - MaximumListedMods} more");
        return text.ToString();
    }

    private void SearchMods()
    {
        CancelModSearch();
        _modSearchItems = _pmpChangedItems;
        _lookPieces = [];
        _modSearchError = null;
        if (_pmpChangedItems is not { } items || _selectedSnapshotInfo is not { } info || _selectedSnapshot is not { } snapshot)
            return;

        var fileMapId = PmpSelectedFileMapId ?? info.CurrentFileMapId;
        var filesDirectory = SnapshotPaths.From(snapshot.FullName).FilesDirectory;
        var modDirectory = _ipcManager.PenumbraGetModDirectory();
        _modSearchHasModFolder = Directory.Exists(modDirectory);
        _modSearchProgress = 0f;
        var search = _modSearch = new CancellationTokenSource();
        _dellow.ExecuteBackgroundTask(() =>
        {
            IReadOnlyList<LookPiece> pieces = [];
            string? error = null;
            try
            {
                pieces = ModFinder.Find(items, FileMapUtil.ResolveFileMap(info, fileMapId), filesDirectory, info.SourceMods,
                    modDirectory, progress => Volatile.Write(ref _modSearchProgress, progress), search.Token);
            }
            catch (OperationCanceledException)
            {
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                error = $"The mods could not be searched: {ex.Message}";
                PluginLog.Error($"Failed to find the mods of '{snapshot.Name}': {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (_modSearch != search)
                    return;

                _modSearch = null;
                _lookPieces = pieces;
                _modSearchError = error;
            });
            return Task.CompletedTask;
        });
    }

    private void CancelModSearch()
    {
        _modSearch?.Cancel();
        _modSearch = null;
    }
}
