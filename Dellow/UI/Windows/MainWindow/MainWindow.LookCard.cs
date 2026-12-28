using System.Text.RegularExpressions;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Services.LookCards;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Lumina.Excel.Sheets;

namespace Dellow.UI.Windows;

/// <summary> Makes a picture with everything about a look, to post or send. </summary>
public partial class MainWindow
{
    private const int MaximumCardTitle = 80;

    /// <summary> Everything that changes what is on the card. </summary>
    private sealed record CardContent(string SnapshotPath, string? Glamourer, ModSearchResult Mods, string PhotoFile, DateTime PhotoTime, string Title,
        bool HasRace, bool HasGear, bool HasMods, string Note, LookCardStyle Style);

    /// <param name="Photos"> The photo of the look or version, and then those from around it. </param>
    private sealed record CardPhotos(string SnapshotPath, GlamourerHistoryEntry? Version, (string File, DateTime Time)[] Photos, long ReadAt);

    private const long CardPhotosLifetimeMs = 1_000;

    private CardPhotos? _cardPhotos;
    private bool _isReadingCardPhotos;
    private CardContent? _cardContent;
    private IDalamudTextureWrap? _cardPicture;
    private string? _cardError;
    private bool _isDrawingCard;
    private string _cardTitlePath = string.Empty;
    private string _cardTitle = string.Empty;
    // Zero is the photo of the look, and the others are from around it.
    private int _cardSide;
    // Stays for the next cards, since it is often the same.
    private string _cardNote = string.Empty;
    private bool _cardHasRace = true;
    private bool _cardHasGear = true;
    private bool _cardHasMods = true;

    private void DrawLookCard(Snapshot snapshot)
    {
        if (!DrawLookVersionSelection("Select a look to make its card."))
            return;

        if (_pmpChangedItems != null && !ReferenceEquals(_modSearchItems, _pmpChangedItems))
            SearchMods();
        // Without any mods there is still the gear.
        var mods = _pmpChangedItems != null ? _modSearchResult : ModSearchResult.Empty;
        if (_cardTitlePath != snapshot.FullName)
        {
            _cardTitlePath = snapshot.FullName;
            _cardTitle = GetCardTitle(snapshot);
            _cardSide = 0;
        }

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        ImGui.InputTextWithHint("##CardTitle", "Title of the card", ref _cardTitle, MaximumCardTitle);
        var styleWidth = 110f * ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - styleWidth - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##CardNote", "Your own line of text", ref _cardNote, MaximumCardTitle);
        ImGui.SameLine();
        DrawCardStyle(styleWidth);
        ImGui.Checkbox("Race", ref _cardHasRace);
        ImGui.SameLine();
        ImGui.Checkbox("Gear and dyes", ref _cardHasGear);
        ImGui.SameLine();
        ImGui.Checkbox("Mods", ref _cardHasMods);
        // Until then, the card does not list them.
        var isSearching = _cardHasMods && (_pmpIsBuilding || _modSearch != null);
        if (isSearching)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Searching mods...");
        }

        var title = _cardTitle.Trim();
        // They are only not known for a moment after another look was opened.
        var photos = GetCardPhotos(snapshot.FullName);
        var photoCount = photos?.Length ?? 0;
        _cardSide = Math.Clamp(_cardSide, 0, Math.Max(photoCount - 1, 0));
        var (photo, photoTime) = photos?[_cardSide] ?? (SnapshotPaths.From(snapshot.FullName).PreviewFile, default);
        if (photoCount > 1)
        {
            ImGui.SameLine();
            if (AlbumUi.Button($"Photo {_cardSide + 1} of {photoCount}###CardSide", FontAwesomeIcon.Sync, "Shows the look from another side on the card."))
                _cardSide = (_cardSide + 1) % photoCount;
        }

        var content = new CardContent(snapshot.FullName, PmpSelectedGlamourerBase64, mods,
            photo, photoTime, title, _cardHasRace, _cardHasGear, _cardHasMods,
            _cardNote.Trim(), _dellow.Configuration.LookCardStyle);
        // Not for every letter, only when the last one is finished.
        if (photos != null && !_isDrawingCard && !IsSame(content, _cardContent))
            MakeCard(content);

        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing;
        var height = 34f * scale;
        var area = ImGui.GetContentRegionAvail();
        var size = new Vector2(area.X, Math.Max(60f * scale, area.Y - height * 2f - spacing.Y * 3f));
        // The card of another look would be confusing while the new one is drawn.
        var picture = _cardContent?.SnapshotPath == snapshot.FullName ? _cardPicture : null;
        if (picture == null)
        {
            var start = ImGui.GetCursorPos();
            if (_cardError != null)
                AlbumUi.DrawMessage($"The card could not be made. {_cardError}");
            else
                UiHelpers.DrawLoadingText("Making the card...");
            ImGui.SetCursorPos(start + new Vector2(0f, size.Y + spacing.Y));
        }
        else
        {
            AlbumUi.DrawPicture(picture, ImGui.GetCursorScreenPos(), size, showsAll: true);
            ImGui.Dummy(size);
        }

