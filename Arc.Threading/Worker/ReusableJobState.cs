// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Arc.Threading;

/// <summary>
/// Specifies the state of a <see cref="ReusableJob"/>.
/// </summary>
/// <remarks>
/// A job normally goes through <see cref="Initial"/>, <see cref="Pending"/>, <see cref="Running"/>, <see cref="Completed"/>, and <see cref="Pooled"/>.
/// It becomes <see cref="Aborted"/> instead of <see cref="Completed"/> if it fails or is never processed.
/// </remarks>
public enum ReusableJobState : byte
{
    /// <summary>
    /// The job was created or rented, and can be changed and added to a worker.
    /// </summary>
    Initial,

    /// <summary>
    /// The job is in the queue of a worker.
    /// </summary>
    Pending,

    /// <summary>
    /// The job is being processed.
    /// </summary>
    Running,

    /// <summary>
    /// The job was processed without an exception.
    /// </summary>
    Completed,

    /// <summary>
    /// The job failed with an exception, or was not processed because the worker stopped.
    /// </summary>
    Aborted,

    /// <summary>
    /// The job was returned to the pool and must not be used.
    /// </summary>
    Pooled,
}
