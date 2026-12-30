using Dalamud.Interface.Windowing;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.UI.Windows;

/// <summary> Makes a mod with the tail of one mod or look, and the ears that are in the tail of another one. </summary>
public sealed class TailMixWindow : DellowWindow
{
    private const float ButtonHeight = 38f;
    private const float ListWidth = 460f;
    private const int VisibleRows = 14;

    private static readonly (SubRace Clan, bool Female, GenderRace Race)[] Races =
        new[] { SubRace.SeekerOfTheSun, SubRace.Raen, SubRace.Helion }.SelectMany(clan => new[] { true, false }
            .Select(female => (clan, female, SnapshotRaceConverter.GetGenderRace(clan, female)))).ToArray();

    private readonly Dellow _dellow;
    private Task<IReadOnlyList<TailChoice>>? _search;
    private IReadOnlyList<TailChoice> _choices = [];
    private string? _searchProblem;
    private bool _hasSearchedMods;
    // The mods that are turned on for the own character.
    private readonly HashSet<string> _enabled = new(StringComparer.OrdinalIgnoreCase);
    private TailChoice? _tail;
    private TailChoice? _ears;
    private string _filter = string.Empty;
    private string _name = string.Empty;
    // Until the user picks another one, it is for the same character as the tail.
    private GenderRace _race;
    private ushort _number;
    private (GenderRace Race, IReadOnlyList<ushort> Numbers) _numbers = (GenderRace.Unknown, []);
    private PartAdjustment _earAdjustment = PartAdjustment.None;
    private volatile bool _isExporting;

    internal TailMixWindow(Dellow dellow)
        : base("Dellow Tail and Ears (experimental)###DellowTailMix")
    {
        _dellow = dellow;
        Size = new Vector2(480, 430);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(360, 340),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    public override void OnOpen()
        => Search();

    private void Search()
    {
        if (_search != null)
            return;

        var mods = _dellow.IpcManager.PenumbraGetModDirectory();
        var looks = _dellow.Configuration.WorkingDirectory;
        _hasSearchedMods = mods.Length > 0;
        _search = Task.Run(() => TailMods.Find(mods, looks));
    }

    /// <summary> Mods can be gone or have new files since the last time. </summary>
    private void TakeResult()
    {
        if (_search is not { IsCompleted: true } search)
            return;

        _search = null;
        if (search.IsFaulted)
        {
            PluginLog.Error($"The tails could not be listed: {search.Exception}");
            _searchProblem = $"The mods and looks could not be searched.\n{search.Exception!.InnerException?.Message}";
            return;
        }

        _searchProblem = null;
        _choices = search.Result;
        _enabled.Clear();
        foreach (var folder in _choices.Where(choice => !choice.IsLook).Select(choice => choice.Folder).Distinct())
            if (ReadSettings(folder) is { IsEnabled: true })
                _enabled.Add(folder);
        _tail = FindAgain(_tail);
        _ears = FindAgain(_ears);
        return;

        TailChoice? FindAgain(TailChoice? old)
            => old == null ? null : _choices.FirstOrDefault(choice => choice == old);
    }

    /// <summary> What is set for a mod in the collection of the own character. </summary>
    private ModOptionSettings? ReadSettings(string folder)
        => _dellow.IpcManager.PenumbraGetModSettings(0, Path.GetFileName(folder));

    public override void Draw()
    {
        TakeResult();
        AlbumUi.DrawMessage("Takes the tail from one mod or look, and the ears that are in the tail of another one, and makes one new mod of both.");
        ImGui.Spacing();
        var isSearching = _search != null;
        if (isSearching && _choices.Count == 0)
        {
            AlbumUi.DrawMessage("Looking for tails in your mods and looks...");
            return;
        }

        var width = ImGui.GetContentRegionAvail().X;
        Im.Text("Tail from"u8);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Sync, isSearching ? "Looking for tails..." : "Look for new mods and looks", AlbumButton.Plain) && !isSearching)
            Search();
        if (_searchProblem != null)
            AlbumUi.DrawMessage(_searchProblem);
        else if (!isSearching && !_hasSearchedMods)
            AlbumUi.DrawMessage("Penumbra is not running or its mods are turned off, so only your looks were searched.");
        if (DrawChoice("##Tail", _tail, _choices, width) is { } tail)
        {
            _tail = tail;
            (_race, _number) = (tail.Race, tail.Id.Id);
        }

