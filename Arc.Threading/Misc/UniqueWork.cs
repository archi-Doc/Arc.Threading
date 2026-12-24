// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Runs one fixed operation at a time on the thread pool. Callers that arrive while it is running share the same task.
/// </summary>
/// <remarks>
/// Use it for work such as loading or refreshing, where every caller must wait until it is done. Use <see cref="SingleTask"/> to skip a request instead.
/// Nothing is cached: a call after the run has finished starts a new run. Members can be called from any thread. This type does not need to be disposed.
/// </remarks>
/// <example>
/// <code>
/// var refresh = new UniqueWork(async () => await Task.Delay(10));
/// await Task.WhenAll(refresh.Run(), refresh.Run()); // Runs once if the calls overlap.
/// </code>
/// </example>
public class UniqueWork
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UniqueWork"/> class with synchronous work.
    /// </summary>
    /// <param name="action">The work that <see cref="Run"/> executes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
    public UniqueWork(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        this.workAction = action;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UniqueWork"/> class with asynchronous work.
    /// </summary>
    /// <param name="asyncAction">The asynchronous work that <see cref="Run"/> executes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="asyncAction"/> is <see langword="null"/>.</exception>
    public UniqueWork(Func<Task> asyncAction)
    {
        ArgumentNullException.ThrowIfNull(asyncAction);
        this.workTask = asyncAction;
    }

    /// <summary>
    /// Starts the work on the thread pool, or joins the run that is already in progress.
    /// </summary>
    /// <returns>A task that represents the run. An exception or cancellation is passed to every caller that shares it.</returns>
    /// <remarks>
    /// A run that you join may have started before your latest changes, so it may not include them.
    /// Do not await this method from the work itself, because it would wait for itself.
    /// </remarks>
    public Task Run()
    {
        using (this.syncObject.EnterScope())
        {
            if (this.currentTask is not null)
            {// The work is already in progress.
                return this.currentTask;
            }

            // Publish while holding the lock so a fast completion cannot clear an unpublished task.
            return this.currentTask = this.RunAsync();
        }
    }

    private async Task RunAsync()
    {
        // Continue on the thread pool before running the work, so it never runs inline under the lock (as with Task.Run).
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (this.workAction is not null)
            {
                this.workAction();
            }

            if (this.workTask is not null)
            {
                await this.workTask().ConfigureAwait(false);
            }
        }
        finally
        {
            using (this.syncObject.EnterScope())
            {
                this.currentTask = null;
            }
        }
    }

    private readonly Action? workAction;
    private readonly Func<Task>? workTask;
    private readonly Lock syncObject = new();
    private Task? currentTask;
}
