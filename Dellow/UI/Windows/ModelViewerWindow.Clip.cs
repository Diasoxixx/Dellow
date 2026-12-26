using System.Diagnostics;
using System.Threading;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using TerraFX.Interop.DirectX;

namespace Dellow.UI.Windows;

/// <summary> Records what is shown in 3D as a moving picture. </summary>
public sealed partial class ModelViewerWindow
{
    private const string ClipButtonText = "Clip";
    // To each side. The front stays visible.
    private const float SwingAngle = MathF.PI * 0.3f;
    private const string ClipPopupId = "New clip##ModelViewer";
    // Moving pictures only know hundredths of a second. This is about 17 pictures in a second.
    private const int HundredthsPerPicture = 6;
    private const int MillisecondsPerPicture = HundredthsPerPicture * 10;
    // Slower than this is not worth it. The clip then plays a bit faster than what was recorded.
    private const int LongestPicture = 50;
    // Each one is some megabytes. The recording waits if the computer cannot write them fast enough.
    private const int MaximumWaiting = 12;

    /// <summary> A clip that is being recorded. </summary>
    /// <param name="turns"> Whether the camera moves. </param>
    /// <param name="swings"> Whether it goes to both sides and back, and not around once. </param>
    private sealed class ClipRecording(string? path, bool turns, bool swings, float yaw, int count, int width, int height, ClipWriter writer)
    {
        public string? Path { get; } = path;
        public bool Turns { get; } = turns;
        public float Yaw { get; } = yaw;
        public int Count { get; } = count;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public ClipWriter Writer { get; } = writer;

        /// <summary> How many pictures were taken. </summary>
        public int Taken { get; set; }

        public Stopwatch Time { get; } = Stopwatch.StartNew();
        public long FirstPicture { get; set; }
        public long LastPicture { get; set; }

        /// <summary> Where the camera is for the next picture. The last one leads to the first one again. </summary>
        public float NextYaw
        {
            get
            {
                var way = MathF.PI * 2f * Taken / Count;
                return (Yaw + (swings ? MathF.Sin(way) * SwingAngle : way)) % (MathF.PI * 2f);
            }
        }

        /// <summary> A movement ends on time, also if the game was too slow for all pictures. </summary>
        public float Progress
            => Turns ? Taken / (float)Count
                : Taken == 0 ? 0f : (Time.ElapsedMilliseconds - FirstPicture) / (float)(Count * MillisecondsPerPicture);
    }

    private ClipRecording? _clip;

    private void DrawClipButton(Vector2 topLeft, Vector2 area)
    {
        var margin = 8f * ImGuiHelpers.GlobalScale;
        var size = new Vector2(AlbumUi.GetButtonWidth(ClipButtonText, FontAwesomeIcon.Video), ImGui.GetFrameHeight());
        // The other two buttons are in the same row.
        var others = AlbumUi.GetButtonWidth(PhotoButtonText, FontAwesomeIcon.Camera) + AlbumUi.GetButtonWidth(PhotoToolsText, FontAwesomeIcon.SlidersH);
        if (area.X < size.X + others + margin * 4f || area.Y < size.Y + margin * 2f)
            return;

        ImGui.SetCursorScreenPos(topLeft + new Vector2(area.X - others - size.X - margin * 3f, margin));
        if (AlbumUi.Button(ClipButtonText, FontAwesomeIcon.Video, "Record a moving picture (GIF) of what you see here.", size,
                disabled: _needsDrawing))
            ImGui.OpenPopup(ClipPopupId);
        ImGui.SetNextWindowPos(ImGui.GetItemRectMin() with { Y = ImGui.GetItemRectMax().Y + margin / 2f }, ImGuiCond.Appearing);
        DrawClipPopup();
    }