        var isReady = picture != null && photos != null && !_isDrawingCard && !isSearching;
        var half = new Vector2((area.X - spacing.X) / 2f, height);
        const string searching = "Wait until the mods are found, so that they are on the card.";
        if (AlbumUi.Button("Copy", FontAwesomeIcon.Copy, isSearching ? searching : "Copy the picture, so that you can paste it into a chat.", half,
                AlbumButton.Primary, !isReady))
            FinishCard("copy", picture!, async card =>
            {
                await Svc.TextureReadback.CopyToClipboardAsync(card, "Look card", true).ConfigureAwait(false);
                return "The card was copied. You can paste it now.";
            });

        var folder = PhotoFiles.GetFolder(_dellow.Configuration.Photo);
        ImGui.SameLine();
        if (AlbumUi.Button("Save", FontAwesomeIcon.Save, isSearching ? searching : $"Save it as a picture in {folder}", half, disabled: !isReady))
        {
            var name = title.Length > 0 ? $"{title} card" : "Look card";
            var isSmall = _dellow.Configuration.Photo.SavesSmallFiles;
            FinishCard("save", picture!, async card =>
                $"The card was saved.\n{await PhotoFiles.SaveAsync(folder, name, Task.FromResult(card.CreateWrapSharingLowLevelResource()), isSmall).ConfigureAwait(false)}");
        }

