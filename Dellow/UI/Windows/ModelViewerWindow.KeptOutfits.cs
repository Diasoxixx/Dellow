using System.Collections.Concurrent;
using Dellow.Common;
using Dellow.Services;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> The part of the Mix page that keeps outfits for later, without making a look of them. </summary>
public sealed partial class ModelViewerWindow
{
    private const string KeptOutfitsPopupId = "KeptOutfits";
    private const string OutfitJobsPopupId = "OutfitJobs";
    private const int MaximumOutfitRows = 10;

    private string _outfitName = string.Empty;
    private string _outfitSearch = string.Empty;
    private string? _lastPutOnOutfit;
    // The folders that were made of kept outfits since the plugin started.
    private readonly ConcurrentDictionary<string, KeptOutfit> _outfitFolders = new(StringComparer.OrdinalIgnoreCase);

    private void DrawKeptOutfits()
    {
        if (AlbumUi.IconButton(FontAwesomeIcon.Bookmark, "Keep this outfit for later, or go on with one that you kept"))
        {
            _outfitName = _labName;
            ImGui.OpenPopup(KeptOutfitsPopupId);
        }

        using var popup = ImRaii.Popup(KeptOutfitsPopupId);
        if (!popup)
            return;

        var outfits = _dellow.Configuration.KeptOutfits;
        var width = 320f * ImGuiHelpers.GlobalScale;
        DellowTheme.DrawTitle("Outfits for later");
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
        if (outfits.Count == 0)
            ImGui.TextDisabled("You do not keep any outfits yet.");
        else if ((DrawOutfitList(outfits, width) ?? DrawRandomOutfit(outfits, width)) is { } chosen)
        {
            WearKeptOutfit(chosen);
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.Separator();
        var name = _outfitName.Trim();
        var sameName = outfits.FindIndex(outfit => string.Equals(outfit.Name, name, StringComparison.OrdinalIgnoreCase));
        var current = _labCharacter == null || _labChoices.Count == 0 ? null : KeptOutfit.Create(name, _labCharacter.FullName, _labChoices);
        var same = current == null ? null : outfits.Find(current.HasSamePieces);
        var problem = current == null ? "Pick at least one piece first."
            // It is found again by the names of the looks in the album.
            : IsUnlisted(_labCharacter!.FullName) || _labChoices.Any(choice => choice.SnapshotPath is { } path && IsUnlisted(path))
                ? "Something is from a look of a friend that is not in your album. Add that look first, or save this as a new look."
            : same != null && same.Name == name ? "You keep this outfit already. Type another name to rename it."
            : name.Length == 0 ? "Type a name first."
            : same != null && sameName >= 0 && outfits[sameName] != same ? "Another outfit has this name."
            : null;
        var text = same != null ? "Rename" : sameName >= 0 ? "Replace" : "Keep";
        ImGui.SetNextItemWidth(width - AlbumUi.GetButtonWidth(text, null) - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##OutfitName", "Name of the outfit", ref _outfitName, 100);
        ImGui.SameLine();
        if (AlbumUi.Button(text, null, problem ?? (same != null ? $"Gives '{same.Name}' this name." : "Remembers which piece is from which look. This needs no space for files."),
                kind: AlbumButton.Primary, disabled: problem != null))
        {
            if (same != null)
            {
                _mainWindow.RenameOutfitJobs(same.Name, name);
                _dellow.SceneWindow.RenameOutfit(same.Name, name);
                same.Name = name;
            }
            else if (sameName >= 0)
                outfits[sameName] = current!;
            else
                outfits.Add(current!);
            outfits.Sort((first, second) => NaturalComparer.Instance.Compare(first.Name, second.Name));
            _dellow.Configuration.Save();
        }

        ImGui.TextDisabled("Dyes, body changes and pictures are only kept if you save it as a new look.");
    }

    /// <returns> The one that was clicked, or null. </returns>
    private KeptOutfit? DrawOutfitList(List<KeptOutfit> outfits, float width)
    {
        var rowHeight = ImGui.GetFrameHeight();
        KeptOutfit? clicked = null;
        KeptOutfit? removed = null;
        if (outfits.Count > MaximumOutfitRows)
        {
            ImGui.SetNextItemWidth(width);
            ImGui.InputTextWithHint("##OutfitSearch", "Search by name or look...", ref _outfitSearch, 100);
        }
        else
        {
            _outfitSearch = string.Empty;
        }

        var found = outfits.Index().Where(item => LookSearch.HasAllWords(DescribeOutfit(item.Item), _outfitSearch)).ToArray();
        if (found.Length == 0)
            ImGui.TextDisabled("No outfit fits to these words.");
        var wearer = _mainWindow.GetWearerName();
        using (var list = ImRaii.Child("##Outfits", new Vector2(width,
                   (rowHeight + ImGui.GetStyle().ItemSpacing.Y) * Math.Min(outfits.Count, MaximumOutfitRows)), false))
        {
            if (!list)
                return null;

            foreach (var (index, outfit) in found)
            {
                using var id = ImRaii.PushId(index);
                if (AlbumUi.IconButton(FontAwesomeIcon.Times, "Do not keep it anymore. Your looks stay as they are."))
                    removed = outfit;
                ImGui.SameLine();
                if (AlbumUi.IconButton(FontAwesomeIcon.Briefcase, "Wear it with a job or at a place...", _mainWindow.HasJob(outfit.Name) ? AlbumButton.Primary : AlbumButton.Normal))
                    ImGui.OpenPopup(OutfitJobsPopupId);
                using (var jobs = ImRaii.Popup(OutfitJobsPopupId))
                    if (jobs)
                        _mainWindow.DrawOutfitJobs(outfit.Name);
                ImGui.SameLine();
                if (wearer != null)
                {
                    var problem = _isSavingLab ? "Another outfit is being prepared..." : _mainWindow.IsLoadingSnapshot ? "Another look is being loaded..." : null;
                    if (AlbumUi.IconButton(FontAwesomeIcon.Download, problem ?? $"Put it on {wearer} right away. \"/dellow mix {outfit.Name}\" does the same.",
                            disabled: problem != null))
                        PutOnKeptOutfit(outfit);
                    ImGui.SameLine();
                }

                ImGui.AlignTextToFramePadding();
                if (ImGui.Selectable(AlbumUi.Shorten(outfit.Name, ImGui.GetContentRegionAvail().X), false, ImGuiSelectableFlags.DontClosePopups))
                    clicked = outfit;
                if (!ImGui.IsItemHovered())
                    continue;

                _mainWindow.PreviewCache.DrawTooltip(FindCharacter(outfit)?.FullName, DescribeOutfit(outfit));
            }
        }

        if (removed != null)
        {
            outfits.Remove(removed);
            _mainWindow.ForgetJobs(removed.Name);
            _dellow.Configuration.Save();
        }

        return clicked;
    }

    /// <returns> A random one if the button was pressed, or null. </returns>
    private KeptOutfit? DrawRandomOutfit(List<KeptOutfit> outfits, float width)
    {
        // The list is empty after the last one was removed.
        if (outfits.Count < 2 || !AlbumUi.Button("Surprise me", FontAwesomeIcon.Dice, "Puts on a random one of them.", new Vector2(width, 0f)))
            return null;

        // Not the one that is on already.
        var current = _labCharacter == null ? null : KeptOutfit.Create(string.Empty, _labCharacter.FullName, _labChoices);
        var others = outfits.Where(outfit => current?.HasSamePieces(outfit) != true).ToArray();
        return others.Length == 0 ? null : others[Random.Shared.Next(others.Length)];
    }

    private static string DescribeOutfit(KeptOutfit outfit)
        => $"{outfit.Name}\nWorn by {outfit.Character}\n" + string.Join('\n', MixParts.SelectMany(part => outfit.Pieces
            .Where(piece => piece.Key == part.Part).Select(piece => $"{part.Name}: {piece.Value ?? "nothing"}")));

    /// <summary> Someone else can wear it if its character is not in the album anymore. </summary>
    private void WearKeptOutfit(KeptOutfit outfit)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var character = FindCharacter(outfit) ?? _labCharacter;
        if (character == null)
        {
            Notify.Error($"The look '{outfit.Character}' is not in your album anymore. Choose who wears the outfit first.");
            return;
        }

        var choices = outfit.GetChoices(workingDirectory, character.FullName, out var missing);
        if (missing.Count > 0)
            WarnOfMissingLooks(missing);

        if (_labCharacter?.FullName == character.FullName)
        {
            if (!choices.SequenceEqual(_labChoices))
                ChangeLab(choices);
        }
        else
        {
            ForgetLab();
            OpenLab(character, choices);
            _labWidthChange = 0f;
        }

        _labName = GetFreeLabName(outfit.Name);
    }

    /// <summary> Puts a kept outfit on without the window, for the chat. </summary>
    /// <param name="name"> Its name or a part of that, or nothing for a random one. </param>
    internal void PutOnKeptOutfit(string name)
    {
        var outfits = _dellow.Configuration.KeptOutfits;
        if (outfits.Count == 0)
        {
            Notify.Error("You do not keep any outfits yet. The button with the bookmark on the Mix page does that.");
            return;
        }

        if (name.Length == 0)
        {
            // Not the same one twice in a row, and none whose character is gone if there are others.
            var others = outfits.Where(outfit => outfit.Name != _lastPutOnOutfit && FindCharacter(outfit) != null).ToArray();
            PutOnKeptOutfit(others.Length > 0 ? others[Random.Shared.Next(others.Length)] : outfits.Find(outfit => FindCharacter(outfit) != null) ?? outfits[0]);
            return;
        }

        var found = LookNames.Find(outfits.ConvertAll(outfit => outfit.Name), name);
        if (found.Count == 1)
            PutOnKeptOutfit(outfits.First(outfit => outfit.Name == found[0]));
        else
            Notify.Error(found.Count == 0 ? $"No outfit that you keep is called '{name}'."
                : $"Several outfits fit to '{name}':\n{string.Join('\n', found.Take(MaximumOutfitRows))}");
    }

    /// <summary> Whether the look that wears it is still there. </summary>
    internal bool CanPutOn(KeptOutfit outfit)
        => FindCharacter(outfit) != null;

    /// <param name="wear"> What to do with the look that was made of it, or null to put it on the chosen character. </param>
    internal void PutOnKeptOutfit(KeptOutfit outfit, Action<string>? wear = null)
    {
        if (_isSavingLab)
        {
            Notify.Warning("Another outfit is being prepared.");
            return;
        }

        if (!_mainWindow.CanWearNow())
            return;

        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        if (FindCharacter(outfit) is not { } character)
        {
            Notify.Error($"The look '{outfit.Character}' is not in your album anymore. Open the outfit on the Mix page to choose who wears it.");
            return;
        }

        var choices = outfit.GetChoices(workingDirectory, character.FullName, out var missing);
        if (missing.Count > 0)
            WarnOfMissingLooks(missing);
        var skeletons = _dellow.CreateSkeletonLibrary();
        _lastPutOnOutfit = outfit.Name;
        // Not the composer of the page, which keeps the steps of the outfit that is shown there.
        SpawnLab(outfit.Name, () => new OutfitLabComposer(GameRaceData.FromGame, _changedItemService).ComposeAsync(character.FullName, null, choices, skeletons), path =>
        {
            _outfitFolders[path] = outfit;
            (wear ?? _mainWindow.WearUnsavedLook)(path);
        });
    }

    /// <param name="name"> In the way that scenes and jobs write it. </param>
    internal KeptOutfit? FindKeptOutfit(string name)
        => _dellow.Configuration.KeptOutfits.Find(outfit =>
            string.Equals(JobLookNames.FromOutfit(outfit.Name), name, StringComparison.OrdinalIgnoreCase));

    /// <returns> The outfit that a folder was made of, in the way that scenes write it. Null for others, or if it is not kept anymore. </returns>
    internal string? GetOutfitOfFolder(string path)
        => _outfitFolders.TryGetValue(path, out var outfit) && _dellow.Configuration.KeptOutfits.Contains(outfit)
            ? JobLookNames.FromOutfit(outfit.Name)
            : null;

    /// <summary> The look that wears an outfit, for its photo. </summary>
    internal string? GetWearer(KeptOutfit outfit)
        => FindCharacter(outfit)?.FullName;

    /// <summary> Makes a look of an outfit for a scene. Can be called from any thread, and throws if that does not work. </summary>
    /// <param name="name"> In the way that scenes write it. </param>
    /// <returns> The folder of the look, which is not in the album. </returns>
    internal async Task<string> CreateOutfitLookAsync(string name)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var (outfit, character, choices, missing, skeletons) = await GameThread.RunAsync(() =>
        {
            var found = FindKeptOutfit(name) ?? throw new InvalidOperationException("You do not keep this outfit anymore.");
            var wearer = GetWearer(found) ?? throw new InvalidOperationException($"The look '{found.Character}' is not in your album anymore.");
            return (found, wearer, found.GetChoices(workingDirectory, wearer, out var gone), gone, _dellow.CreateSkeletonLibrary());
        }).ConfigureAwait(false);
        if (missing.Count > 0)
            WarnOfMissingLooks(missing);

        var look = await new OutfitLabComposer(GameRaceData.FromGame, _changedItemService).ComposeAsync(character, null, choices, skeletons)
            .ConfigureAwait(false);
        var path = SaveUnlistedLook(look, workingDirectory, outfit.Name, _ => { });
        _outfitFolders[path] = outfit;
        return path;
    }

    /// <summary> The look that wears it, or null if that is not in the album anymore. </summary>
    private Snapshot? FindCharacter(KeptOutfit outfit)
        => _mainWindow.Snapshots.Select(item => item.Value)
            .FirstOrDefault(look => string.Equals(look.Name, outfit.Character, StringComparison.OrdinalIgnoreCase));

    private static void WarnOfMissingLooks(IReadOnlyList<string> missing)
        => Notify.Warning($"The pieces of these looks are left out, because they are not in your album anymore: {string.Join(", ", missing)}");

    internal void RenameKeptOutfits(string oldName, string newName)
    {
        // All of them have to be looked at.
        if (_dellow.Configuration.KeptOutfits.Count(outfit => outfit.RenameLook(oldName, newName)) > 0)
            _dellow.Configuration.Save();
    }
}
