// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Represents a job for <see cref="ReusableJobWorker{TJob}"/> that nobody waits for. This is the base class of all job types.
/// </summary>
/// <remarks>
/// <para>
/// Derive a <c>record class</c> and add properties for the input and output of the job. Choose the base class by how callers wait:
/// <see cref="ReusableTaskJob"/> to await the job (recommended), <see cref="ReusableBlockingJob"/> to block a thread,
/// or <see cref="ReusableJob"/> if nobody waits for an individual job.
/// </para>
/// <para>
/// Set your properties before adding the job, and do not change the job until it has finished.
/// Properties keep their values when a job is reused, so set all of them after renting a job.
/// </para>
/// <para>
/// Jobs are compared by reference. A copy made with a <c>with</c> expression has the same property values, but is a new job in the <see cref="ReusableJobState.Initial"/> state.
/// The compiler generates <c>GetHashCode()</c> from the properties of a derived record; override it to call the base method if you use jobs as keys.
/// </para>
/// </remarks>
public record class ReusableJob
{
    /// <summary>
    /// Throws the exception for a job that cannot be waited for. Used by the wait methods of the job types.
    /// </summary>
    /// <exception cref="InvalidOperationException">Always thrown.</exception>
    [DoesNotReturn]
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ThrowNoSynchronizationPrimitive()
        => throw new InvalidOperationException("Failed to obtain the job's synchronization primitive");

#pragma warning disable SA1401 // Fields should be private
#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
    internal byte state;
#pragma warning restore SA1307 // Accessible fields should begin with upper-case letter
#pragma warning restore SA1401 // Fields should be private

    /// <summary>
    /// Gets the current state of this job. After a wait, use it to tell <see cref="ReusableJobState.Completed"/> from <see cref="ReusableJobState.Aborted"/>.
    /// </summary>
    /// <remarks>
    /// Do not poll this value to detect the end of a job. It is set shortly before the worker has finished with the job, and <see cref="ReusableJobState.Completed"/> can still change to <see cref="ReusableJobState.Aborted"/>.
    /// Wait for the job instead.
    /// </remarks>
    public ReusableJobState State
    {
        get => (ReusableJobState)Volatile.Read(ref this.state);
        internal set => Volatile.Write(ref this.state, (byte)value);
    }

    /// <summary>
    /// Gets the options that were specified when the job was rented.
    /// </summary>
    public ReusableJobOptions Options { get; internal set; }

    /// <summary>
    /// Gets a value indicating whether the worker returns this job to the pool when it finishes.
    /// </summary>
    public bool ReturnsToPoolOnCompletion => (this.Options & ReusableJobOptions.ReturnToPoolOnCompletion) != 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableJob"/> class.
    /// </summary>
    /// <remarks>Normally called by <see cref="ReusableJobWorker{TJob}.Rent(ReusableJobOptions)"/>. A derived type needs a public parameterless constructor.</remarks>
    public ReusableJob()
    {
        this._PrepareSynchronizationPrimitive();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ReusableJob"/> class for a <c>with</c> expression.
    /// </summary>
    /// <param name="original">The copied job. Its state, options, and wait primitive are not copied.</param>
    /// <exception cref="ArgumentNullException"><paramref name="original"/> is <see langword="null"/>.</exception>
    protected ReusableJob(ReusableJob original)
    {
        ArgumentNullException.ThrowIfNull(original);
        this._PrepareSynchronizationPrimitive();
    }

    /// <summary>
    /// Determines whether the specified job is this instance.
    /// </summary>
    /// <param name="other">The job to compare.</param>
    /// <returns><see langword="true"/> if <paramref name="other"/> is this instance; otherwise, <see langword="false"/>.</returns>
    /// <remarks>Jobs are compared by reference, because their contents change while they are processed and reused.</remarks>
    public virtual bool Equals(ReusableJob? other)
        => ReferenceEquals(this, other);

    /// <summary>
    /// Gets a hash code that identifies this instance and does not change.
    /// </summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
        => RuntimeHelpers.GetHashCode(this);

    /*/// <summary>
    /// Resets the job to its initial state, allowing it to be reused for another execution.<br/>
    /// This method is intended to be overridden by derived classes to reset custom user-defined state.<br/>
    /// The base implementation is empty and does nothing.
    /// </summary>
    public virtual void OnReturnToPool()
    {
    }*/

    /// <summary>
    /// Prepares the synchronization primitive.
    /// </summary>
    internal virtual void _PrepareSynchronizationPrimitive()
    {
    }

    /// <summary>
    /// Sets the synchronization primitive.
    /// </summary>
    internal virtual void _SetSynchronizationPrimitive()
    {
    }

    /// <summary>
    /// Resets the synchronization primitive.
    /// </summary>
    internal virtual void _ResetSynchronizationPrimitive()
    {
    }
}