    private void DrawClipPopup()
    {
        using var popup = ImRaii.Popup(ClipPopupId);
        if (!popup)
            return;

        var preferences = _dellow.Configuration.Photo;
        var width = 260f * ImGuiHelpers.GlobalScale;
        var hasChanged = false;
        if (ImGui.RadioButton("Turn around once", preferences is { ClipTurns: true, ClipSwings: false }))
            (preferences.ClipTurns, preferences.ClipSwings, hasChanged) = (true, false, true);
        Im.Tooltip.OnHover("The camera goes around, so that every side can be seen.\nPause the movement for a clip that repeats without a jump.");
        if (ImGui.RadioButton("Swing to both sides", preferences is { ClipTurns: true, ClipSwings: true }))
            (preferences.ClipTurns, preferences.ClipSwings, hasChanged) = (true, true, true);
        Im.Tooltip.OnHover("The camera goes a bit to the left and right and back, so the side that you see now stays in view.\nPause the movement for a clip that repeats without a jump.");
        if (ImGui.RadioButton("Only the movement", !preferences.ClipTurns))
            (preferences.ClipTurns, hasChanged) = (false, true);
        Im.Tooltip.OnHover("The camera stays, for example for a dance.");

        ImGui.SetNextItemWidth(width * 0.6f);
        var seconds = preferences.GetClipSeconds();
        if (ImGui.SliderFloat("Length", ref seconds, PhotoPreferences.ShortestClip, PhotoPreferences.LongestClip, "%.1f s", ImGuiSliderFlags.AlwaysClamp))
            preferences.ClipSeconds = seconds;
        hasChanged |= ImGui.IsItemDeactivatedAfterEdit();
        var duration = GetMovementSeconds();
        if (duration is >= PhotoPreferences.ShortestClip and <= PhotoPreferences.LongestClip
            && AlbumUi.Button($"As long as the movement ({duration:F1} s)", null, "The clip then repeats without a jump.", new Vector2(width, 0f),
                disabled: Math.Abs(duration - seconds) < 0.01f))
            (preferences.ClipSeconds, hasChanged) = (duration, true);

        ImGui.SetNextItemWidth(width * 0.6f);
        using (var combo = ImRaii.Combo("Size", GetName(preferences.GetClipSize())))
        {
            if (combo)
                foreach (var size in Enum.GetValues<ClipSize>())
                    if (ImGui.Selectable(GetName(size), size == preferences.GetClipSize()))
                        (preferences.ClipSize, hasChanged) = (size, true);
        }

        if (hasChanged)
            _dellow.Configuration.Save();

        ImGui.Spacing();
        if (!AlbumUi.Button("Record", FontAwesomeIcon.Video, $"The clip is saved in {PhotoFiles.GetFolder(preferences)}",
                new Vector2(width, 34f * ImGuiHelpers.GlobalScale), AlbumButton.Primary))
            return;

        StartClip();
        ImGui.CloseCurrentPopup();
    }

    private static string GetName(ClipSize size)
        => size switch
        {
            ClipSize.Small => "Small, quick to send (400)",
            ClipSize.Large => "Large (800)",
            _ => "Medium (600)"
        };

    private float GetMovementSeconds()
    {
        var duration = _showsGamePicture ? GameView.Duration : _animator?.Duration ?? 0f;
        return _speed > 0f ? MathF.Round(duration / _speed, 2) : 0f;
    }

