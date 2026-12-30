using System.Threading;
using Dellow.Common;
using Dellow.Services;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Item = Lumina.Excel.Sheets.Item;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.UI;

/// <summary> The button and window that put a modded piece of a look onto another item. </summary>
internal sealed class ItemMove(Dellow dellow)
{
    public const string ButtonText = "Move a piece to another item...";

    private const string PopupId = "Move a piece##ItemMove";
    private const int ListedCount = 100;

    /// <summary> What is known about the shown look. </summary>
    private sealed record State(SnapshotMixer.Look Look, IReadOnlyList<MovableItem> Pieces,
        IReadOnlyDictionary<EquipSlot, MovableItem[]> Items);

    // The items of the game never change, and reading all of them takes a moment.
    private static readonly Lazy<IReadOnlyDictionary<EquipSlot, MovableItem[]>> GameItems = new(ReadItems, LazyThreadSafetyMode.PublicationOnly);

    // What the search found, so that not all items are searched in every frame.
    private (MovableItem[] Items, string Search, EquipSlot Slot, MovableItem Piece) _foundFor;
    private MovableItem[] _found = [];
    private volatile bool _isWorking;
    private Task<State>? _reading;
    private string _readKey = string.Empty;
    private EquipSlot _slot = EquipSlot.Unknown;
    // Where the piece goes, or unknown for the slot that it is in.
    private EquipSlot _newSlot = EquipSlot.Unknown;
    private Func<SnapshotMixer.Look, Task<SnapshotModelReader>>? _open;
    private Action? _saved;
    private string? _saveProblem;
    private MovableItem? _target;
    private string _search = string.Empty;
    private string _modName = string.Empty;
    private readonly PopupReturn _return = new();

    /// <param name="name"> The name of the look. </param>
    /// <param name="key"> Changes when another look or version is shown. </param>
    /// <param name="read"> Reads that version of the look. </param>
    /// <param name="prepare">
    /// Is called on the click, and gives what reads a changed look, to find the body of the character.
    /// </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    /// <param name="saved"> Is called after a version was added to the look. </param>
    /// <param name="saveProblem"> Why the look can get no new version, or null. A mod can still be made then. </param>
    /// <param name="text"> What is on the button. </param>
    public void Draw(string name, string key, Func<Task<SnapshotMixer.Look>> read,
        Func<Func<SnapshotMixer.Look, Task<SnapshotModelReader>>> prepare, string? problem = null, Action? saved = null,
        Vector2 size = default, string? saveProblem = null, string text = ButtonText)
    {
        _saveProblem = saveProblem;
        using var id = ImRaii.PushId("ItemMove");
        problem = _isWorking ? "A piece is being moved..." : problem;
        if (AlbumUi.Button(text, FontAwesomeIcon.ExchangeAlt,
                problem ?? "Puts a modded piece onto another item, so that you can use its mod and another mod for the old item at the same time.",
                size, disabled: problem != null))
        {
            _readKey = key;
            _reading = Task.Run(async () => ReadState(await read().ConfigureAwait(false)));
            (_slot, _newSlot, _target, _search, _modName) = (EquipSlot.Unknown, EquipSlot.Unknown, null, string.Empty, string.Empty);
            (_open, _saved) = (prepare(), saved);
            ImGui.OpenPopup(PopupId);
        }

        _return.Open(PopupId);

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
                        (_slot, _newSlot, _target) = (other.Slot, EquipSlot.Unknown, null);
        }

        var newSlot = _newSlot == EquipSlot.Unknown ? piece.Slot : _newSlot;
        ImGui.Spacing();
        Im.Text("Slot that it moves to"u8);
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##Slot", GetSlotName(newSlot), ImGuiComboFlags.HeightLargest))
        {
            if (combo)
                foreach (var slot in ItemMover.Slots)
                    if (ImGui.Selectable(GetSlotName(slot), slot == newSlot))
                        (_newSlot, _target) = (slot, null);
        }

