using Dellow.Common;
using Dellow.Services;
using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

public sealed partial class ModelViewerWindow
{
    private const string PoseExportPopupId = "Pose export##ModelViewer";
    private const int MaximumShownNameLength = 40;

    private string? _exportFolder;
    private bool _isExportingPose;
    // One for each place that opens it.
    private PoseModExport? _poseRowExport;
    private PoseModExport? _partPoseExport;

    private void DrawPoseExportButton()
    {
        if (UiHelpers.IconButton(FontAwesomeIcon.FileExport, _isExportingPose ? "Exporting..."
                : "Export this pose, all idle poses or the animation", disabled: _animator == null || _isExportingPose))
            ImGui.OpenPopup(PoseExportPopupId);

        _poseRowExport ??= new PoseModExport(_dellow);
        DrawPoseChoices(_poseRowExport);
        using var popup = ImRaii.Popup(PoseExportPopupId);
        if (!popup || _animator is not { } animator)
            return;

        var animation = _animation;
        var animationName = AlbumUi.Shorten(animation?.Name ?? "This animation", MaximumShownNameLength * ImGui.CalcTextSize("n").X);
        ImGui.TextDisabled("Poses");
        if (DrawExportItem("This pose (.pose)", "Exactly what you see at this moment, for Brio, Anamnesis or Ktisis."))
            ExportPose(animator);

        var idles = _animations.Where(entry => entry.Group == AnimationCatalog.PoseGroup).ToArray();
        if (DrawExportItem($"All {idles.Length} idle poses (.pose)", "One file for each way that this character stands, sits and lies down.",
                idles.Length == 0 ? "This character has no idle poses." : null))
            ExportIdlePoses(animator, idles);

        ImGui.Spacing();
        ImGui.TextDisabled("Animations");
        if (DrawExportItem($"{animationName} as a mod (.pmp)", "A mod for Penumbra with this animation. Its music and effects have switches. Works for characters of every race.",
                animation == null ? "Pick an animation first." : !animation.IsModded ? "This one is from the game, so there is nothing to make a mod of." : null))
            ExportMod(animator, $"{GetExportName()} - {animation!.Name}", [animation]);

        var modded = _animations.Where(entry => entry.IsModded).ToArray();
        if (DrawExportItem("All modded animations as a mod (.pmp)", "One mod for Penumbra with switches for each emote and pose that this character has from mods, and for their music and effects.",
                modded.Length == 0 ? "This character has no modded animations." : null))
            ExportMod(animator, $"{GetExportName()} - animations", modded);
        if (DrawExportItem("Choose modded poses and animations...", "Makes a mod with only the ones that you choose.",
                modded.Length == 0 ? "This character has no modded animations." : null))
            _poseRowExport.Open(animation);
        _dellow.ModExport.DrawOption("Mods go straight into Penumbra");

        if (DrawExportItem($"{animationName} for Blender (.glb)", "The bones of this character with their movement, 30 pictures per second. Without the model.",
                animation == null ? "Pick an animation first." : null))
            ExportFile("Export Animation", animation!.Name, ".glb", async path =>
            {
                var motion = await ReadPoseAsync(() => animator.ReadMotionAsync(animation)).ConfigureAwait(false);
                await WriteAsync(path, MotionFile.Write(motion)).ConfigureAwait(false);
            });

        if (DrawExportItem($"{animationName} as a game file (.pap)", "The file as the game uses it, for making mods.",
                animation == null ? "Pick an animation first." : null))
            ExportFile("Export Animation", animation!.Name, ".pap", path => WriteAsync(path, animator.ReadFile(animation)));
    }

    /// <summary> The button next to the one for parts. </summary>
    private void DrawPoseModButton()
    {
        _partPoseExport ??= new PoseModExport(_dellow);
        _partPoseExport.DrawButton(_animations, _animation, _isExportingPose ? "Another export is not done yet."
            : _animator != null ? null
            : _isOpeningAnimator || _isLoading ? "Looking for animations..." : "The animations of this look could not be read.");
        DrawPoseChoices(_partPoseExport);
    }

    private void DrawPoseChoices(PoseModExport choices)
        => choices.Draw(GetExportName(), _snapshotPath, _animator == null ? [] : _animations, _isExportingPose, (name, animations, toFolder, onCancelled) =>
        {
            if (_animator is { } animator)
                ExportMod(animator, name, animations, toFolder, onCancelled);
        });