        Im.Text("Ears from"u8);
        if (DrawChoice("##Ears", _ears, _choices.Where(choice => choice.HasEars), width) is { } ears)
            _ears = ears;

        DrawTarget(width);
        using (var tree = ImRaii.TreeNode($"Adjust the ears by hand{(_earAdjustment == PartAdjustment.None ? string.Empty : " (changed)")}###EarAdjustment"))
        {
            Im.Tooltip.OnHover("Changes their size and place, for example if ears that were made for another race sit too high or too low.");
            if (tree)
                MainWindow.DrawAdjustment("Ears", ref _earAdjustment, width);
        }

        Im.Text("Name of the new mod"u8);
        var usual = _tail == null || _ears == null ? "Tail and ears" : $"{_tail.Name} tail with {_ears.Name} ears";
        _dellow.ModExport.DrawName(ref _name, usual, width);
        _dellow.ModExport.DrawOption();

        var problem = _isExporting ? "The mod is being made..."
            : _tail == null ? "Choose where the tail is from."
            : _ears == null ? "Choose where the ears are from."
            : null;
        var height = ButtonHeight * ImGuiHelpers.GlobalScale;
        var buttonWidth = Math.Max(1f, width - ModExport.GetFolderButtonWidth(height) - ImGui.GetStyle().ItemSpacing.X);
        const string tooltip = "Makes a new mod with both. The old mods stay as they are.";
        if (AlbumUi.Button("Combine", FontAwesomeIcon.Cat, problem ?? tooltip, new Vector2(buttonWidth, height), AlbumButton.Primary, problem != null))
            Export(_tail!, _ears!, ModExport.GetName(_name, usual), false);
        ImGui.SameLine();
        if (_dellow.ModExport.DrawFolderButton(tooltip, problem, height))
            Export(_tail!, _ears!, ModExport.GetName(_name, usual), true);