        if (AlbumUi.Button("Copy as text", FontAwesomeIcon.AlignLeft,
                isSearching ? searching : "Copy what is on the card as text, with links to the pages of the mods.", half, disabled: isSearching))
            CopyCardText(content);
        ImGui.SameLine();
        if (AlbumUi.Button("Open the folder", FontAwesomeIcon.FolderOpen, folder, half, disabled: !KnownFolders.Exists(folder, false)))
            Util.OpenLink(folder);
    }

    /// <summary> Reads them in the background again and again, because the disk could need seconds to wake up. </summary>
    /// <returns> At least one, which does not have to be there. Null if they are not known yet. </returns>
    private (string File, DateTime Time)[]? GetCardPhotos(string snapshotPath)
    {
        var version = _pmpHistoryCombo.Selection;
        var known = _cardPhotos is { } last && last.SnapshotPath == snapshotPath && last.Version == version ? last : null;
        if (_isReadingCardPhotos || (known != null && Environment.TickCount64 - known.ReadAt < CardPhotosLifetimeMs))
            return known?.Photos;

        _isReadingCardPhotos = true;
        var isNewest = version == _glamourerHistory.Entries.LastOrDefault();
        _dellow.ExecuteBackgroundTask(() =>
        {
            (string, DateTime)[] photos;
            try
            {
                photos = FindCardPhotos(snapshotPath, version, isNewest);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not find the photos of '{snapshotPath}': {ex.Message}");
                photos = [(SnapshotPaths.From(snapshotPath).PreviewFile, default)];
            }

            _dellow.QueueAction(() => (_cardPhotos, _isReadingCardPhotos) =
                (new CardPhotos(snapshotPath, version, photos, Environment.TickCount64), false));
            return Task.CompletedTask;
        });
        return known?.Photos;
    }

    /// <summary> An older version has its own photo, if there is one. The photo of the look shows the newest version. </summary>
    private static (string File, DateTime Time)[] FindCardPhotos(string snapshotPath, GlamourerHistoryEntry? version, bool isNewest)
    {
        var folder = version != null && (!isNewest || !File.Exists(SnapshotPaths.From(snapshotPath).PreviewFile))
                                     && LookVersionPhotos.Exists(snapshotPath, version)
            ? LookVersionPhotos.GetFolder(snapshotPath, version)
            : snapshotPath;
        return new[] { folder }.Concat(LookSidePhotos.Find(folder)).Select(item => SnapshotPaths.From(item).PreviewFile)
            .Select(file => (file, File.GetLastWriteTimeUtc(file))).ToArray();
    }

    private void CopyCardText(CardContent content)
        => _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                var text = LookCardText.Create(await ReadCardAsync(content).ConfigureAwait(false), content.Mods);
                _dellow.QueueAction(() =>
                {
                    ImGui.SetClipboardText(text);
                    Notify.Success("The text was copied. You can paste it now.");
                });
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not write the card of '{content.SnapshotPath}' as text: {ex}");
                Notify.Error($"Could not copy the text.\n{ex.Message}");
            }
        });

    private void DrawCardStyle(float width)
    {
        ImGui.SetNextItemWidth(width);
        var current = _dellow.Configuration.LookCardStyle;
        using var combo = ImRaii.Combo("##CardStyle", current.ToString());
        if (!combo)
        {
            Im.Tooltip.OnHover("The colors of the card.");
            return;
        }

        foreach (var style in Enum.GetValues<LookCardStyle>())
        {
            if (!ImGui.Selectable(style.ToString(), style == current) || style == current)
                continue;

            _dellow.Configuration.LookCardStyle = style;
            _dellow.Configuration.Save();
        }
    }

    /// <summary> The names of players do not belong on something that is made to be posted, unless somebody writes them there. </summary>
    private string GetCardTitle(Snapshot snapshot)
        => NamesPlayer(snapshot.Name, _selectedSnapshotInfo?.SourceActor) ? "My look" : snapshot.Name;

    /// <param name="actor"> Who the look was saved from. </param>
    private static bool NamesPlayer(string lookName, string? actor)
    {
        actor = actor?.Split('@')[0].Trim() ?? string.Empty;
        return lookName.Contains('@') || (actor.Length > 0 && lookName.Contains(actor, StringComparison.OrdinalIgnoreCase))
               || HasNamePart(lookName, actor);
    }

    /// <summary> Whether the first or the last name is in there as a word of its own. </summary>
    private static bool HasNamePart(string text, string actor)
        => actor.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => Regex.IsMatch(text, $@"(?<!\p{{L}}){Regex.Escape(part)}(?!\p{{L}})", RegexOptions.IgnoreCase));

    private static bool IsSame(CardContent content, CardContent? other)
        // Comparing all mods in every frame would take long.
        => other != null && ReferenceEquals(content.Mods, other.Mods) && content with { Mods = ModSearchResult.Empty } == other with { Mods = ModSearchResult.Empty };

    private void MakeCard(CardContent content)
    {
        var isOther = _cardContent?.SnapshotPath != content.SnapshotPath;
        _cardContent = content;
        _cardError = null;
        _isDrawingCard = true;
        if (isOther)
            ReplaceCardPicture(null);

        _dellow.ExecuteBackgroundTask(async () =>
        {
            IDalamudTextureWrap? picture = null;
            string? error = null;
            try
            {
                var drawn = LookCardRenderer.Draw(await ReadCardAsync(content).ConfigureAwait(false));
                picture = await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Bgra32(drawn.Width, drawn.Height), drawn.Pixels, "Dellow.LookCard")
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                PluginLog.Error($"Could not make the card of '{content.SnapshotPath}': {ex}");
            }

            _dellow.QueueAction(() =>
            {
                _isDrawingCard = false;
                _cardError = error;
                ReplaceCardPicture(picture);
            });
        });
    }

    private async Task<LookCard> ReadCardAsync(CardContent content)
    {
        var pieces = Array.Empty<LookCardPiece>() as IReadOnlyList<LookCardPiece>;
        if (content.HasGear && GlamourerDesignUtil.TryDecodeDesignJson(content.Glamourer, out var design) && design != null)
        {
            var worn = await _snapshotChangedItemService.GetWornItemsAsync(content.Glamourer).ConfigureAwait(false);
            pieces = LookCardReader.GetPieces(design, worn, FindDye);
        }

        var race = content.HasRace && content.Glamourer != null
                   && SnapshotRaceConverter.TryGetRace(content.Glamourer, out var clan, out var female)
            ? GetRaceName(clan, female)
            : string.Empty;
        return new LookCard(content.Title, race, File.Exists(content.PhotoFile) ? content.PhotoFile : null, pieces,
            content.HasMods ? LookCardReader.GetMods(content.Mods) : []) { Note = content.Note, Style = content.Style };
    }

    private static LookCardDye? FindDye(uint id)
    {
        if (Svc.Data.GetExcelSheet<Stain>().GetRowOrDefault(id) is not { } stain || stain.Name.ExtractText() is not { Length: > 0 } name)
            return null;

        var color = stain.Color;
        return new LookCardDye(name, new Vector3((color >> 16) & 0xFF, (color >> 8) & 0xFF, color & 0xFF) / 255f);
    }

    /// <param name="finish"> Does something with the picture and returns what to tell the player. </param>
    private void FinishCard(string name, IDalamudTextureWrap picture, Func<IDalamudTextureWrap, Task<string>> finish)
    {
        // The card can be drawn again meanwhile.
        var card = picture.CreateWrapSharingLowLevelResource();
        _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                using (card)
                    Notify.Success(await finish(card).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not {name} the card: {ex}");
                Notify.Error($"Could not {name} the card.\n{ex.Message}");
            }
        });
    }

    private void ReplaceCardPicture(IDalamudTextureWrap? picture)
    {
        var old = _cardPicture;
        _cardPicture = picture;
        // This frame may still show it.
        if (old != null)
            _dellow.QueueAction(old.Dispose);
    }
}
