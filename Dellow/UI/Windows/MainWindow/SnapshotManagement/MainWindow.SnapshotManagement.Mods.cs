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

    private readonly ModFinder _modFinder = new(GameFileExists);

    /// <summary> The pieces that were last searched for. The list of mods belongs to them. </summary>
    private SnapshotChangedItemSet? _modSearchItems;

    private ModSearchResult _modSearchResult = ModSearchResult.Empty;
    private CancellationTokenSource? _modSearch;
    private float _modSearchProgress;
    private bool _modSearchHasModFolder;
    private string? _modSearchError;
    private string _modFilter = string.Empty;

    private static bool GameFileExists(string gamePath)
    {
        try
        {
            return Svc.Data.FileExists(gamePath);
        }
        catch (Exception)
        {
            // Some made-up paths cannot be read as a path of the game.
            return false;
        }
    }

    private void DrawModsTab()
    {
        if (!DrawLookSelection("Select a look to see its mods."))
            return;

        if (!ReferenceEquals(_modSearchItems, _pmpChangedItems))
            SearchMods();

        if (_modSearch != null)
        {
            UiHelpers.DrawLoadingText("Comparing with your installed mods...", Volatile.Read(ref _modSearchProgress));
            return;
        }

        if (Im.Button("Search Again"))
        {
            SearchMods();
            return;
        }

        Im.Tooltip.OnHover("Look through your installed mods again, for example after you installed another one.");
        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Copy List", "Copy the names, creators and links of all mods of this look as text, to send them to someone.", default,
                _modSearchResult.Pieces.Count == 0))
        {
            // The name of the look can have the name of a player in it.
            ImGui.SetClipboardText(ModListText.Create(GetCardTitle(_selectedSnapshot!), _modSearchResult));
            Notify.Success("The list of mods was copied.");
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        Im.Input.Text("##ModFilter", ref _modFilter, "Filter by piece, mod or creator...");

        if (_modSearchError != null)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            Im.TextWrapped(_modSearchError);
            return;
        }

        DrawModSearchSummary();
        if (_modSearchResult.Pieces.Count > 0 && !_modSearchResult.Pieces.Any(MatchesModFilter))
            Im.TextWrapped("No piece of this look fits to these words.");
        else
            DrawLookPieces();
    }

    private void DrawModSearchSummary()
    {
        var pieces = _modSearchResult.Pieces;
        var text = $"Found the mod for {pieces.Count(piece => piece.IsFound)} of {pieces.Count} pieces";
        if (pieces.Count(piece => piece.Probably != null) is > 0 and var guesses)
            text += $", and a likely one for {guesses}";
        if (!_modSearchHasModFolder)
            text += ". Penumbra is not available, so only names that were saved with the look are shown";

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.TextWrapped($"{text}.");

        var unreadable = _modSearchResult.UnreadableMods;
        if (unreadable.Count == 0)
            return;

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
            Im.Text(unreadable.Count == 1 ? "1 mod could not be read." : $"{unreadable.Count} mods could not be read.");
        Im.Tooltip.OnHover(ListNames("These folders have broken or locked files, so pieces from them may be missing here:", unreadable));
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
        ImGui.TableSetupColumn("##Buttons", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize,
            ImGui.GetFrameHeight() * 3 + ImGui.GetStyle().ItemSpacing.X * 2);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        for (var i = 0; i < _modSearchResult.Pieces.Count; i++)
        {
            var piece = _modSearchResult.Pieces[i];
            if (!MatchesModFilter(piece))
                continue;

            using var id = ImRaii.PushId(i);
            DrawPieceName(piece);
            if (!piece.IsFound)
                DrawUnknownMod(piece);

            for (var j = 0; j < piece.Mods.Count; j++)
            {
                using var modId = ImRaii.PushId(j);
                if (j > 0 || !piece.IsFound)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                }

                DrawPieceMod(piece, piece.Mods[j]);
            }
        }
    }

    private bool MatchesModFilter(LookPiece piece)
    {
        if (string.IsNullOrWhiteSpace(_modFilter))
            return true;

        var mods = piece.Mods.SelectMany(mod => mod.Others.Prepend(mod.Mod));
        if (piece.Probably != null)
            mods = mods.Prepend(piece.Probably);
        return LookSearch.HasAllWords(string.Join('\n', mods.Select(mod => $"{mod.Name}\n{mod.Author}").Prepend($"{piece.Name}\n{piece.Details}")),
            _modFilter);
    }

    private static void DrawPieceName(LookPiece piece)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(piece.Name);
        Im.Tooltip.OnHover(piece.Details.Length > 0 ? $"{piece.Name}\n{piece.Details}" : piece.Name);
    }

    /// <summary> The first row of a piece when only the mods of its skin or some textures are known, or none at all. </summary>
    private void DrawUnknownMod(LookPiece piece)
    {
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        if (piece.Probably is not { } mod)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                Im.Text("Not found"u8);
            Im.Tooltip.OnHover(_modSearchHasModFolder
                ? "None of your installed mods has the files of this piece.\nThe mod may not be installed, or its files were changed."
                : "No name was saved for this piece, and your installed mods cannot be searched without Penumbra.");
            return;
        }

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
            Im.Text($"Probably {mod.Name}");
        Im.Tooltip.OnHover(
            $"{mod.Name}\nThe files are different, but this is your only installed mod that uses the same paths.\nIt could be another version of it, or a mod that is based on it.");
        DrawModDetails(mod);
    }

    private void DrawPieceMod(LookPiece piece, PieceMod mod)
    {
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        var name = mod.Others.Count switch
        {
            0 => mod.Mod.Name,
            1 => $"{mod.Mod.Name} or 1 other",
            var count => $"{mod.Mod.Name} or {count} others"
        };
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey, mod.IsOnlyShared || !piece.IsFound))
            Im.Text(mod.IsOnlyShared || !piece.IsFound ? $"Also uses {name}" : name);
        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover(GetPieceModTooltip(piece, mod));

        DrawModDetails(mod.Mod);
    }

    private void DrawModDetails(ModInfo mod)
    {
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(mod.Author);
        if (mod.Author.Length > 0)
            Im.Tooltip.OnHover(mod.Author);

        ImGui.TableNextColumn();
        if (UiHelpers.IconButton(FontAwesomeIcon.Search, "Show this mod in Penumbra.")
            && !_ipcManager.PenumbraOpenMod(mod.Folder, mod.Name))
            Notify.Warning($"Penumbra could not show '{mod.Name}'. It may not be installed anymore.");

        ImGui.SameLine();
        var link = mod.Link;
        if (UiHelpers.IconButton(FontAwesomeIcon.ExternalLinkAlt,
                link == null ? "The creator did not add a link to this mod." : $"Open the page of this mod:\n{link}",
                default, link == null))
            Util.OpenLink(link!);

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Images,
                "Find your other looks with this mod in the album.\nOnly looks of your own character that were saved with the names of their mods."))
            SearchWholeAlbum(mod.Name);
    }

    private static string GetPieceModTooltip(LookPiece piece, PieceMod mod)
    {
        var text = $"{mod.Mod.Name}\n{mod.FileCount} of {piece.FileCount} file(s) of this piece are from this mod.";
        if (mod.IsOnlyShared)
            text += "\nOther pieces use them as well, such as the skin.";
        if (mod.ResavedCount > 0)
            text += $"\n{mod.ResavedCount} of them were saved again in another form, such as a smaller texture.";
        text += mod.IsSaved
            ? "\nThe name was saved with the look."
            : "\nFound by comparing the files with your installed mods.";
        return mod.Others.Count == 0 ? text : $"{text}\n\n{ListNames("The same files are also in:", mod.Others.Select(other => other.Name).ToArray())}";
    }

    private static string ListNames(string title, IReadOnlyList<string> names)
    {
        var text = new StringBuilder(title);
        foreach (var name in names.Take(MaximumListedMods))
            text.Append($"\n- {name}");
        if (names.Count > MaximumListedMods)
            text.Append($"\n- {names.Count - MaximumListedMods} more");
        return text.ToString();
    }

    private void SearchMods()
    {
        CancelModSearch();
        _modSearchItems = _pmpChangedItems;
        _modSearchResult = ModSearchResult.Empty;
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
            var result = ModSearchResult.Empty;
            string? error = null;
            try
            {
                result = _modFinder.Find(items, FileMapUtil.ResolveFileMap(info, fileMapId), filesDirectory, info.SourceMods,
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
                _modSearchResult = result;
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
