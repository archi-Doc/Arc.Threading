// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Holds a completion whose task is created only when it is first read.
/// </summary>
/// <remarks>This is a mutable struct: keep it in a field that is not readonly, and do not copy it.</remarks>
internal struct LazyTaskCompletion
{
    private static readonly TaskCompletionSource CompletedMarker = new(); // Records completion before the first read; its task is never exposed.

    private TaskCompletionSource? completionSource; // Created on first read, or CompletedMarker if completed before any read.

    /// <summary>
    /// Gets the task, creating it on the first read.
    /// </summary>
    /// <returns>The same task for every call. Continuations registered before completion run asynchronously.</returns>
    public Task GetTask()
    {
        var source = Volatile.Read(ref this.completionSource);
        while (source is null || ReferenceEquals(source, CompletedMarker))
        {
            var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (source is not null)
            {// Completed before the first read.
                created.SetResult();
            }

            var current = Interlocked.CompareExchange(ref this.completionSource, created, source);
            if (ReferenceEquals(current, source))
            {
                return created.Task;
            }

            source = current; // Read or completed concurrently.
        }

        return source.Task;
    }

    /// <summary>
    /// Completes the task. Repeated calls have no effect.
    /// </summary>
    public void SetCompleted()
    {// Before the first read, only record the completion; the task is created when it is read.
        var source = Interlocked.CompareExchange(ref this.completionSource, CompletedMarker, null);
        if (source is not null && !ReferenceEquals(source, CompletedMarker))
        {
            source.TrySetResult();
        }
    }
}
