// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Represents an operation without a delegate, which other code marks as completed by calling <see cref="SetCompleted"/>.
/// </summary>
/// <remarks>
/// <para>
/// Completion and termination are independent. <see cref="SetCompleted"/> does not terminate this core,
/// and termination or disposal does not complete <see cref="CompletionTask"/>.
/// </para>
/// <para>
/// Always dispose this core when the operation is over. Until it is terminated or disposed, waiting for termination of an ancestor also waits for this core.
/// To stop waiting for the completion on termination, use <c>CompletionTask.WaitAsync(core.CancellationToken)</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var operation = new TaskCompletionCore(root);
/// _ = Task.Run(() => operation.SetCompleted()); // Any code can complete it.
/// await operation.CompletionTask;
/// </code>
/// </example>
public class TaskCompletionCore : ExecutionCore
{
    private LazyTaskCompletion completion;

    /// <summary>
    /// Gets the task that completes when <see cref="SetCompleted"/> is called. It never fails, and termination does not complete it.
    /// </summary>
    /// <remarks>Continuations registered before completion run asynchronously, not inside <see cref="SetCompleted"/>.</remarks>
    public Task CompletionTask => this.completion.GetTask();

    // public override bool IsTerminated => !this.CompletionSource.Task.IsCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskCompletionCore"/> class and attaches it to a parent group.
    /// </summary>
    /// <param name="parent">The parent group.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>If <paramref name="parent"/> is terminated, this core is terminated before the constructor returns.</remarks>
    public TaskCompletionCore(ExecutionGroup parent)
        : base(parent)
    {
    }

    /// <summary>
    /// Completes <see cref="CompletionTask"/>. Can be called from any thread, and repeated calls have no effect.
    /// </summary>
    public void SetCompleted()
        => this.completion.SetCompleted();
}
