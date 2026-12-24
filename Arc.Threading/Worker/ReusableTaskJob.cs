// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Represents a job for <see cref="ReusableJobWorker{TJob}"/> that callers can await. This is the recommended base class for jobs.
/// </summary>
/// <remarks>
/// A wait ends when the job is completed or aborted, so check <see cref="ReusableJob.State"/> afterwards. Exceptions thrown while processing the job are not passed to the waiter.
/// Canceling or timing out a wait does not cancel the job.
/// Return the job with <see cref="ReusableJobWorker{TJob}.Return(TJob)"/> only after all waits have finished.
/// </remarks>
/// <example>
/// <code>
/// public record class SquareJob : ReusableTaskJob
/// {
///     public int Input { get; set; }
///
///     public int Output { get; set; }
/// }
/// </code>
/// </example>
public record class ReusableTaskJob : ReusableJob
{
    private static readonly TaskCompletionSource UnreadMarker = new(); // Not completed, and the task has not been read yet.
    private static readonly TaskCompletionSource CompletedMarker = new(); // Completed before the task was read. The markers' tasks are never exposed.

    private TaskCompletionSource? tcs; // null: No task, a marker, or the source created when the task was first read.

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableTaskJob"/> class.
    /// </summary>
    public ReusableTaskJob()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableTaskJob"/> class for a <c>with</c> expression.
    /// </summary>
    /// <param name="original">The copied job. Its state, options, and task are not copied.</param>
    /// <exception cref="ArgumentNullException"><paramref name="original"/> is <see langword="null"/>.</exception>
    protected ReusableTaskJob(ReusableTaskJob original)
        : base(original)
    {
    }

    /// <summary>
    /// Gets a task that completes successfully when the job is completed or aborted.
    /// </summary>
    /// <remarks>
    /// The task never fails; check <see cref="ReusableJob.State"/> for the outcome. Each rental has its own task, so do not keep it after returning the job.
    /// Do not use this property for a job rented with <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The job was returned to the pool, or was reused from it with <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/>.</exception>
    public Task Task
    {
        get
        {
            var current = Volatile.Read(ref this.tcs);
            if (ReferenceEquals(current, UnreadMarker))
            {
                var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                current = Interlocked.CompareExchange(ref this.tcs, created, UnreadMarker);
                if (ReferenceEquals(current, UnreadMarker))
                {
                    return created.Task;
                }
            }

            if (current is null)
            {
                ThrowNoSynchronizationPrimitive();
            }

            return ReferenceEquals(current, CompletedMarker) ? Task.CompletedTask : current.Task;
        }
    }

    /// <summary>
    /// Asynchronously waits until the job is completed or aborted.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait, but not the job.</param>
    /// <returns>A task that completes when the job finishes, or is canceled if <paramref name="cancellationToken"/> is canceled.</returns>
    /// <exception cref="InvalidOperationException">The job was returned to the pool, or was reused from it with <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled. The returned task throws it.</exception>
    public Task WaitAsync(CancellationToken cancellationToken = default)
        => this.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Asynchronously waits up to the specified time until the job is completed or aborted.
    /// </summary>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely.</param>
    /// <param name="cancellationToken">A token that cancels the wait, but not the job.</param>
    /// <returns>A task that completes when the job finishes. It throws on timeout and cancellation.</returns>
    /// <exception cref="TimeoutException"><paramref name="timeout"/> elapsed. The returned task throws it.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled. The returned task throws it.</exception>
    /// <exception cref="InvalidOperationException">The job was returned to the pool, or was reused from it with <see cref="ReusableJobOptions.ReturnToPoolOnCompletion"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than -1 ms, or exceeds 4,294,967,294 milliseconds.</exception>
    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => this.Task.WaitAsync(timeout, cancellationToken);

    /// <summary>
    /// Gets a hash code that identifies this instance and does not change.
    /// </summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
        => base.GetHashCode();

    internal override void _PrepareSynchronizationPrimitive()
    {
        if (!this.ReturnsToPoolOnCompletion)
        {// Auto-returned jobs must not be awaited, so they need no task.
            this.tcs ??= UnreadMarker;
        }
    }

    internal override void _SetSynchronizationPrimitive()
    {// Before the first read, only record the completion.
        var current = Volatile.Read(ref this.tcs);
        if (ReferenceEquals(current, UnreadMarker))
        {
            current = Interlocked.CompareExchange(ref this.tcs, CompletedMarker, UnreadMarker);
            if (ReferenceEquals(current, UnreadMarker))
            {
                return;
            }
        }

        current?.TrySetResult();
    }

    internal override void _ResetSynchronizationPrimitive()
    {
        this.tcs = default;
    }

    /// <summary>
    /// Appends the members for <c>ToString()</c>. <see cref="Task"/> is omitted because it throws for pooled jobs.
    /// </summary>
    /// <param name="builder">The builder that receives the members.</param>
    /// <returns><see langword="true"/> if members were appended; otherwise, <see langword="false"/>.</returns>
    protected override bool PrintMembers(StringBuilder builder)
        => base.PrintMembers(builder);
}
