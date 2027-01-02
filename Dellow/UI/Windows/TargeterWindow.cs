using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Windowing;
using Dellow.Services.World;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Dellow.UI.Windows;

/// <summary> Lists who targeted the own character, and the emotes that they used on it. </summary>
internal sealed class TargeterWindow : DellowWindow, IDisposable
{
    private const string AwayMenuId = "AwayMenu";

    private readonly Dellow _dellow;
    private readonly PlayerMenu _menu = new();
    private TargeterEntry[] _shown = [];
    private (int Version, bool IsHovered) _shownState = (-1, false);
    private string _longestWorld = string.Empty;
    private bool _wasHovered;
    private (SeenTargeter Person, Action Remove)? _away;
    private bool _opensAwayMenu;
    private Vector2 _windowPosition;
    private Vector2 _windowSize;
    private EmoteEntry[] _emotes = [];
    private int _emoteVersion = -1;
    private string _favorites = string.Empty;
    private string _longestEmote = string.Empty;
    private bool _showsEmotes;
    // Which of the two lists comes to the front with the next picture, or null to leave it.
    private bool? _opensEmotes;

    public TargeterWindow(Dellow dellow)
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

    private EmoteBook Emotes
        => _dellow.EmoteWatch.Book;

    /// <summary> Opens the window with the list of who targeted the own character in front, or closes it if that is already there. </summary>
    public void ToggleTargeters()
    {
        IsOpen = !IsOpen || _showsEmotes;
        _opensEmotes = false;
    }

    /// <summary> Opens the window with the list of emotes in front. </summary>
    public void ShowEmotes()
    {
        IsOpen = true;
        _opensEmotes = true;
    }

    public void Dispose()
        => _menu.Dispose();

    public override void Draw()
    {
        (_windowPosition, _windowSize) = (ImGui.GetWindowPos(), ImGui.GetWindowSize());
        using (var tabs = ImRaii.TabBar("##Lists"))
        {
            if (tabs)
            {
                using (var tab = ImRaii.TabItem("Targeted me", _opensEmotes == false ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
                    if (tab)
                    {
                        _showsEmotes = false;
                        DrawTargeters();
                    }

                using (var tab = ImRaii.TabItem("Emotes on me", _opensEmotes == true ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
                    if (tab)
                    {
                        _showsEmotes = true;
                        DrawEmotes();
                    }

                _opensEmotes = null;
            }
        }

        DrawAwayMenu();
    }

    private void DrawTargeters()
    {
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
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(_shown.Length, ImGui.GetTextLineHeight() + ImGui.GetStyle().CellPadding.Y * 2f);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; ++index)
                {
                    using var id = ImRaii.PushId(index);
                    DrawRow(_shown[index]);
                }

            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }

        _wasHovered |= ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows);
    }

    private void DrawRow(TargeterEntry entry)
    {
        var person = TargeterWatch.Find(entry.Person);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        using (var color = ImRaii.PushColor(ImGuiCol.Text, entry.IsTargeting ? DellowTheme.Accent : ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled],
                   entry.IsTargeting || person == null))
            ImGui.Selectable(entry.Person.Name, false, ImGuiSelectableFlags.SpanAllColumns);

        if (ImGui.IsItemHovered())
            OnHovered(entry.Person, person, $"First: {entry.First:t}\nLast: {entry.Last:t}", () => Book.Remove(entry));

        ImGui.TableNextColumn();
        ImGui.TextDisabled(entry.Person.World);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(Describe(entry));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(entry.Times.ToString(CultureInfo.CurrentCulture));
    }

    private void OnHovered(SeenTargeter seen, IPlayerCharacter? person, string tooltip, Action remove)
    {
        if (person != null)
            _dellow.TargeterWatch.Highlight(person);

        ImGui.SetTooltip($"{tooltip}\n" + (person != null ? "Right click for the menu of the game." : "Not near you right now. Right click for a small menu."));
        if (!ImGui.IsMouseReleased(ImGuiMouseButton.Right))
            return;

        if (person != null)
        {
            // The table scrolls in a window of its own, but the menu has to be next to the whole one.
            _menu.Open(person, _windowPosition, _windowSize);
            return;
        }

        _away = (seen, remove);
        _opensAwayMenu = true;
    }

