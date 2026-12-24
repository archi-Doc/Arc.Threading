// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Runs at most one operation at a time on the thread pool, and rejects requests while one is running.
/// </summary>
/// <remarks>
/// Use it when a request can be skipped while the previous one is running. Use <see cref="UniqueWork"/> when every caller must wait until the work is done.
/// Members can be called from any thread. This type does not need to be disposed.
/// </remarks>
/// <example>
/// <code>
/// var single = new SingleTask();
/// if (single.TryRun(async () => await Task.Delay(10)) is { } task)
/// {// Started.
///     await task;
/// }
/// else
/// {// Another operation is running, and this one was skipped.
/// }
/// </code>
/// </example>
public class SingleTask
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SingleTask"/> class.
    /// </summary>
    public SingleTask()
    {
    }

    /// <summary>
    /// Gets the task of the running operation, or <see langword="null"/> if none is running.
    /// </summary>
    /// <remarks>The value can change at any time. Use the result of <see cref="TryRun(Action)"/> to know whether an operation was started.</remarks>
    public Task? RunningTask
        => Volatile.Read(ref this.task);

    /// <summary>
    /// Starts a synchronous operation on the thread pool if none is running.
    /// </summary>
    /// <param name="action">The work to run.</param>
    /// <returns>A task that represents the operation, or <see langword="null"/> if another operation is running and <paramref name="action"/> will not run.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
    /// <remarks>Await the returned task to observe exceptions. The next operation can be started as soon as the task completes.</remarks>
    public Task? TryRun(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Interlocked.CompareExchange(ref this.running, 1, 0) != 0)
        {
            return default;
        }

        var completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref this.task, completionSource.Task);
        _ = this.RunAsync(Task.Run(action), completionSource);
        return completionSource.Task;
    }

    /// <summary>
    /// Starts an asynchronous operation on the thread pool if none is running.
    /// </summary>
    /// <param name="asyncAction">The asynchronous work to run.</param>
    /// <returns>A task that represents the operation, or <see langword="null"/> if another operation is running and <paramref name="asyncAction"/> will not run.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="asyncAction"/> is <see langword="null"/>.</exception>
    /// <remarks>Await the returned task to observe exceptions and cancellation. The next operation can be started as soon as the task completes.</remarks>
    public Task? TryRun(Func<Task> asyncAction)
    {
        ArgumentNullException.ThrowIfNull(asyncAction);
        if (Interlocked.CompareExchange(ref this.running, 1, 0) != 0)
        {
            return default;
        }

        var completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref this.task, completionSource.Task);
        _ = this.RunAsync(Task.Run(asyncAction), completionSource);
        return completionSource.Task;
    }

    private async Task RunAsync(Task work, TaskCompletionSource completionSource)
    {
        await work.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // Release the instance before completing the task, so that the continuation can start the next task.
        Volatile.Write(ref this.task, default);
        Volatile.Write(ref this.running, 0);

        // Propagate the exact outcome: all exceptions, or cancellation (rather than a fault wrapping it).
        completionSource.TrySetFromTask(work);
    }

    private int running;
    private Task? task;
}
