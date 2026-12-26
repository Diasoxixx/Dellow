using System.Collections.Concurrent;
using System.Threading;
using Dellow.Common.Utilities;
using Newtonsoft.Json;

namespace Dellow.Services.BodySwap;

/// <summary>
/// Remembers for which bodies Dellow has reshaped gear. The skin in it keeps the layout of the body that it was made for, so
/// that nobody can see this in the model. Without this, it would be reshaped a second time from the wrong body.
/// </summary>
internal static class ReshapedGear
{
    private static readonly ConcurrentDictionary<string, BodyTarget[]> Known = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock WriteLock = new();
    private static string? _file;

    /// <summary> Reads what was remembered, and keeps new gear in the same file. </summary>
    public static void Load(string file)
    {
        lock (WriteLock)
        {
            _file = file;
            try
            {
                if (File.Exists(file)
                    && JsonConvert.DeserializeObject<Dictionary<string, BodyTarget[]>>(File.ReadAllText(file)) is { } known)
                    foreach (var (hash, bodies) in known)
                        Known.TryAdd(hash, bodies);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Body] The list of reshaped gear could not be read: {ex.Message}");
            }
        }
    }

    /// <param name="hash"> The hash of a model. </param>
    /// <returns> The bodies that it was reshaped for, or null if Dellow did not do that. </returns>
    public static IReadOnlyList<BodyTarget>? Find(string hash)
        => Known.GetValueOrDefault(hash);

    /// <summary> Only for models that were saved, as there are many while the user tries bodies. </summary>
    public static void Remember(IEnumerable<KeyValuePair<string, IReadOnlyList<BodyTarget>>> models)
    {
        lock (WriteLock)
        {
            var isNew = false;
            foreach (var (hash, bodies) in models)
                isNew |= Known.TryAdd(hash, bodies.ToArray());
            if (!isNew || _file is not { } file)
                return;

            var temporary = AtomicFileUtil.CreateTemporaryOutputPath(file);
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(Known));
                AtomicFileUtil.Complete(temporary, file);
            }
            catch (Exception ex)
            {
                // The gear itself is fine.
                PluginLog.Warning($"[Body] The list of reshaped gear could not be written: {ex.Message}");
            }
            finally
            {
                AtomicFileUtil.TryDelete(temporary);
            }
        }
    }
}