    private static bool DrawExportItem(string text, string tooltip, string? problem = null)
    {
        bool isPicked;
        using (ImRaii.Disabled(problem != null))
            isPicked = ImGui.Selectable(text);
        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, problem ?? tooltip);
        return isPicked && problem == null;
    }

    private void ExportPose(CharacterAnimator animator)
    {
        // It goes on while the player looks for a folder.
        var pose = animator.GetPoseFile(_showsGamePicture && GameView.Duration > 0f ? GameView.Time : animator.Time);
        if (pose == null)
        {
            Notify.Error("The pose is not there yet.");
            return;
        }

        ExportFile("Export Pose", animator.PoseName ?? RestPoseName, ".pose", path => WriteAsync(path, Encoding.UTF8.GetBytes(pose.ToJson())));
    }

    private void ExportIdlePoses(CharacterAnimator animator, AnimationEntry[] idles)
    {
        var look = GetExportName();
        _dellow.FileDialogManager.OpenFolderDialog($"Where do you want to save the {idles.Length} poses?", (isChosen, folder) =>
        {
            if (!isChosen || string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return;

            _exportFolder = folder;
            RunExport(async () =>
            {
                var poses = await ReadPoseAsync(() => animator.ReadPosesAsync(idles)).ConfigureAwait(false);
                if (poses.Count == 0)
                    throw new InvalidDataException("None of the poses could be read.");

                // They stay together, and nothing that is there already gets lost.
                var target = GetFreeFolder(Path.Combine(folder, ModTarget.GetFileName($"{look} idle poses", "Idle poses")));
                Directory.CreateDirectory(target);
                foreach (var (name, pose) in poses)
                    await WriteAsync(ModTarget.GetFreeFile(target, ModTarget.GetFileName(name, "Pose"), ".pose"), Encoding.UTF8.GetBytes(pose.ToJson()))
                        .ConfigureAwait(false);
                return $"Saved {poses.Count} poses in '{Path.GetFileName(target)}'."
                       + (poses.Count < idles.Length ? $"\n{idles.Length - poses.Count} could not be read." : string.Empty);
            });
        }, _exportFolder);
    }

    private void ExportMod(CharacterAnimator animator, string name, AnimationEntry[] animations, bool toFolder = false, Action? onCancelled = null)
        => _dellow.ModExport.Choose("Export Animation", name, target =>
        {
            if (!RunExport(() => WriteModAsync(animator, target, animations)))
                target.Dispose();
        }, _exportFolder, toFolder, onCancelled: onCancelled);

    private static async Task<string> WriteModAsync(CharacterAnimator animator, ModTarget target, AnimationEntry[] animations)
    {
        using var file = target;
        var (count, missing) = await Task.Run(() => animator.WriteMod(target.Path, animations)).ConfigureAwait(false);
        var text = await target.CompleteAsync().ConfigureAwait(false);
        if (count > 1)
            text += $" It has {count} emotes and poses.";
        return missing > 0 ? $"{text}\n{missing} file(s) of it are missing in this look." : text;
    }

    private void ExportFile(string title, string name, string extension, Func<string, Task> write)
        => ChooseExportFile(title, name, extension, path => RunExport(async () =>
        {
            await Task.Run(() => write(path)).ConfigureAwait(false);
            return $"Exported '{Path.GetFileName(path)}'.";
        }));

    private void ChooseExportFile(string title, string name, string extension, Action<string> export)
        => _dellow.FileDialogManager.SaveFileDialog(title, extension, ModTarget.GetFileName($"{GetExportName()} - {name}", "Export") + extension,
            extension, (isChosen, path) =>
            {
                if (!isChosen || string.IsNullOrEmpty(path))
                    return;

                _exportFolder = Path.GetDirectoryName(path);
                export(path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? path : path + extension);
            }, _exportFolder);

    private string GetExportName()
        => GetSnapshot() is { } snapshot ? MainWindow.GetExportName(snapshot) : "Character";

    /// <param name="export"> Says what to tell the player afterwards. </param>
    /// <returns> Whether it was started. </returns>
    private bool RunExport(Func<Task<string>> export)
    {
        if (_isExportingPose)
        {
            Notify.Warning("Another export is not done yet. Try it again when that is done.");
            return false;
        }

        _isExportingPose = true;
        _dellow.ExecuteTrackedTask("Exporting animation", async _ =>
        {
            try
            {
                Notify.Success(await export().ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The export failed: {ex}");
                Notify.Error($"The export did not work.\n{ex.Message}");
            }
            finally
            {
                _dellow.QueueAction(() => _isExportingPose = false);
            }
        });
        return true;
    }

    /// <summary> Reading poses uses the code of the game, which has to be noted down before. </summary>
    private async Task<T> ReadPoseAsync<T>(Func<Task<T>> read)
    {
        await Svc.Framework.RunOnFrameworkThread(BeginPose).ConfigureAwait(false);
        try
        {
            return await read().ConfigureAwait(false);
        }
        finally
        {
            await Svc.Framework.RunOnFrameworkThread(() => FinishPose(false)).ConfigureAwait(false);
        }
    }

    private static string GetFreeFolder(string path)
    {
        var result = path;
        for (var number = 2; Directory.Exists(result) || File.Exists(result); ++number)
            result = $"{path} ({number})";
        return result;
    }

    private static async Task WriteAsync(string path, byte[] data)
    {
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(path);
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, data).ConfigureAwait(false);
            AtomicFileUtil.Complete(temporaryPath, path);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }
}
