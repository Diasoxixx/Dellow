using System.Reflection;
using System.Threading;
using ECommons.Reflection;

namespace Dellow.Integrations;

public sealed partial class MareIpc
{
    private static readonly string[] FileCacheLookupMethodNames =
    [
        "GetFileCacheByHash",
        "GetFirstFileCacheEntityByHash"
    ];

    private const string CompressedCopiesTypeName = "PlayerSync.FileCache.ICompressedAlternateManager";

    /// <summary>
    /// Player Sync can download a compressed copy of a texture instead of the one that was sent. The copy is called after its
    /// own hash. The plugin knows the ones that it came across since the game was started.
    /// </summary>
    public string? GetCompressedCopy(string hash)
    {
        RefreshPluginAvailability();
        InitializeAllPlugins();
        foreach (var plugin in _marePlugins.Values)
        {
            if (!plugin.IsAvailable || plugin.CompressedCopies == null || plugin.CompressedCopyLookupMethod == null)
                continue;

            try
            {
                // Upper and lower case are not the same there.
                foreach (var name in new[] { hash, hash.ToUpperInvariant() }.Distinct())
                {
                    var arguments = new object?[] { name, null };
                    if (plugin.CompressedCopyLookupMethod.Invoke(plugin.CompressedCopies, arguments) is true
                        && arguments[1] is string { Length: > 0 } copy)
                        return copy;
                }
            }
            catch (Exception e)
            {
                PluginLog.Warning($"Could not ask {plugin.PluginName} for a compressed copy: {e.Message}");
            }
        }

        return null;
    }

    private static MethodInfo? FindCompressedCopyLookupMethod(Type type)
        => type.GetMethods().FirstOrDefault(method => method.Name == "TryGetCachedCompressedAlternate"
                                                      && method.ReturnType == typeof(bool)
                                                      && method.GetParameters() is [{ } hash, { IsOut: true } copy]
                                                      && hash.ParameterType == typeof(string)
                                                      && copy.ParameterType.GetElementType() == typeof(string));

    public string? GetFileCachePath(string hash)
    {
        RefreshPluginAvailability();

        var availablePlugins = _marePlugins.Values.Where(p => p.IsAvailable).ToList();
        if (!availablePlugins.Any()) return null;

        InitializeAllPlugins();

        foreach (var marePlugin in availablePlugins)
        {
            if (marePlugin.FileCacheManager == null || marePlugin.FileCacheLookupMethod == null) continue;

            try
            {
                var fileCacheEntityObject = InvokeFileCacheLookup(marePlugin.FileCacheLookupMethod,
                    marePlugin.FileCacheManager, hash);

                var filePath = fileCacheEntityObject?.GetFoP("ResolvedFilepath") as string;
                // With several sync plugins, one can still know a file that it deleted and another one has.
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                {
                    PluginLog.Debug($"Found file cache path from {marePlugin.PluginName}: {filePath}");
                    return filePath;
                }
            }
            catch (Exception e)
            {
                PluginLog.Error(
                    $"An exception occurred while reflecting into {marePlugin.PluginName} for file cache path.\n{e}");
            }
        }

        return null;
    }

    private static MethodInfo? FindFileCacheLookupMethod(Type fileCacheManagerType)
    {
        foreach (var methodName in FileCacheLookupMethodNames)
        {
            var method = fileCacheManagerType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(candidate => string.Equals(candidate.Name, methodName, StringComparison.Ordinal))
                .Where(IsSupportedFileCacheLookup)
                .OrderBy(candidate => candidate.GetParameters().Length)
                .FirstOrDefault();

            if (method != null)
                return method;
        }

        return null;
    }

    private static bool IsSupportedFileCacheLookup(MethodInfo method)
    {
        var parameters = method.GetParameters();
        if (parameters.Length == 0 || parameters[0].ParameterType != typeof(string))
            return false;

        for (var i = 1; i < parameters.Length; i++)
        {
            var parameterType = parameters[i].ParameterType;
            if (parameterType != typeof(bool) && parameterType != typeof(CancellationToken))
                return false;
        }

        return true;
    }

    private static object? InvokeFileCacheLookup(MethodInfo lookupMethod, object fileCacheManager, string hash)
    {
        var result = lookupMethod.Invoke(fileCacheManager, BuildFileCacheLookupArguments(lookupMethod, hash));

        if (result is not Task task)
            return result;

        task.GetAwaiter().GetResult();
        return task.GetType().GetProperty("Result", BindingFlags.Instance | BindingFlags.Public)?.GetValue(task);
    }

    private static object[] BuildFileCacheLookupArguments(MethodInfo lookupMethod, string hash)
    {
        var parameters = lookupMethod.GetParameters();
        var arguments = new object[parameters.Length];
        arguments[0] = hash;

        for (var i = 1; i < parameters.Length; i++)
        {
            var parameter = parameters[i];

            if (parameter.ParameterType == typeof(CancellationToken))
            {
                arguments[i] = CancellationToken.None;
                continue;
            }

            arguments[i] = string.Equals(parameter.Name, "cacheResults", StringComparison.OrdinalIgnoreCase);
        }

        return arguments;
    }
}
