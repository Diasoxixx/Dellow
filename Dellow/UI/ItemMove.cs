using Dellow.Common;
using Dellow.Services.LookTools;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Lumina.Excel.Sheets;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.UI;

/// <summary> The button and window that put a modded piece of a look onto another item. </summary>
internal sealed class ItemMove(Dellow dellow)
{
    public const string ButtonText = "Move a piece to another item...";

    private const string PopupId = "Move a piece##ItemMove";
    private const string Extension = ".pmp";
    private const int ListedCount = 100;

    /// <summary> What is known about the shown look. </summary>
    private sealed record State(SnapshotMixer.Look Look, IReadOnlyList<MovableItem> Pieces,
        IReadOnlyDictionary<EquipSlot, MovableItem[]> Items);

    private static string? _lastFolder;
    private volatile bool _isWorking;
    private Task<State>? _reading;
    private string _readKey = string.Empty;
    private EquipSlot _slot = EquipSlot.Unknown;
    private MovableItem? _target;
    private string _search = string.Empty;

    /// <param name="name"> The name of the look. </param>
    /// <param name="key"> Changes when another look or version is shown. </param>
    /// <param name="read"> Reads that version of the look. </param>
    public void Draw(string name, string key, Func<Task<SnapshotMixer.Look>> read, Vector2 size = default)
    {
        using var id = ImRaii.PushId("ItemMove");
        var problem = _isWorking ? "A piece is being moved..." : null;
        if (AlbumUi.Button(ButtonText, FontAwesomeIcon.ExchangeAlt,
                problem ?? "Puts a modded piece onto another item, so that you can use its mod and another mod for the old item at the same time.",
                size, disabled: problem != null))
        {
            _readKey = key;
            _reading = Task.Run(async () => ReadState(await read().ConfigureAwait(false)));
            (_slot, _target, _search) = (EquipSlot.Unknown, null, string.Empty);
            ImGui.OpenPopup(PopupId);
        }

        using var popup = ImRaii.Popup(PopupId);
        if (!popup)
            return;

        if (_readKey != key)
            ImGui.CloseCurrentPopup();
        else if (_reading is { IsFaulted: true })
            Im.Text($"The look could not be read.\n{_reading.Exception!.InnerException?.Message}");
        else if (_reading is not { IsCompletedSuccessfully: true })
            UiHelpers.DrawLoadingText("Reading the look...");
        else
            DrawChoices(name, _reading.Result);
    }

