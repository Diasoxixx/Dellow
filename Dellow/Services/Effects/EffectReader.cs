using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.Services.Effects;

/// <summary> Finds and reads the effects of animations. Can be used from any thread, but only from one at a time. </summary>
internal sealed class EffectReader(LookFiles files, GenderRace race)
{
    private readonly Dictionary<string, EffectFile?> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ViewerTexture?> _pictures = new(StringComparer.OrdinalIgnoreCase);
    private BindPoints? _points;

    /// <summary> All effects of a movement, or null without any. </summary>
    /// <param name="pap"> The contents of the animation file. </param>
    public EffectSet? Read(string papPath, byte[] pap, string movement)
    {
        // Mods use either of the two, and some both.
        var timeline = AnimationCatalog.GetTimelinePath(papPath) is { } path ? files.Read(path) : null;
        var starts = EffectSchedule.ReadAnimation(pap, movement).Concat(timeline != null ? EffectSchedule.Read(timeline) : [])
            .DistinctBy(start => (start.Time, start.Path.ToLowerInvariant(), start.Place)).ToArray();
        if (starts.Length == 0)
            return null;

        var effects = starts.Select(start => (Start: start, File: GetFile(start.Path))).ToArray();
        var found = effects.Where(effect => effect.File is { ShowsOnSelf: true }).Select(effect => (effect.Start, effect.File!)).ToArray();
        var targetCount = effects.Count(effect => effect.File is { ShowsOnSelf: false, ShowsOnTarget: true });
        var missingCount = effects.Count(effect => effect.File == null);
        PluginLog.Information($"[Effects] '{papPath}' starts {starts.Length} effects ({string.Join(", ", starts.Select(start => start.Path).Distinct().Take(8))}), {missingCount} of them could not be read.");
        return found.Length + targetCount + missingCount == 0 ? null : new EffectSet(found, _points ??= BindPoints.Read(files, race), targetCount, missingCount);
    }

    private EffectFile? GetFile(string path)
    {
        if (_files.TryGetValue(path, out var known))
            return known;

        try
        {
            if (files.Read(GamePathUtil.Normalize(path)) is { } data)
                return _files[path] = EffectFile.Parse(data, GetPicture);

            PluginLog.Information($"[Effects] '{path}' is missing.");
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Effects] '{path}' could not be read: {ex}");
        }

        return _files[path] = null;
    }

    private ViewerTexture? GetPicture(string path)
    {
        if (path.Length == 0 || _pictures.TryGetValue(path, out var known) && known != null)
            return path.Length == 0 ? null : _pictures[path];

        try
        {
            if (files.Read(GamePathUtil.Normalize(path)) is { } data)
                return _pictures[path] = ViewerTexture.Parse(data);

            PluginLog.Information($"[Effects] The picture '{path}' is missing.");
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Effects] The picture '{path}' could not be read: {ex.Message}");
        }

        return _pictures[path] = null;
    }
}
