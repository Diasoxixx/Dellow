using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.Windowing;
using Dellow.Services.World;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Dellow.UI.Windows;

/// <summary> Lists who targeted the own character. </summary>
public sealed class TargeterWindow : DellowWindow, IDisposable
{
    private const string AwayMenuId = "AwayMenu";

    private readonly Dellow _dellow;
    private readonly PlayerMenu _menu = new();
    private TargeterEntry[] _shown = [];
    private (int Version, bool IsHovered) _shownState = (-1, false);
    private string _longestWorld = string.Empty;
    private bool _wasHovered;
    private TargeterEntry? _awayEntry;
    private bool _opensAwayMenu;
    private Vector2 _windowPosition;
    private Vector2 _windowSize;

    internal TargeterWindow(Dellow dellow)
        : base("Who targeted me###DellowTargeters")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(340, 180),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        Size = new Vector2(400, 320);
        SizeCondition = ImGuiCond.FirstUseEver;
        _dellow = dellow;
    }

    private TargeterBook Book
        => _dellow.TargeterWatch.Book;

    public void Dispose()
        => _menu.Dispose();

    public override void Draw()
    {
        (_windowPosition, _windowSize) = (ImGui.GetWindowPos(), ImGui.GetWindowSize());
        var remembers = _dellow.Configuration.RemembersTargeters;
        if (ImGui.Checkbox("Keep track", ref remembers))
        {
            _dellow.Configuration.RemembersTargeters = remembers;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Writes down who targets you, also while this window is closed, but not in duties.\n"
                           + "The list is only for you, and is empty again after a restart of the game or of Dellow.");
        ImGui.SameLine();
        if (AlbumUi.Button("Clear", FontAwesomeIcon.Trash, "Empties the list.", disabled: Book.Entries.Count == 0))
            Book.Clear();
        ImGui.SameLine();
        if (AlbumUi.Button("Options", FontAwesomeIcon.Eye, "Opens the window for hiding and highlighting other players."))
            _dellow.VisibilityWindow.Toggle();

        UpdateShown();
        if (_shown.Length == 0)
        {
            AlbumUi.DrawMessage(remembers ? "Nobody has targeted you yet." : "Turn on \"Keep track\" to see who targets you.");
            return;
        }

        DrawTable();
        DrawAwayMenu();
    }

    /// <summary> The names stay where they are while the mouse is on them, so that a click does not reach someone else. </summary>
    private void UpdateShown()
    {
        // The order is looked at again once the mouse is gone.
        var state = (Book.Version, _wasHovered);
        if (state == _shownState)
            return;

        _shownState = state;
        var entries = Book.Entries.ToHashSet();
        var sorted = entries.OrderByDescending(entry => entry.IsTargeting).ThenByDescending(entry => entry.IsTargeting ? entry.First : entry.Last);
        // New ones go to the end for now.
        _shown = _wasHovered ? _shown.Where(entries.Contains).Concat(sorted.Except(_shown)).ToArray() : sorted.ToArray();
        _longestWorld = _shown.Select(entry => entry.Person.World).MaxBy(world => ImGui.CalcTextSize(world).X) ?? string.Empty;
    }

    private void DrawTable()
    {
        _wasHovered = false;
        using var table = ImRaii.Table("##Targeters", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit);
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        // Only the rows in sight are drawn, and the columns must not get another width with each of them.
        ImGui.TableSetupColumn("World", ImGuiTableColumnFlags.WidthFixed, MathF.Max(ImGui.CalcTextSize(_longestWorld).X, ImGui.CalcTextSize("World").X));
        ImGui.TableSetupColumn("Last", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("59 min ago").X);
        ImGui.TableSetupColumn("Times");
        ImGui.TableHeadersRow();
        using (var clipper = new Im.ListClipper(_shown.Length, ImGui.GetTextLineHeight() + ImGui.GetStyle().CellPadding.Y * 2f))
        {
            foreach (var index in clipper)
            {
                using var id = ImRaii.PushId(index);
                DrawRow(_shown[index]);
            }
        }

        _wasHovered |= ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows);
    }

    private void DrawRow(TargeterEntry entry)
    {
        var person = TargeterWatch.Find(entry);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        using (var color = ImRaii.PushColor(ImGuiCol.Text, entry.IsTargeting ? DellowTheme.Accent : ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled],
                   entry.IsTargeting || person == null))
            ImGui.Selectable(entry.Person.Name, false, ImGuiSelectableFlags.SpanAllColumns);

        if (ImGui.IsItemHovered())
            OnHovered(entry, person);

        ImGui.TableNextColumn();
        ImGui.TextDisabled(entry.Person.World);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(Describe(entry));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(entry.Times.ToString(CultureInfo.CurrentCulture));
    }

    private void OnHovered(TargeterEntry entry, IPlayerCharacter? person)
    {
        if (person != null)
            _dellow.TargeterWatch.Highlight(person);

        ImGui.SetTooltip($"First: {entry.First:t}\nLast: {entry.Last:t}\n"
                         + (person != null ? "Right click for the menu of the game." : "Not near you right now. Right click for a small menu."));
        if (!ImGui.IsMouseReleased(ImGuiMouseButton.Right))
            return;

        if (person != null)
        {
            // The table scrolls in a window of its own, but the menu has to be next to the whole one.
            _menu.Open(person, _windowPosition, _windowSize);
            return;
        }

        _awayEntry = entry;
        _opensAwayMenu = true;
    }

    /// <summary> The game has no menu for someone who left. </summary>
    private unsafe void DrawAwayMenu()
    {
        if (_opensAwayMenu)
            ImGui.OpenPopup(AwayMenuId);
        _opensAwayMenu = false;
        using var popup = ImRaii.Popup(AwayMenuId);
        if (!popup || _awayEntry is not { } entry)
            return;

        _wasHovered = true;
        ImGui.TextDisabled(entry.Person.Name);
        ImGui.Separator();
        if (entry.Person.ContentId != 0 && ImGui.Selectable("View adventurer plate"))
        {
            var id = entry.Person.ContentId;
            Svc.Framework.RunOnTick(() =>
            {
                try
                {
                    var agent = AgentCharaCard.Instance();
                    if (agent != null)
                        agent->OpenCharaCard(id);
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Targeters] The adventurer plate could not be opened: {ex}");
                    Notify.Error("The adventurer plate could not be opened.");
                }
            });
        }

        if (ImGui.Selectable("Copy name"))
            ImGui.SetClipboardText(entry.Person.World.Length > 0 ? $"{entry.Person.Name}@{entry.Person.World}" : entry.Person.Name);
        if (ImGui.Selectable("Remove from the list"))
            Book.Remove(entry);
    }

    private static string Describe(TargeterEntry entry)
    {
        if (entry.IsTargeting)
            return "now";

        var passed = DateTime.Now - entry.Last;
        return passed.TotalMinutes < 1d ? $"{Math.Max((int)passed.TotalSeconds, 1)} s ago"
            : passed.TotalHours < 1d ? $"{(int)passed.TotalMinutes} min ago"
            : $"{(int)passed.TotalHours} h ago";
    }
}
