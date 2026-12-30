using System.Threading;

namespace Dellow.Common.Utilities;

/// <summary>
/// Does something on the main thread, for work in the background. What comes after an await of the methods of Dalamud can go on
/// right there, also with ConfigureAwait(false), and then the game stops until all of the work is done. Here it never does.
/// </summary>
public static class GameThread
{
    public static Task<T> RunAsync<T>(Func<T> function)
        => LeaveAsync(Svc.Framework.RunOnFrameworkThread(function));

    public static Task RunAsync(Action action)
        => Svc.Framework.RunOnFrameworkThread(action)
            .ContinueWith(task => task, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();

    /// <summary> The same, but not before the next picture of the game. </summary>
    public static Task<T> RunNextAsync<T>(Func<T> function)
        => LeaveAsync(Svc.Framework.RunOnTick(function, delayTicks: 1));

    private static Task<T> LeaveAsync<T>(Task<T> task)
        => task.ContinueWith(done => done, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
}