    private void StartClip()
    {
        var preferences = _dellow.Configuration.Photo;
        var size = PhotoSettings.GetPixels(_shownArea * ((float)preferences.GetClipSize() / Math.Max(Math.Max(_shownArea.X, _shownArea.Y), 1f)), PhotoSize.Screen);
        var name = _labCharacter != null && _labChoices.Count > 0 ? $"{_labCharacter.Name} outfit" : GetSnapshot()?.Name;
        // Otherwise there is nothing to see in it.
        if (!preferences.ClipTurns && _animator is { IsPlaying: false, Duration: > 0f } animator)
            animator.IsPlaying = true;
        var count = Math.Max(2, (int)MathF.Round(preferences.GetClipSeconds() * 1000f / MillisecondsPerPicture));
        try
        {
            var writer = new ClipWriter(PhotoFiles.GetFolder(preferences), name ?? "Clip", size.Width, size.Height);
            _clip = new ClipRecording(_snapshotPath, preferences.ClipTurns, preferences.ClipSwings, _yaw, count, size.Width, size.Height, writer);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] Could not start a clip: {ex}");
            Notify.Error($"Could not record a clip.\n{ex.Message}");
        }
    }

    /// <summary> Ends the clip if something else is shown now, or if it does not work. </summary>
    private void CheckClip()
    {
        if (_clip is { } clip && (_snapshotPath != clip.Path || _error != null || clip.Writer.HasFailed))
            StopClip(false);
    }

    /// <summary> Takes the next picture of the clip if it is time for it. Has to come before the camera is used for the window. </summary>
    private void UpdateClip()
    {
        if (_clip is not { } clip)
            return;

        var now = clip.Time.ElapsedMilliseconds;
        // Half a frame early is closer than half a frame late.
        var due = clip.LastPicture + MillisecondsPerPicture - (long)(ImGui.GetIO().DeltaTime * 500f);
        // The computer can need a moment for the ones before.
        if (now < due || clip.Writer.Waiting >= MaximumWaiting)
            return;

        if (!clip.Turns && clip.Progress >= 1f)
        {
            StopClip(true);
            return;
        }

        var hundredths = clip.Turns ? HundredthsPerPicture : (int)Math.Clamp((now - clip.LastPicture + 5) / 10, 2, LongestPicture);
        clip.LastPicture = now;
        if (clip.Taken == 0)
            clip.FirstPicture = now;
        try
        {
            // The time belongs to the picture before this one, which was shown until now.
            clip.Writer.Add(DrawPhoto((clip.Width * 2, clip.Height * 2)), hundredths, HundredthsPerPicture);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] Could not record a clip: {ex}");
            Notify.Error($"Could not record the clip.\n{ex.Message}");
            StopClip(false);
            return;
        }

        ++clip.Taken;
        if (clip.Turns)
        {
            _yaw = clip.NextYaw;
            _needsDrawing = true;
        }

        if (clip.Turns && clip.Taken >= clip.Count)
            StopClip(true);
    }

    /// <summary> On top of the picture, in place of the other buttons. </summary>
    private void DrawClipProgress(Vector2 topLeft, Vector2 area)
    {
        if (_clip is not { } clip)
            return;

        var margin = 8f * ImGuiHelpers.GlobalScale;
        const string cancelText = "Cancel";
        var cancel = new Vector2(AlbumUi.GetButtonWidth(cancelText, null), ImGui.GetFrameHeight());
        ImGui.SetCursorScreenPos(topLeft + new Vector2(margin));
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, DellowTheme.Accent))
            ImGui.ProgressBar(Math.Clamp(clip.Progress, 0f, 1f), new Vector2(Math.Max(area.X - cancel.X - margin * 3f, 1f), cancel.Y), "Recording...");
        ImGui.SetCursorScreenPos(topLeft + new Vector2(area.X - cancel.X - margin, margin));
        if (AlbumUi.Button(cancelText, null, "Nothing is saved.", cancel))
            StopClip(false);
    }

    /// <param name="isKept"> Whether the clip is complete. </param>
    private void StopClip(bool isKept)
    {
        if (_clip is not { } clip)
            return;

        _clip = null;
        if (clip.Turns)
        {
            _yaw = clip.Yaw;
            _needsDrawing = true;
        }

        if (!isKept)
        {
            if (clip.Writer.HasFailed)
                Notify.Error("The clip could not be recorded.");
            clip.Writer.Cancel();
            return;
        }

        _dellow.ExecuteTrackedTask("Saving clip", async _ =>
        {
            try
            {
                var path = await clip.Writer.FinishAsync().ConfigureAwait(false);
                Notify.Success($"Clip saved as {Path.GetFileName(path)} ({new FileInfo(path).Length / 1048576d:F1} MB).\n{Path.GetDirectoryName(path)}");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] Could not save a clip: {ex}");
                Notify.Error($"Could not save the clip.\n{ex.Message}");
            }
        });
    }

    /// <summary> Copies the pictures from the graphics card and writes them in their order, while the game goes on. </summary>
    private sealed class ClipWriter
    {
        private readonly string _folder;
        private readonly string _name;
        private readonly int _width;
        private readonly int _height;
        private readonly string _temporaryPath;
        private readonly FileStream _stream;
        private readonly GifWriter _gif;
        private Task _work = Task.CompletedTask;
        private int _waiting;
        private volatile bool _isCancelled;
        // The last picture. How long it is shown is only known when the next one is there.
        private (byte[] Pixels, int RowSize)? _last;
        private int _lastHundredths;

        public ClipWriter(string folder, string name, int width, int height)
        {
            (_folder, _name, _width, _height) = (folder, name, width, height);
            // Also creates the folder.
            _temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(Path.Combine(folder, "clip.gif"));
            _stream = new FileStream(_temporaryPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            _gif = new GifWriter(_stream, width, height);
        }

        public int Waiting
            => Volatile.Read(ref _waiting);

        public bool HasFailed
            => _work.IsFaulted;

        /// <param name="previousHundredths"> How long the picture before this one was shown. </param>
        /// <param name="hundredths"> How long this one is shown if it is the last one. </param>
        public void Add(Task<IDalamudTextureWrap> picture, int previousHundredths, int hundredths)
        {
            Interlocked.Increment(ref _waiting);
            var previous = _work;
            _work = Task.Run(async () =>
            {
                try
                {
                    using var texture = await picture.ConfigureAwait(false);
                    await previous.ConfigureAwait(false);
                    if (_isCancelled)
                        return;

                    var (specification, pixels) = await Svc.TextureReadback.GetRawImageAsync(texture, new TextureModificationArgs
                    {
                        MakeOpaque = true,
                        DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                        NewWidth = _width,
                        NewHeight = _height
                    }, true).ConfigureAwait(false);
                    WriteLast(previousHundredths);
                    (_last, _lastHundredths) = ((pixels, specification.Pitch), hundredths);
                }
                finally
                {
                    Interlocked.Decrement(ref _waiting);
                }
            });
        }

        public async Task<string> FinishAsync()
        {
            try
            {
                await _work.ConfigureAwait(false);
                WriteLast(_lastHundredths);
                _gif.Dispose();
                await _stream.DisposeAsync().ConfigureAwait(false);
                return PhotoFiles.MoveToFreeName(_temporaryPath, _folder, PhotoFiles.GetBaseName(_name, DateTime.Now), ".gif");
            }
            finally
            {
                Delete();
            }
        }

        public void Cancel()
        {
            _isCancelled = true;
            _work.ContinueWith(static (task, writer) =>
            {
                _ = task.Exception; // Observed, because nobody needs the clip anymore.
                ((ClipWriter)writer!).Delete();
            }, this, TaskScheduler.Default);
        }

        private void WriteLast(int hundredths)
        {
            if (_last is { } last)
                _gif.Add(last.Pixels, last.RowSize, hundredths);
            _last = null;
        }

        private void Delete()
        {
            _stream.Dispose();
            AtomicFileUtil.TryDelete(_temporaryPath);
        }
    }
}
