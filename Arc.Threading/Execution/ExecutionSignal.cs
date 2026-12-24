// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Arc.Threading;

/// <summary>
/// Handles a signal sent to an execution, in place of <see cref="ExecutionCore.OnSignalReceived(ExecutionSignal)"/>.
/// </summary>
/// <param name="core">The execution that received the signal.</param>
/// <param name="signal">The received signal.</param>
/// <remarks>
/// A handler replaces the default behavior. On a group, signals are then not forwarded to the children unless the handler does so.
/// </remarks>
public delegate void ExecutionSignalHandler(ExecutionCore core, ExecutionSignal signal);

/// <summary>
/// Specifies a signal sent by <see cref="ExecutionCore.SendSignal(ExecutionSignal)"/>.
/// </summary>
/// <remarks>
/// Only <see cref="Start"/> has a built-in effect. <see cref="Cancel"/> and <see cref="Terminate"/> are notifications for your own handlers;
/// use <see cref="ExecutionCore.RequestTermination(TerminationOptions)"/> to cancel an execution.
/// </remarks>
public enum ExecutionSignal : byte
{
    /// <summary>
    /// Starts a thread or task core that has not started yet. A core starts at most once, and later signals are ignored.
    /// </summary>
    /// <remarks>Needed only for cores created with <see cref="ExecutionCoreOptions.DelayedStart"/> or with a deferred start in a derived constructor.</remarks>
    Start,

    /// <summary>
    /// An application-defined cancellation notification. It does not cancel the execution.
    /// </summary>
    Cancel,

    /// <summary>
    /// An application-defined termination notification. It does not terminate the execution.
    /// </summary>
    Terminate,
}