    /// <summary> The game has no menu for someone who left. </summary>
    private unsafe void DrawAwayMenu()
    {
        if (_opensAwayMenu)
            ImGui.OpenPopup(AwayMenuId);
        _opensAwayMenu = false;
        using var popup = ImRaii.Popup(AwayMenuId);
        if (!popup || _away is not var (person, remove))
            return;

        _wasHovered = true;
        ImGui.TextDisabled(person.Name);
        ImGui.Separator();
        if (person.ContentId != 0 && ImGui.Selectable("View adventurer plate"))
        {
            var id = person.ContentId;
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
            ImGui.SetClipboardText(person.World.Length > 0 ? $"{person.Name}@{person.World}" : person.Name);
        if (ImGui.Selectable("Remove from the list"))
            remove();
    }

    private void DrawEmotes()
    {
        var remembers = _dellow.Configuration.RemembersEmotes;
        if (ImGui.Checkbox("Keep track", ref remembers))
        {
            _dellow.Configuration.RemembersEmotes = remembers;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Writes down which emotes others use on you, also while this window is closed.\n"
                           + "The list is only for you, and is empty again after a restart of the game or of Dellow.");
        ImGui.SameLine();
        if (AlbumUi.Button("Clear", FontAwesomeIcon.Trash, "Empties the list.", disabled: Emotes.Entries.Count == 0))
            Emotes.Clear();

        UpdateEmotes();
        if (_emotes.Length == 0)
        {
            _wasHovered = false;
            AlbumUi.DrawMessage(!_dellow.EmoteWatch.IsWorking ? "Emotes cannot be seen in this version of the game. Dellow needs an update for it."
                : remembers ? "Nobody has used an emote on you yet." : "Turn on \"Keep track\" to see which emotes others use on you.");
            return;
        }

        ImGui.TextDisabled(_favorites);
        DrawEmoteTable();
    }

    private void UpdateEmotes()
    {
        if (_emoteVersion == Emotes.Version)
            return;

        if (_wasHovered)
        {
            // New ones have to wait, so that a click does not reach someone else.
            if (_emotes.Any(entry => !Emotes.Entries.Contains(entry)))
                _emotes = _emotes.Where(Emotes.Entries.Contains).ToArray();
            return;
        }

        _emoteVersion = Emotes.Version;
        _emotes = Emotes.Entries.Reverse().ToArray();
        _longestEmote = _emotes.Select(entry => entry.Emote.Name).MaxBy(name => ImGui.CalcTextSize(name).X) ?? string.Empty;
        var counts = _emotes.GroupBy(entry => entry.Emote.Name).Select(group => (Name: group.Key, Count: group.Sum(entry => entry.Times))).OrderByDescending(item => item.Count);
        _favorites = $"Most often: {string.Join(", ", counts.Take(3).Select(item => $"{item.Name} {item.Count}x"))}";
    }

    private void DrawEmoteTable()
    {
        _wasHovered = false;
        using var table = ImRaii.Table("##Emotes", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit);
        if (!table)
            return;

        var iconSize = ImGui.GetTextLineHeight();
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("From", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Emote", ImGuiTableColumnFlags.WidthFixed, iconSize + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(_longestEmote).X);
        ImGui.TableSetupColumn("Last", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("59 min ago").X);
        ImGui.TableSetupColumn("Times");
        ImGui.TableSetupColumn("##Reply");
        ImGui.TableHeadersRow();
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(_emotes.Length, iconSize + ImGui.GetStyle().CellPadding.Y * 2f);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; ++index)
                {
                    using var id = ImRaii.PushId(index);
                    DrawEmoteRow(_emotes[index], iconSize);
                }

            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }

        _wasHovered |= ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows);
    }

    private void DrawEmoteRow(EmoteEntry entry, float iconSize)
    {
        var person = TargeterWatch.Find(entry.Person);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled], person == null))
            ImGui.Selectable(entry.Person.Name, false, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap);

        if (ImGui.IsItemHovered())
            OnHovered(entry.Person, person, $"{entry.Person.Name}{(entry.Person.World.Length > 0 ? $" from {entry.Person.World}" : string.Empty)}\n"
                                            + (entry.Times > 1 ? $"{entry.Emote.Name} {entry.Times}x, {entry.First:T} to {entry.Last:T}" : $"{entry.Emote.Name}, {entry.Last:T}"),
                () => Emotes.Remove(entry));

        ImGui.TableNextColumn();
        ImGui.Image(Svc.Texture.GetFromGameIcon(new GameIconLookup(entry.Emote.Icon)).GetWrapOrEmpty().Handle, new Vector2(iconSize));
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.TextUnformatted(entry.Emote.Name);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(Describe(entry.Last));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(entry.Times.ToString(CultureInfo.CurrentCulture));
        ImGui.TableNextColumn();
        using (ImRaii.Disabled(person == null))
        using (ImRaii.PushFont(UiBuilder.IconFont))
            if (ImGui.SmallButton(FontAwesomeIcon.Reply.ToIconString()))
                EmoteReply.Use(entry);

        Im.Tooltip.OnHover(person == null ? $"{entry.Person.Name} is not near you anymore." : $"Use \"{entry.Emote.Name}\" on {entry.Person.Name}. This targets them.");
        // The effect shows who it is for the button, too.
        if (person != null && ImGui.IsItemHovered())
        {
            _wasHovered = true;
            _dellow.TargeterWatch.Highlight(person);
        }
    }

    private static string Describe(TargeterEntry entry)
        => entry.IsTargeting ? "now" : Describe(entry.Last);

    private static string Describe(DateTime time)
    {
        var passed = DateTime.Now - time;
        return passed.TotalMinutes < 1d ? $"{Math.Max((int)passed.TotalSeconds, 1)} s ago"
            : passed.TotalHours < 1d ? $"{(int)passed.TotalMinutes} min ago"
            : $"{(int)passed.TotalHours} h ago";
    }
}
