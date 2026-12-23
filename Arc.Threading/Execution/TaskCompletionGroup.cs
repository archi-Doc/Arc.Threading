// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Provides an <see cref="ExecutionGroup"/> implementation that completes via an internal <see cref="TaskCompletionSource"/>.
/// </summary>
/// <remarks>
/// Completion and termination are independent: <see cref="SetCompleted"/> does not terminate this instance,
/// and termination or disposal does not complete <see cref="CompletionTask"/>.<br/>
/// This group is not disposed automatically when terminated; dispose it to detach it from its parent and stack.
/// </remarks>
public class TaskCompletionGroup : ExecutionGroup
{
    private LazyTaskCompletion completion;

    /// <summary>
    /// Gets the task that is completed when <see cref="SetCompleted"/> is called.
    /// </summary>
    /// <remarks>The task is created on first read. Continuations registered before completion run asynchronously.</remarks>
    public Task CompletionTask => this.completion.GetTask();

    // public override bool IsTerminated => !this.CompletionSource.Task.IsCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCompletionGroup"/> class.
    /// </summary>
    /// <param name="parent">The parent <see cref="ExecutionGroup"/> that contains this group.</param>
    /// <param name="stack">The <see cref="ExecutionStack"/> that tracks this group. It must belong to the same root as <paramref name="parent"/>.</param>
    /// <param name="isIndependent">
    /// Whether recursive termination and waiting skip this group by default. Parent disposal detaches independent groups without canceling them.
    /// </param>
    /// <param name="signalHandler">
    /// An optional <see cref="ExecutionSignalHandler"/> that handles execution signals for this group.
    /// It replaces the default forwarding of signals to the children.
    /// </param>
    /// <exception cref="System.ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.InvalidOperationException"><paramref name="stack"/> belongs to a different root.</exception>
    /// <exception cref="System.ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>If <paramref name="parent"/> is terminated, this group is terminated before the constructor returns.</remarks>
    public TaskCompletionGroup(ExecutionGroup parent, ExecutionStack stack, bool isIndependent = false, ExecutionSignalHandler? signalHandler = default)
        : base(parent, stack, isIndependent, signalHandler)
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
