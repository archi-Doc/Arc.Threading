// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Represents a job for <see cref="ReusableJobWorker{TJob}"/> that callers can wait for by blocking a thread.
/// </summary>
/// <remarks>
/// Use it only if the caller cannot be asynchronous; otherwise, use <see cref="ReusableTaskJob"/>.
/// A wait ends when the job is completed or aborted, so check <see cref="ReusableJob.State"/> afterwards. Exceptions thrown while processing the job are not passed to the waiter.
/// Canceling or timing out a wait does not cancel the job.
/// Return the job with <see cref="ReusableJobWorker{TJob}.Return(TJob)"/> only after all waits have finished.
/// </remarks>
public record class ReusableBlockingJob : ReusableJob
{
    private ManualResetEventSlim? eventSlim;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableBlockingJob"/> class.
    /// </summary>
    public ReusableBlockingJob()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableBlockingJob"/> class for a <c>with</c> expression.
    /// </summary>
    /// <param name="original">The copied job. Its state, options, and wait handle are not copied.</param>
    /// <exception cref="ArgumentNullException"><paramref name="original"/> is <see langword="null"/>.</exception>
    protected ReusableBlockingJob(ReusableBlockingJob original)
        : base(original)
    {
    }

    /// <summary>
    /// Blocks the calling thread until the job is completed or aborted.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the wait, but not the job.</param>
    /// <exception cref="InvalidOperationException">The job was returned to the pool.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public void Wait(CancellationToken cancellationToken = default)
    {
        if (this.eventSlim is null || this.State == ReusableJobState.Pooled)
        {
            ThrowNoSynchronizationPrimitive();
        }

        this.eventSlim.Wait(cancellationToken);
    }

    /// <summary>
    /// Blocks the calling thread up to the specified time until the job is completed or aborted.
    /// </summary>
    /// <param name="timeout">The maximum time to wait, or <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely.</param>
    /// <param name="cancellationToken">A token that cancels the wait, but not the job.</param>
    /// <returns>
    /// <see langword="true"/> if the job was completed or aborted; <see langword="false"/> if the timeout elapsed.
    /// </returns>
    /// <exception cref="InvalidOperationException">The job was returned to the pool.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than -1 ms, or exceeds <see cref="int.MaxValue"/> milliseconds.</exception>
    public bool Wait(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (this.eventSlim is null || this.State == ReusableJobState.Pooled)
        {
            ThrowNoSynchronizationPrimitive();
        }

        return this.eventSlim.Wait(timeout, cancellationToken);
    }

    /// <summary>
    /// Gets a hash code that identifies this instance and does not change.
    /// </summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
        => base.GetHashCode();

    internal override void _PrepareSynchronizationPrimitive()
    {
        if (this.eventSlim is null)
        {
            this.eventSlim = new(false);
        }
        else
        {
            this.eventSlim.Reset();
        }
    }

    internal override void _SetSynchronizationPrimitive()
    {
        this.eventSlim!.Set(); // Created by every constructor.
    }
}
