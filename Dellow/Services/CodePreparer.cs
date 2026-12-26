using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Dellow.Services;

/// <summary>
/// .NET translates each method when it is called for the first time. For a whole page, that takes so long that the game stops for
/// a moment. This does it before, while nobody waits for it.
/// </summary>
internal sealed class CodePreparer : IDisposable
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // The game starts at the same time, and needs the processor more.
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);

    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;

    /// <param name="space"> The namespace whose code is needed, with everything in it. </param>
    public CodePreparer(string space)
    {
        _thread = new Thread(() => Run(space))
        {
            IsBackground = true,
            Name = "Dellow.CodePreparer",
            Priority = ThreadPriority.BelowNormal
        };
        _thread.Start();
    }

    private void Run(string space)
    {
        try
        {
            if (_stop.Wait(Delay))
                return;

            foreach (var type in GetTypes().Where(type => type.Namespace?.StartsWith(space, StringComparison.Ordinal) == true && !type.ContainsGenericParameters))
            foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
            {
                if (_stop.IsSet)
                    return;

                Prepare(method);
            }
        }
        catch (Exception ex)
        {
            // Everything works without it.
            PluginLog.Debug($"Could not prepare the code: {ex.Message}");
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
