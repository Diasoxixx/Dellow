using Dellow.Services;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows only the looks that are in the album more than once. </summary>
public partial class MainWindow
{
    private const string DoublesText = "In the album twice";

    private bool _showsOnlyDoubles;
    private bool _isReadingDoubles;
    private object? _comparedSnapshots;
    private IReadOnlyDictionary<string, int> _doubles = new Dictionary<string, int>();
    // Reading all looks takes a moment, so only those that changed are read again. Only used by one task at a time.
    private readonly Dictionary<string, (DateTime ModifiedUtc, string? Key)> _lookKeys = new(StringComparer.OrdinalIgnoreCase);

    private bool IsShownAsDouble(Snapshot look)
        => !_showsOnlyDoubles || _doubles.ContainsKey(look.FullName);

    private void UpdateDoubles()
    {
        if (!_showsOnlyDoubles || _isReadingDoubles || ReferenceEquals(_comparedSnapshots, _snapshotList))
            return;

        _isReadingDoubles = true;
        var list = _snapshotList;
        var looks = Array.ConvertAll(list, item => item.Value);
        _dellow.ExecuteBackgroundTask(async () =>
        {
            IReadOnlyDictionary<string, int>? found = null;
            try
            {
                var keys = new List<(string Path, string? Key)>();
                foreach (var look in looks)
                {
                    if (!_lookKeys.TryGetValue(look.FullName, out var known) || known.ModifiedUtc != look.ModifiedUtc)
                        _lookKeys[look.FullName] = known = (look.ModifiedUtc, await LookDoubles.GetKeyAsync(look.FullName).ConfigureAwait(false));
                    keys.Add((look.FullName, known.Key));
                }

                found = LookDoubles.Group(keys);
            }
            finally
            {
                _dellow.QueueAction(() =>
                {
                    // Also after a problem, so that it is not tried again in every frame.
                    _comparedSnapshots = list;
                    _isReadingDoubles = false;
                    _doubles = found ?? _doubles;
                });
            }
        });
    }

    /// <summary> The button above the album while it only shows doubles. </summary>
    private void DrawExtraLooksButton(IReadOnlyList<Snapshot> looks)
    {
        if (!AlbumUi.Button("Choose the extra ones", FontAwesomeIcon.CheckDouble,
                "Chooses all but one of each, so that you can delete them together on the right. Nothing is deleted yet.\n"
                + "The one that stays is a favorite, or one that a job, place, scene or kept outfit uses, or that has a note, or that you wore last.",
                new Vector2(ImGui.GetContentRegionAvail().X, 0f)))
            return;

        OpenAlbumLook(_chosenLooks.Choose(looks.GroupBy(look => _doubles[look.FullName]).SelectMany(group => group
            .OrderByDescending(look => IsFavorite(look.Name)).ThenByDescending(IsUsedElsewhere).ThenByDescending(look => look.Note.Length > 0)
            .ThenByDescending(LookWearTimes.Get).ThenBy(look => look.CreatedUtc).Skip(1)).Select(look => look.FullName)));
    }

    /// <summary> Whether something would miss this look. </summary>
    private bool IsUsedElsewhere(Snapshot look)
    {
        var configuration = _dellow.Configuration;
        return configuration.JobLooks.Values.Any(names => JobLookNames.Contains(names, look.Name))
               || configuration.GroupScenes.Exists(scene => scene.Entries.Exists(entry => entry.LookNames.Contains(look.Name, StringComparer.OrdinalIgnoreCase)))
               || configuration.KeptOutfits.Exists(outfit => outfit.Uses(look.Name));
    }

    private void DrawDoublesFilter(float width)
    {
        if (ImGui.Selectable(DoublesText, _showsOnlyDoubles, ImGuiSelectableFlags.None, new Vector2(width, 0f)))
            (_showsOnlyDoubles, _albumPhotoPage) = (!_showsOnlyDoubles, 0);
        Im.Tooltip.OnHover("Looks whose newest versions have the same character, clothes, dyes, mods and Customize+, next to each other.\n"
                           + "Weapons and older versions can be different, so look at those before you delete one.");
    }
}
