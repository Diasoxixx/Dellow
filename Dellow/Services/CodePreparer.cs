using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Dellow.Services;

/// <summary>
/// .NET translates each method when it is called for the first time. For a whole page, that takes so long that the game stops for
/// a moment. This does it before, while nobody waits for it. What is needed first comes first.
/// </summary>
internal sealed class CodePreparer : IDisposable
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // The game starts at the same time, and needs the processor more.
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);
    // The windows are not kept back for longer than this.
    private const long LongestWaitMs = 3_000;

    private static readonly string[] SyncSpaces = ["Dellow.Integrations", "Dellow.Services.SyncedLooks"];
    private static readonly string[] WindowSpaces = ["Dellow.UI"];
    private static readonly string[] OtherSpaces = ["Dellow.Services.ModelViewer"];

    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;
    private readonly long _start = Environment.TickCount64;
    private volatile bool _isSyncReady;
    private volatile bool _areWindowsReady;

    /// <param name="isPlaying"> Whether the game has long been started, so that it does not need the processor as much. </param>
    /// <param name="prepareSync"> Finds the sync plugins. Is called on another thread. </param>
    public CodePreparer(bool isPlaying, Action prepareSync)
    {
        _thread = new Thread(() => Run(isPlaying, prepareSync))
        {
            IsBackground = true,
            Name = "Dellow.CodePreparer",
            Priority = isPlaying ? ThreadPriority.Normal : ThreadPriority.BelowNormal
        };
        _thread.Start();
    }

    /// <summary> Whether the sync plugins can be asked without a stutter. </summary>
    public bool IsSyncReady
        => _isSyncReady;

    /// <summary> Whether the windows can be drawn without a stutter, or were kept back for long enough. </summary>
    public bool AreWindowsReady
        => _areWindowsReady || Environment.TickCount64 - _start > LongestWaitMs;

    private void Run(bool isPlaying, Action prepareSync)
    {
        try
        {
            if (!isPlaying && _stop.Wait(Delay))
                return;

            var types = GetTypes().Where(type => type.Namespace != null && !type.ContainsGenericParameters).ToArray();
            PrepareAll(types, SyncSpaces);
            if (!_stop.IsSet)
                prepareSync();
            _isSyncReady = true;
            PrepareAll(types, WindowSpaces);
            _areWindowsReady = true;
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            PrepareAll(types, OtherSpaces);
        }
        catch (Exception ex)
        {
            // Everything works without it.
            PluginLog.Debug($"Could not prepare the code: {ex.Message}");
        }
        finally
        {
            _isSyncReady = _areWindowsReady = true;
        }
    }

    private void PrepareAll(Type[] types, string[] spaces)
    {
        foreach (var type in types.Where(type => Array.Exists(spaces, space => type.Namespace!.StartsWith(space, StringComparison.Ordinal))))
        foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
        {
            if (_stop.IsSet)
                return;

            Prepare(method);
        }
    }

    private static IEnumerable<Type> GetTypes()
    {
        try
        {
            return typeof(CodePreparer).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }

    private static void Prepare(MethodBase method)
    {
        if (method.IsAbstract || method.ContainsGenericParameters)
            return;

        try
        {
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"Could not prepare {method.DeclaringType?.Name}.{method.Name}: {ex.Message}");
        }
    }

    /// <summary> Waits for the end, because the plugin could not be unloaded otherwise. </summary>
    public void Dispose()
    {
        _stop.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
        _stop.Dispose();
    }
}
