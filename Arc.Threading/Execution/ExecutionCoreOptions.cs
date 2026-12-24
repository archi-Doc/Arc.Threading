// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;

namespace Arc.Threading;

/// <summary>
/// Specifies when a <see cref="TaskCore"/>, <see cref="ThreadCore"/>, or <see cref="ReusableJobWorker{TJob}"/> starts, and whether it disposes itself.
/// </summary>
/// <remarks>By default, a core starts in its constructor and disposes itself when its delegate exits. Combine flags to change this.</remarks>
[Flags]
public enum ExecutionCoreOptions : byte
{
    /// <summary>
    /// Starts immediately, and disposes the core when its delegate exits or when the start is skipped because the core was already canceled.
    /// </summary>
    None = 0,

    /// <summary>
    /// Does not start until <see cref="ExecutionSignal.Start"/> is sent to the core or to a group that contains it.
    /// </summary>
    /// <remarks>
    /// A core that never receives the signal is not disposed automatically, even after it is canceled. Its owner must dispose it.
    /// </remarks>
    DelayedStart = 1 << 0,

    /// <summary>
    /// Never disposes the core automatically. The core stays in the tree after its delegate exits, and its owner must dispose it.
    /// </summary>
    NoDisposeOnCompletion = 1 << 1,
}