    private void DrawChoices(string name, State state)
    {
        if (state.Pieces.Count == 0)
        {
            Im.Text("No gear or accessory of this version has files of a mod."u8);
            return;
        }

        var width = 420f * ImGuiHelpers.GlobalScale;
        var piece = state.Pieces.FirstOrDefault(item => item.Slot == _slot) ?? state.Pieces[0];
        _slot = piece.Slot;

        Im.Text("Modded piece"u8);
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##Piece", Describe(piece)))
        {
            if (combo)
                foreach (var other in state.Pieces)
                    if (ImGui.Selectable($"{Describe(other)}##{other.Slot}", other.Slot == piece.Slot))
                        (_slot, _target) = (other.Slot, null);
        }

        ImGui.Spacing();
        Im.Text("Item that it moves to"u8);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##Search", "Search for an item...", ref _search, 100);

        var items = state.Items.GetValueOrDefault(GetListSlot(piece.Slot)) ?? [];
        using (var list = ImRaii.Child("##Items", new Vector2(width, ImGui.GetTextLineHeightWithSpacing() * 10), true))
        {
            if (list)
            {
                var found = items.Where(item => item.Model != piece.Model && item.Name.Contains(_search, StringComparison.OrdinalIgnoreCase))
                    .Take(ListedCount + 1).ToArray();
                foreach (var item in found.Take(ListedCount))
                    if (ImGui.Selectable($"{item.Name}##{item.ItemId}", _target?.ItemId == item.ItemId, ImGuiSelectableFlags.DontClosePopups))
                        _target = item with { Slot = piece.Slot };
                if (found.Length == 0)
                    Im.Text("No item has this name."u8);
                else if (found.Length > ListedCount)
                    Im.Text("Type more to find the others."u8);
            }
        }

        if (_target is { } chosen)
        {
            var others = items.Where(item => item.Model == chosen.Model && item.ItemId != chosen.ItemId).Select(item => item.Name).ToArray();
            using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
            ImGui.TextWrapped(others.Length == 0
                ? $"Only {chosen.Name} will look like this."
                : $"These items share their model and will look like this too: {string.Join(", ", others.Take(5))}"
                  + (others.Length > 5 ? $" and {others.Length - 5} more." : "."));
        }

        ImGui.Spacing();
        var problem = _target == null ? "Choose the item first." : _isWorking ? "A piece is being moved..." : null;
        if (AlbumUi.Button("Save as a mod (.pmp)...", FontAwesomeIcon.FileExport,
                problem ?? "A mod for Penumbra with only this piece, on the chosen item.", disabled: problem != null))
        {
            Export(name, state.Look, piece, _target!);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Add to the look", FontAwesomeIcon.Save,
                problem ?? "Adds a new version to the look, which wears the piece on the chosen item. The older versions stay.",
                disabled: problem != null))
        {
            Save(state.Look, piece, _target!);
            ImGui.CloseCurrentPopup();
        }
    }

    private static string Describe(MovableItem item)
        => $"{GetSlotName(item.Slot)} - {item.Name}";

    private static string GetSlotName(EquipSlot slot)
        => slot switch
        {
            EquipSlot.RFinger => "Right Ring",
            EquipSlot.LFinger => "Left Ring",
            _ => slot.ToString()
        };

    /// <summary> Both fingers can wear the same rings. </summary>
    private static EquipSlot GetListSlot(EquipSlot slot)
        => slot == EquipSlot.LFinger ? EquipSlot.RFinger : slot;

    private static State ReadState(SnapshotMixer.Look look)
    {
        var sheet = Svc.Data.GetExcelSheet<Item>();
        var items = sheet.Where(row => row.EquipSlotCategory.RowId > 0 && (ushort)row.ModelMain > 0 && !row.Name.IsEmpty)
            .Select(Create)
            .Where(item => ItemMover.Slots.Contains(item.Slot))
            .GroupBy(item => GetListSlot(item.Slot))
            .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray());

        var pieces = new List<MovableItem>();
        foreach (var slot in ItemMover.Slots)
            if ((look.Design["Equipment"] as JObject)?[slot.ToString()]?["ItemId"] is JValue { Type: JTokenType.Integer } value
                && value.Value<ulong>() is var itemId and <= uint.MaxValue
                && sheet.GetRowOrDefault((uint)itemId) is { } row
                && Create(row) with { Slot = slot } is var piece
                && ItemMover.IsModded(look, piece))
                pieces.Add(piece);

        return new State(look, pieces, items);

        static MovableItem Create(Item row)
            => new(row.RowId, ((EquipSlot)row.EquipSlotCategory.RowId).ToSlot(), new PrimaryId((ushort)row.ModelMain),
                new Variant((byte)(row.ModelMain >> 16)), row.Name.ExtractText());
    }

    private void Export(string name, SnapshotMixer.Look look, MovableItem piece, MovableItem target)
        => dellow.FileDialogManager.SaveFileDialog("Save Mod", Extension,
            PathSanitizer.SanitizeFileSystemName($"{piece.Name} on {target.Name} - {name}", "Moved piece") + Extension,
            Extension, (isChosen, path) =>
            {
                if (!isChosen || string.IsNullOrEmpty(path))
                    return;

                _lastFolder = Path.GetDirectoryName(path);
                if (!path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                    path += Extension;
                Run("Moving a piece", () =>
                {
                    var moved = ItemMover.Move(GameRaceData.FromGame(), look, piece, target);
                    ItemMover.WriteMod(path, look, moved);
                    Report($"Saved '{Path.GetFileName(path)}'. Turn it on in Penumbra and wear {target.Name}.", moved);
                    return Task.CompletedTask;
                });
            }, Directory.Exists(_lastFolder) ? _lastFolder : null);

    private void Save(SnapshotMixer.Look look, MovableItem piece, MovableItem target)
        => Run("Moving a piece", async () =>
        {
            var moved = ItemMover.Move(GameRaceData.FromGame(), look, piece, target);
            var changed = new OutfitLabLook(ItemMover.Wear(look, target, moved), moved.NewFiles, []);
            await LookVersionWriter.SaveAsync(dellow.SnapshotFileService, changed, $"{piece.Name} on {target.Name}").ConfigureAwait(false);
            dellow.InvokeSnapshotsUpdated();
            Report($"Added a version that wears {piece.Name} on {target.Name}.", moved);
        });

    private void Run(string label, Func<Task> action)
    {
        if (_isWorking)
            return;

        _isWorking = true;
        dellow.ExecuteTrackedTask(label, async _ =>
        {
            try
            {
                await Task.Run(action).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Item mover] The piece could not be moved: {ex}");
                Notify.Error($"The piece could not be moved.\n{ex.Message}");
            }
            finally
            {
                _isWorking = false;
            }
        });
    }

    private static void Report(string text, MovedPiece moved)
    {
        if (moved.Notes.Count == 0)
            Notify.Success(text);
        else
            Notify.Warning($"{text}\n{string.Join('\n', moved.Notes)}");
    }
}
