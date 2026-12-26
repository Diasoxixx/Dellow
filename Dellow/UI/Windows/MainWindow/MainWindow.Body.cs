using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using ECommons.GameHelpers;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string OwnBodyName = "My character now";

    private static readonly (EquipSlot Slot, string Name)[] BodyPageSlots =
        [(EquipSlot.Body, "Top"), (EquipSlot.Hands, "Gloves"), (EquipSlot.Legs, "Legs"), (EquipSlot.Feet, "Shoes")];

    // The look that the body is compared with, or null for the own character.
    private string? _bodyWearerPath;
    private LookBody? _ownBody;
    private bool _isReadingOwnBody;
    private string? _ownBodyProblem;

    private void OpenBodyPage()
    {
        _lookPage = LookPage.Body;
        // The own character may have changed since the last time.
        ReadOwnBody();
    }

    /// <summary> Shows for which body each piece of a look is made, and how it goes with another body. </summary>
    private void DrawBodyPage(Snapshot snapshot)
    {
        // It can be gone or have another name.
        if (_bodyWearerPath != null && !Array.Exists(_snapshotList, item => item.Value.FullName == _bodyWearerPath))
            _bodyWearerPath = null;

        DrawBodyWearerCombo("Compare with");
        ImGui.Spacing();
        if (_dellow.LookBodies.GetProblem(snapshot.FullName) is { } problem)
        {
            AlbumUi.DrawMessage($"The gear of this look could not be read.\n{problem}");
            return;
        }

        if (_dellow.LookBodies.Get(snapshot.FullName) is not { } body)
        {
            UiHelpers.DrawLoadingText("Reading the gear...");
            return;
        }

        var wearer = _bodyWearerPath is { } path ? _dellow.LookBodies.Get(path) : _ownBody;
        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted($"This look is made for {body.Description}.");
        if (wearer != null)
            ImGui.TextUnformatted($"{(_bodyWearerPath is { } name ? Path.GetFileName(name) : "Your character")} has {wearer.Description}.");
        else if ((_bodyWearerPath is { } other ? _dellow.LookBodies.GetProblem(other) : _ownBodyProblem) is { } wearerProblem)
            ImGui.TextDisabled(wearerProblem);
        else
            UiHelpers.DrawLoadingText("Reading the body...");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        DrawBodyPieces(body, wearer);

        ImGui.Spacing();
        DrawBodyButtons(snapshot, body, wearer);
        ImGui.Spacing();
        AlbumUi.DrawMessage("Fits: made for the same body and size.\n"
                            + "Close: related bodies or another size. Small gaps at the waist, wrists or ankles are possible.\n"
                            + "Won't fit: another body. Expect visible seams or wrong skin.\n"
                            + "This page only tells you. The buttons open the 3D viewer, and the look only changes when you save it there.");
    }

    private void DrawBodyButtons(Snapshot snapshot, LookBody body, LookBody? wearer)
    {
        var problem = BodyChoices.GetChangeProblem(body);
        if (AlbumUi.Button("Change body or size...", FontAwesomeIcon.Child,
                problem ?? "Reshape the gear for another size or another body mod. You see the result in 3D before you save it.",
                disabled: problem != null))
            _dellow.ModelViewerWindow.ShowBody(snapshot.FullName);

        var width = AlbumUi.GetButtonWidth("Make it fit...", FontAwesomeIcon.Magic);
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < width)
            ImGui.NewLine();
        var name = _bodyWearerPath is { } path ? Path.GetFileName(path) : "your character";
        problem = wearer == null ? "The body to compare with is not known yet." : BodyChoices.GetFitProblem(body, wearer);
        if (AlbumUi.Button("Make it fit...", FontAwesomeIcon.Magic,
                problem ?? $"Opens the same choices, already set to the body of {name}.", disabled: problem != null))
            _dellow.ModelViewerWindow.ShowBody(snapshot.FullName, wearer, name);
    }

    private void DrawBodyWearerCombo(string label)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(label);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        using (var combo = ImRaii.Combo("##BodyWearer", _bodyWearerPath is { } path ? Path.GetFileName(path) : OwnBodyName,
                   ImGuiComboFlags.HeightLarge))
        {
            if (combo)
            {
                if (ImGui.Selectable(OwnBodyName, _bodyWearerPath == null))
                    _bodyWearerPath = null;
                foreach (var (index, item) in _snapshotList.Index())
                {
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(item.Value.Name, item.Value.FullName == _bodyWearerPath))
                        _bodyWearerPath = item.Value.FullName;
                }
            }
        }

        ImGui.SameLine();
        if (!AlbumUi.IconButton(FontAwesomeIcon.Sync,
                "Read everything again, for example after you changed clothes or installed another body mod."))
            return;

        _dellow.LookBodies.Clear();
        ReadOwnBody();
    }

    private static void DrawBodyPieces(LookBody body, LookBody? wearer)
    {
        using var table = ImRaii.Table("BodyPieces", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;

        ImGui.TableSetupColumn("Piece", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Made for", ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn("Match", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Can't tell").X + ImGui.GetStyle().CellPadding.X * 2f);
        ImGui.TableHeadersRow();
        foreach (var (slot, name) in BodyPageSlots)
        {
            var piece = body.Pieces.GetValueOrDefault(slot);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);
            if (piece != null)
                Im.Tooltip.OnHover(piece.PieceName);
            ImGui.TableNextColumn();
            ImGui.PushTextWrapPos(0f);
            if (piece is { HasSkin: true })
                ImGui.TextUnformatted(piece.Description);
            else
                ImGui.TextDisabled(piece?.Description ?? "Nothing is worn here");
            ImGui.PopTextWrapPos();
            ImGui.TableNextColumn();
            if (piece != null && wearer != null)
                BodyMatchUi.DrawLabel(BodyMatch.Compare(piece, wearer));
        }
    }

    /// <summary> Says in the quick mix how the outfit goes with the character, before it is made. </summary>
    private void DrawMixBodyMatch(Snapshot? outfit, Snapshot? character, float width)
    {
        if (outfit == null || character == null || outfit.FullName == character.FullName || (_mixParts & BodyMatchUi.Parts) == 0
            || _dellow.LookBodies.Get(character.FullName) is not { } wearer
            || _dellow.LookBodies.Get(outfit.FullName) is not { } body || BodyMatchUi.Compare(body, wearer, _mixParts) is not { } match)
            return;

        ImGui.TextDisabled("Body:");
        ImGui.SameLine();
        BodyMatchUi.DrawLabel(match);
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width))
            Im.TextWrapped(match.Reason);
    }

    private void ReadOwnBody()
    {
        if (_isReadingOwnBody)
            return;

        // The last one is still better than nothing.
        if (PluginUtil.IsInGpose())
        {
            _ownBodyProblem = "Your own body cannot be read in GPose. Leave it and press the button with the two arrows, or choose one of your looks.";
            return;
        }

        if (Player.Object is not { } player)
        {
            _ownBody = null;
            _ownBodyProblem = "You are not logged in. Choose one of your looks to compare with.";
            return;
        }

        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        var read = _dellow.LookBodies.CreateReader();
        _isReadingOwnBody = true;
        _ownBodyProblem = null;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            LookBody? body = null;
            string? problem = null;
            try
            {
                if (await _snapshotFileService.ReadUnsavedLookAsync(player, true, folder).ConfigureAwait(false) is { } path)
                    body = await read(path).ConfigureAwait(false);
                else
                    problem = "Your own body could not be read.";
            }
            catch (Exception ex)
            {
                PluginLog.Error($"The body of the own character could not be read: {ex}");
                problem = $"Your own body could not be read.\n{ex.Message}";
            }
            finally
            {
                DeleteUnsavedLook(folder);
            }

            _dellow.QueueAction(() => (_isReadingOwnBody, _ownBody, _ownBodyProblem) = (false, body, problem));
        });
    }
}
