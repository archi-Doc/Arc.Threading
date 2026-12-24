// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;

namespace Arc.Threading;

/// <summary>
/// Specifies how a rented job is handled when it finishes. Passed to <see cref="ReusableJobWorker{TJob}.Rent(ReusableJobOptions)"/>.
/// </summary>
[Flags]
public enum ReusableJobOptions : byte
{
    /// <summary>
    /// The caller waits for the job if needed, and then returns it with <see cref="ReusableJobWorker{TJob}.Return(TJob)"/>.
    /// </summary>
    None = 0,

    /// <summary>
    /// The worker returns the job to the pool as soon as it finishes. Use it for fire-and-forget jobs.
    /// </summary>
    /// <remarks>
    /// After <see cref="ReusableJobWorker{TJob}.Add(TJob)"/>, do not wait for, access, or return the job, because it may already be in use again.
    /// </remarks>
    ReturnToPoolOnCompletion = 1 << 1,
}