        ImGui.Spacing();
        AlbumUi.DrawMessage("Colors and other options of a mod are taken as you have set them in Penumbra. "
                            + "Afterwards, turn off the tails in the old mods or give the new one a higher priority. Hair and face are not changed.");
    }

    /// <returns> What was picked just now, or null. </returns>
    private TailChoice? DrawChoice(string id, TailChoice? current, IEnumerable<TailChoice> choices, float width)
    {
        TailChoice? result = null;
        ImGui.SetNextItemWidth(width);
        ImGui.SetNextWindowSizeConstraints(new Vector2(Math.Max(width, ListWidth * ImGuiHelpers.GlobalScale), 0f),
            new Vector2(float.MaxValue, ImGui.GetFrameHeightWithSpacing() * VisibleRows));
        using var combo = ImRaii.Combo(id, current == null ? "Choose a mod or look..." : GetLabel(current), ImGuiComboFlags.HeightLargest);
        if (!combo)
            return null;

        if (ImGui.IsWindowAppearing())
        {
            _filter = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##Filter", "Search, for example a name or a race", ref _filter, 100);
        var words = _filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = choices.Where(choice => Array.TrueForAll(words, word => GetLabel(choice).Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (found.Length == 0)
            ImGui.TextDisabled(words.Length > 0 ? "Nothing fits the search." : "There are none in your mods and looks.");
        foreach (var isLook in new[] { false, true })
        {
            var group = Array.FindAll(found, choice => choice.IsLook == isLook);
            if (group.Length == 0)
                continue;

            ImGui.TextDisabled(isLook ? "Saved looks" : "Mods in Penumbra");
            foreach (var (index, choice) in group.Index())
            {
                using var _ = ImRaii.PushId($"{isLook}{index}");
                if (ImGui.Selectable(GetLabel(choice), choice == current))
                    result = choice;
                Im.Tooltip.OnHover($"{choice.Name}\n{(choice.HasEars ? "Has a tail with ears" : "Has a tail without ears")}"
                                   + (_enabled.Contains(choice.Folder) ? "\nIs turned on for your character" : string.Empty));
            }
        }

        return result;
    }

    private string GetLabel(TailChoice choice)
        => $"{choice.Name}  -  {GetRaceName(choice.Race)}, tail {choice.Id.Id}" + (choice.OptionName is { } option ? $", {option}" : string.Empty)
                                                                       + (_enabled.Contains(choice.Folder) ? "  (on)" : string.Empty);

    private static string GetRaceName(GenderRace race)
        => Array.Find(Races, item => item.Race == race) is { Race: not GenderRace.Unknown } known
            ? $"{RacePartsTarget.GetName(known.Clan)} {(known.Female ? "female" : "male")}"
            : race.ToName();

    private void DrawTarget(float width)
    {
        if (_tail == null)
            return;

        Im.Text("For"u8);
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth((width - spacing) * 0.6f);
        using (var combo = ImRaii.Combo("##Race", GetRaceName(_race)))
        {
            if (combo)
                foreach (var (_, _, race) in Races)
                    if (ImGui.Selectable(GetRaceName(race), race == _race))
                        _race = race;
        }

        Im.Tooltip.OnHover("Who can wear the new tail. If the tail or the ears are for someone else, they are fitted.");
        if (_numbers.Race != _race)
        {
            var target = Array.Find(Races, item => item.Race == _race);
            try
            {
                _numbers = (_race, SnapshotRaceConverter.GetTailSlots(GameRaceData.FromGame(), target.Clan, target.Female));
            }
            catch (Exception ex)
            {
                // Trying again for every frame would not help.
                PluginLog.Warning($"Could not read the tails of {_race}: {ex}");
                _numbers = (_race, []);
            }
        }

        if (!_numbers.Numbers.Contains(_number) && !(_race == _tail.Race && _number == _tail.Id.Id))
            _number = _numbers.Numbers.FirstOrDefault((ushort)1);
        ImGui.SameLine();
        ImGui.SetNextItemWidth((width - spacing) * 0.4f);
        using (var combo = ImRaii.Combo("##Number", $"Tail {_number}"))
        {
            if (combo)
                foreach (var number in _numbers.Numbers)
                    if (ImGui.Selectable($"Tail {number}", number == _number))
                        _number = number;
        }

        Im.Tooltip.OnHover("Which tail of the game the mod replaces. Your character needs the same one, which you can choose in Glamourer.");
    }

    private void Export(TailChoice tail, TailChoice ears, string name, bool toFolder)
    {
        var (race, number, adjustment) = (_race, _number, _earAdjustment);
        // Penumbra can only be asked on this thread.
        var tailSettings = tail.IsLook ? null : ReadSettings(tail.Folder);
        var earSettings = ears.IsLook ? null : ReadSettings(ears.Folder);
        _dellow.ModExport.Choose("Export Tail and Ears", name, target =>
        {
            if (_isExporting)
            {
                target.Dispose();
                Notify.Warning("Another mod is still being made. Try it again when that is done.");
                return;
            }

            _isExporting = true;
            _dellow.ExecuteTrackedTask("Combining tail and ears", async _ =>
            {
                using var file = target;
                try
                {
                    var mixer = new TailMixer(GameRaceData.FromGame(), race, new PrimaryId(number)) { EarAdjustment = adjustment };
                    await Task.Run(() => mixer.Write(target.Path, tail, tailSettings, ears, earSettings)).ConfigureAwait(false);
                    var message = $"{await target.CompleteAsync().ConfigureAwait(false)}\nIt is for {GetRaceName(race)}, tail {number}. "
                                  + "Turn off the old tails or give this mod a higher priority in Penumbra.";
                    if (mixer.Problems.Count == 0)
                        Notify.Success(message);
                    else
                        Notify.Warning($"{message}\n{string.Join("\n", mixer.Problems.Take(5))}");
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Tail mix] The export failed: {ex}");
                    Notify.Error($"The tail and the ears could not be combined.\n{ex.Message}");
                }
                finally
                {
                    _isExporting = false;
                }
            });
        }, toFolder: toFolder);
    }
}
