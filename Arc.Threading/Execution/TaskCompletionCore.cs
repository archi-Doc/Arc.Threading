// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Provides an <see cref="ExecutionCore"/> implementation that completes via an internal <see cref="TaskCompletionSource"/>.
/// </summary>
/// <remarks>
/// Completion and termination are independent: <see cref="SetCompleted"/> does not terminate this instance,
/// and termination or disposal does not complete <see cref="CompletionTask"/>.<br/>
/// Unlike a plain <see cref="ExecutionCore"/>, this core is not disposed automatically when terminated; dispose it to detach it from its parent.
/// </remarks>
public class TaskCompletionCore : ExecutionCore
{
    private LazyTaskCompletion completion;

    /// <summary>
    /// Gets the task that is completed when <see cref="SetCompleted"/> is called.
    /// </summary>
    /// <remarks>The task is created on first read. Continuations registered before completion run asynchronously.</remarks>
    public Task CompletionTask => this.completion.GetTask();

    // public override bool IsTerminated => !this.CompletionSource.Task.IsCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCompletionCore"/> class.
    /// </summary>
    /// <param name="parent">The parent execution group that owns this core.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>If <paramref name="parent"/> is terminated, this core is terminated before the constructor returns.</remarks>
    public TaskCompletionCore(ExecutionGroup parent)
        : base(parent)
    {
    }

    /// <summary>
    /// Transitions <see cref="CompletionTask"/> to the completed state.
    /// </summary>
    /// <remarks>
    /// This method is thread-safe. If the task has already completed, this call has no effect.
    /// </remarks>
    public void SetCompleted()
        => this.completion.SetCompleted();
}