        ImGui.Spacing();
        Im.Text("Item that it moves to"u8);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##Search", "Search for an item...", ref _search, 100);

        var items = state.Items.GetValueOrDefault(GetListSlot(newSlot)) ?? [];
        using (var list = ImRaii.Child("##Items", new Vector2(width, ImGui.GetTextLineHeightWithSpacing() * 10), true))
        {
            if (list)
            {
                var wanted = (items, _search, newSlot, piece);
                if (_foundFor != wanted)
                    (_foundFor, _found) = (wanted, items.Where(item => (newSlot != piece.Slot || item.Model != piece.Model) && LookSearch.HasAllWords(item.Name, _search))
                        .Take(ListedCount + 1).ToArray());
                var found = _found;
                foreach (var item in found.Take(ListedCount))
                    if (ImGui.Selectable($"{item.Name}##{item.ItemId}", _target?.ItemId == item.ItemId, ImGuiSelectableFlags.DontClosePopups))
                        _target = item with { Slot = newSlot };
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

        if (newSlot != piece.Slot)
        {
            using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
            var wornThere = GetItemId(state.Look, newSlot) is { } id
                            && state.Items.GetValueOrDefault(GetListSlot(newSlot))?.FirstOrDefault(item => item.ItemId == id) is { } worn
                ? $" It takes the place of {worn.Name}."
                : string.Empty;
            ImGui.TextWrapped($"The {GetSlotName(piece.Slot)} slot is empty afterwards.{wornThere}"
                              + (ItemMover.NeedsSkin(piece, piece with { Slot = newSlot })
                                  ? $" Your body is added to the piece, so that the {GetSlotName(newSlot).ToLowerInvariant()} stay there."
                                  : string.Empty));
        }

        ImGui.Spacing();
        var usualName = _target == null ? "Moved piece" : $"{piece.Name} on {_target.Name} - {name}";
        dellow.ModExport.DrawOption();
        dellow.ModExport.DrawName(ref _modName, usualName, width);
        var problem = _target == null ? "Choose the item first." : _isWorking ? "A piece is being moved..." : null;
        var isWanted = AlbumUi.Button(dellow.ModExport.IsDirect ? "Add to Penumbra###SaveMod" : "Save as a mod (.pmp)...###SaveMod", FontAwesomeIcon.FileExport,
            problem ?? "A mod for Penumbra with only this piece, on the chosen item.", disabled: problem != null);
        ImGui.SameLine();
        var toFolder = dellow.ModExport.DrawFolderButton("Saves a mod (.pmp) with only this piece, without asking where.", problem,
            onFolderClosed: _return.Ask);
        if (isWanted || toFolder)
        {
            Export(ModExport.GetName(_modName, usualName), state.Look, piece, _target!, toFolder);
            ImGui.CloseCurrentPopup();
        }

        problem ??= _saveProblem;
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
        var pieces = new List<MovableItem>();
        foreach (var slot in ItemMover.Slots)
            if (GetItemId(look, slot) is { } itemId
                && sheet.GetRowOrDefault(itemId) is { } row
                && Create(row) with { Slot = slot } is var piece
                && ItemMover.IsModded(look, piece))
                pieces.Add(piece);

        return new State(look, pieces, GameItems.Value);
    }

    /// <summary> The item that a look wears, or null if it is none of the game. </summary>
    private static uint? GetItemId(SnapshotMixer.Look look, EquipSlot slot)
        => (look.Design["Equipment"] as JObject)?[slot.ToString()] is JObject item
           && uint.TryParse(item["ItemId"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : null;

    private static IReadOnlyDictionary<EquipSlot, MovableItem[]> ReadItems()
        => Svc.Data.GetExcelSheet<Item>().Where(row => row.EquipSlotCategory.RowId > 0 && (ushort)row.ModelMain > 0 && !row.Name.IsEmpty)
            .Select(Create)
            .Where(item => ItemMover.Slots.Contains(item.Slot))
            .GroupBy(item => GetListSlot(item.Slot))
            .ToDictionary(group => group.Key, group => group.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray());

    private static MovableItem Create(Item row)
        => new(row.RowId, ((EquipSlot)row.EquipSlotCategory.RowId).ToSlot(), new PrimaryId((ushort)row.ModelMain),
            new Variant((byte)(row.ModelMain >> 16)), row.Name.ExtractText());

    private void Export(string name, SnapshotMixer.Look look, MovableItem piece, MovableItem target, bool toFolder)
    {
        var open = _open!;
        dellow.ModExport.Choose("Save Mod", name, file =>
        {
            if (!Run("Moving a piece", () => ExportAsync(file, look, piece, target, open)))
                file.Dispose();
        }, toFolder: toFolder, onCancelled: _return.Ask);
    }

    private static async Task ExportAsync(ModTarget file, SnapshotMixer.Look look, MovableItem piece, MovableItem target,
        Func<SnapshotMixer.Look, Task<SnapshotModelReader>> open)
    {
        using var _ = file;
        var moved = await MoveAsync(look, piece, target, open).ConfigureAwait(false);
        ItemMover.WriteMod(file.Path, look, moved);
        var saved = await file.CompleteAsync().ConfigureAwait(false);
        var emptied = piece.Slot == target.Slot ? string.Empty : $" Take off what you wear in the {GetSlotName(piece.Slot)} slot.";
        Report($"{saved} Turn it on in Penumbra and wear {target.Name}.{emptied}", moved);
    }

    /// <summary> Moves the piece, with the body of the character if the new slot draws some of it. </summary>
    private static async Task<MovedPiece> MoveAsync(SnapshotMixer.Look look, MovableItem piece, MovableItem target,
        Func<SnapshotMixer.Look, Task<SnapshotModelReader>> open)
    {
        byte[]? skin = null;
        if (ItemMover.NeedsSkin(piece, target))
        {
            // The body under the gear, found like for the 3D viewer.
            var design = (JObject)look.Design.DeepClone();
            foreach (var slot in new[] { piece.Slot, target.Slot })
                if (design["Equipment"]?[slot.ToString()] is JObject item)
                    item["ItemId"] = OutfitLabComposer.GetNothingId(slot);
            var reader = await open(look with { Design = design }).ConfigureAwait(false);
            skin = reader.GetBodiesWithoutGear(out _).FirstOrDefault(body => body.Slot == target.Slot)?.Content;
        }

        return ItemMover.Move(GameRaceData.FromGame(), look, piece, target, skin: skin);
    }

    private void Save(SnapshotMixer.Look look, MovableItem piece, MovableItem target)
    {
        var (open, saved) = (_open!, _saved);
        Run("Moving a piece", async () =>
        {
            var moved = await MoveAsync(look, piece, target, open).ConfigureAwait(false);
            var changed = new OutfitLabLook(ItemMover.Wear(look, piece, target, moved), moved.NewFiles, []);
            await LookVersionWriter.SaveAsync(dellow.SnapshotFileService, changed, $"{piece.Name} on {target.Name}").ConfigureAwait(false);
            dellow.InvokeSnapshotsUpdated();
            Report($"Added a version that wears {piece.Name} on {target.Name}.", moved);
            if (saved != null)
                dellow.QueueAction(saved);
        });
    }

    /// <returns> Whether it was started. </returns>
    private bool Run(string label, Func<Task> action)
    {
        if (_isWorking)
        {
            Notify.Warning("Another piece is still being moved. Try it again when that is done.");
            return false;
        }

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
        return true;
    }

    private static void Report(string text, MovedPiece moved)
    {
        if (moved.Notes.Count == 0)
            Notify.Success(text);
        else
            Notify.Warning($"{text}\n{string.Join('\n', moved.Notes)}");
    }
}
