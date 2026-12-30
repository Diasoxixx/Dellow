using Dellow.Services.ModelViewer;

namespace Dellow.UI;

/// <summary> The window that makes a mod out of the modded poses and animations that the user chooses, for the 3D viewer. </summary>
internal sealed class PoseModExport(Dellow dellow)
{
    public const string ButtonText = "Export poses...";

    private const string PopupId = "Export poses##PoseModExport";

    private readonly HashSet<string> _chosen = new(StringComparer.OrdinalIgnoreCase);
    private readonly PopupReturn _return = new();
    private AnimationEntry[]? _animations;
    private IReadOnlyList<ModdedPose> _poses = [];
    private string _search = string.Empty;
    private string _modName = string.Empty;
    private string? _openLook;
    private bool _isWanted;

    /// <summary> Exports what was chosen. </summary>
    /// <param name="onCancelled"> Is called if the user closes the window for the file or folder. </param>
    public delegate void Exporter(string name, AnimationEntry[] animations, bool toFolder, Action onCancelled);

    /// <param name="animations"> Everything that the character can play. </param>
    /// <param name="shown"> The one that is shown now, which is chosen at first. </param>
    /// <param name="problem"> Why it does not work at the moment, or null. </param>
    public void DrawButton(AnimationEntry[] animations, AnimationEntry? shown, string? problem)
    {
        SetAnimations(animations);
        problem ??= _poses.Count == 0 ? "This look has no modded poses or animations." : null;
        if (AlbumUi.Button(ButtonText, FontAwesomeIcon.Running,
                problem ?? "Makes a mod for Penumbra with only the modded poses, emotes and dances that you choose, and their music and effects.",
                disabled: problem != null))
            Open(shown);
    }

    /// <summary> Opens the window the next time that it is drawn. </summary>
    public void Open(AnimationEntry? shown)
    {
        _isWanted = true;
        (_search, _modName) = (string.Empty, string.Empty);
        _chosen.Clear();
        if (shown is { IsModded: true })
            _chosen.Add(shown.PapPath);
    }

    /// <param name="look"> The name of the look. </param>
    /// <param name="key"> Changes when another look is shown. </param>
    public void Draw(string look, string? key, AnimationEntry[] animations, bool isExporting, Exporter export)
    {
        using var id = ImRaii.PushId("PoseModExport");
        SetAnimations(animations);
        if (_isWanted)
        {
            _openLook = key;
            ImGui.OpenPopup(PopupId);
        }

        _isWanted = false;
        _return.Open(PopupId);

        using var popup = ImRaii.Popup(PopupId);
        if (!popup)
            return;

        // Another look can be shown by now.
        if (_poses.Count == 0 || _openLook != key)
            ImGui.CloseCurrentPopup();
        else
            DrawChoices(look, isExporting, export);
    }

    private void SetAnimations(AnimationEntry[] animations)
    {
        if (_animations == animations)
            return;

        _animations = animations;
        _poses = AnimationModWriter.FindPoses(animations);
    }

    private void DrawChoices(string look, bool isExporting, Exporter export)
    {
        var width = 420f * ImGuiHelpers.GlobalScale;
        Im.Text("What the mod should have"u8);
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##Search", "Search for a pose, an emote...", ref _search, 100);

        var found = _poses.Where(pose => LookSearch.HasAllWords($"{pose.Name} {pose.Group}", _search)).ToArray();
        using (var list = ImRaii.Child("##Poses", new Vector2(width, ImGui.GetFrameHeightWithSpacing() * 11f), true))
        {
            if (list)
            {
                foreach (var group in found.GroupBy(pose => pose.Group))
                    DrawGroup(group.Key, group.ToArray());
                if (found.Length == 0)
                    Im.Text("Nothing is called like that."u8);
            }
        }

        var chosen = _poses.Where(IsChosen).ToArray();
        var usualName = $"{look} - {(chosen.Length == 1 ? chosen[0].Name : "animations")}";
        dellow.ModExport.DrawOption();
        dellow.ModExport.DrawName(ref _modName, usualName, width);

        var problem = isExporting ? "Another export is not done yet." : chosen.Length == 0 ? "Choose at least one first." : null;
        var countText = chosen.Length == 0 ? string.Empty : $"{chosen.Length} ";
        var isClicked = AlbumUi.Button(dellow.ModExport.IsDirect ? $"Add {countText}to Penumbra###SavePoses" : $"Save {countText}as a mod (.pmp)...###SavePoses",
            FontAwesomeIcon.FileExport,
            problem ?? "With more than one, each of them gets a switch in Penumbra. It works for characters of every race.", disabled: problem != null);
        ImGui.SameLine();
        var toFolder = dellow.ModExport.DrawFolderButton("Saves a mod (.pmp) with only these, without asking where.", problem, onFolderClosed: _return.Ask);
        if (!isClicked && !toFolder)
            return;

        export(ModExport.GetName(_modName, usualName), chosen.SelectMany(pose => pose.Animations).ToArray(), toFolder, _return.Ask);
        ImGui.CloseCurrentPopup();
    }

    private void DrawGroup(string name, ModdedPose[] poses)
    {
        const int allChosen = 0b11;
        const int someChosen = 0b01;

        using var id = ImRaii.PushId(name);
        var count = poses.Count(IsChosen);
        var state = count == 0 ? 0 : count == poses.Length ? allChosen : someChosen;
        if (ImGui.CheckboxFlags($"{name} ({(count == 0 ? string.Empty : $"{count} of ")}{poses.Length})###All", ref state, allChosen))
            foreach (var pose in poses)
                Choose(pose, state == allChosen);

        // Below the box of the whole group.
        using var indent = ImRaii.PushIndent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X, false);
        foreach (var pose in poses)
        {
            var isChosen = IsChosen(pose);
            if (ImGui.Checkbox($"{pose.Name}##{pose.Animations[0].PapPath}", ref isChosen))
                Choose(pose, isChosen);
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover(string.Join('\n', pose.Animations.Select(animation => animation.PapPath)));
        }
    }

    private bool IsChosen(ModdedPose pose)
        => pose.Animations.Any(animation => _chosen.Contains(animation.PapPath));

    private void Choose(ModdedPose pose, bool isWanted)
    {
        foreach (var animation in pose.Animations)
            if (isWanted)
                _chosen.Add(animation.PapPath);
            else
                _chosen.Remove(animation.PapPath);
    }
}
