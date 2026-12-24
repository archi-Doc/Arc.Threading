// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Represents a group on an <see cref="ExecutionStack"/> that other code marks as completed by calling <see cref="SetCompleted"/>.
/// </summary>
/// <remarks>
/// <para>
/// Normally created with <see cref="ExecutionStack.PushNew(ExecutionGroup, ExecutionSignalHandler?)"/>. Use <see cref="TaskCompletionCore"/> if no stack or children are needed.
/// </para>
/// <para>
/// Completion and termination are independent. <see cref="SetCompleted"/> does not terminate this group,
/// and termination or disposal does not complete <see cref="CompletionTask"/>.
/// Dispose this group when the operation is over, to remove it from its parent and stack.
/// </para>
/// </remarks>
public class TaskCompletionGroup : ExecutionGroup
{
    private LazyTaskCompletion completion;

    /// <summary>
    /// Gets the task that completes when <see cref="SetCompleted"/> is called. It never fails, and termination does not complete it.
    /// </summary>
    /// <remarks>Continuations registered before completion run asynchronously, not inside <see cref="SetCompleted"/>.</remarks>
    public Task CompletionTask => this.completion.GetTask();

    // public override bool IsTerminated => !this.CompletionSource.Task.IsCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCompletionGroup"/> class, attaches it to a parent group, and pushes it onto a stack.
    /// </summary>
    /// <param name="parent">The parent group.</param>
    /// <param name="stack">The stack that tracks this group. It must belong to the same root as <paramref name="parent"/>.</param>
    /// <param name="isIndependent">
    /// <see langword="true"/> to exclude this group from termination requests and waits on its ancestors. See <see cref="ExecutionCore.IsIndependent"/>.
    /// </param>
    /// <param name="signalHandler">
    /// An optional handler for signals. It replaces the forwarding of signals to the children.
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
    /// Completes <see cref="CompletionTask"/>. Can be called from any thread, and repeated calls have no effect.
    /// </summary>
    public void SetCompleted()
        => this.completion.SetCompleted();
}
