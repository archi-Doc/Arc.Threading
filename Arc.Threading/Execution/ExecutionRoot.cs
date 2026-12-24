// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable SA1202 // Elements should be ordered by access

namespace Arc.Threading;

/// <summary>
/// Represents the root of an execution tree. Create one first, usually one per application, and pass it as the parent of other executions.
/// </summary>
/// <remarks>
/// <para>
/// Executions of different roots cannot be mixed in one tree or stack.
/// </para>
/// <para>
/// <see cref="ExecutionCore.RequestTermination(TerminationOptions)"/> on the root cancels the work attached to it,
/// but skips <see cref="BaseGroup"/>, <see cref="IndependentGroup"/>, and other independent descendants unless <see cref="TerminationOptions.IncludeIndependent"/> is specified.
/// Waiting for the root terminates <see cref="BaseGroup"/> but nothing else, so request termination before you wait.
/// </para>
/// <para>
/// <c>Dispose()</c> cancels the whole tree, including independent descendants, and does not wait.
/// </para>
/// </remarks>
/// <example>
/// Shut down the whole tree:
/// <code>
/// var root = new ExecutionRoot();
/// _ = new TaskCore(root, core => core.TryDelay(Timeout.Infinite));
///
/// root.RequestTermination(TerminationOptions.IncludeIndependent);
/// var terminated = await root.WaitForTerminationAsync(TimeSpan.FromSeconds(5), TerminationOptions.IncludeIndependent);
/// root.Dispose();
/// </code>
/// </example>
public class ExecutionRoot : ExecutionGroup
{
    /// <summary>
    /// Gets the lock that synchronizes mutable state owned by this execution tree.
    /// </summary>
    internal Lock SyncObject { get; } = new();

    // internal readonly Dictionary<long, ExecutionCore> IdToCore = new(); // SyncObject

    /// <summary>
    /// Gets the group for base services that other work depends on, such as a logger. It stops only when the root is waited for or disposed.
    /// </summary>
    /// <remarks>
    /// A default termination request on the root skips this group.
    /// <see cref="WaitForTerminationAsync(TimeSpan, TerminationOptions, CancellationToken)"/> on the root cancels its whole subtree and waits for it first.
    /// </remarks>
    public ExecutionGroup BaseGroup { get; }

    /// <summary>
    /// Gets the group for work that has its own lifetime. Termination requests and waits on the root skip it by default.
    /// </summary>
    /// <remarks>
    /// Specify <see cref="TerminationOptions.IncludeIndependent"/> to include it. Disposing the root cancels it.
    /// Use <see cref="GetOrAddUnitGroup(string)"/> to get or create a named group under it.
    /// </remarks>
    public ExecutionGroup IndependentGroup { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionRoot"/> class with its <see cref="BaseGroup"/> and <see cref="IndependentGroup"/>.
    /// </summary>
    public ExecutionRoot()
        : base()
    {
        this.BaseGroup = new(this, true, "Base");
        this.IndependentGroup = new(this, true, "Independent");
    }

    /// <summary>
    /// Terminates <see cref="BaseGroup"/>, and then waits until the work in the tree has terminated.
    /// </summary>
    /// <param name="timeout">The total time to wait, <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, or <see cref="TimeSpan.Zero"/> to check once.</param>
    /// <param name="options">Selects whether independent descendants outside <see cref="BaseGroup"/> are waited for.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns><see langword="true"/> if termination was observed; <see langword="false"/> if the timeout elapsed or <paramref name="cancellationToken"/> was canceled first.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than <see cref="Timeout.InfiniteTimeSpan"/>.</exception>
    /// <remarks>
    /// Only <see cref="BaseGroup"/> and its whole subtree are canceled by this method. Other work is waited for but not canceled,
    /// so call <see cref="ExecutionCore.RequestTermination(TerminationOptions)"/> first with the same options.
    /// The other <c>WaitForTerminationAsync</c> overloads behave the same way on the root.
    /// </remarks>
    public override async Task<bool> WaitForTerminationAsync(TimeSpan timeout, TerminationOptions options = default, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var start = Stopwatch.GetTimestamp();

        // Always request: BaseGroup may already be canceled by a request that skipped its independent descendants.
        this.BaseGroup.RequestTermination(TerminationOptions.IncludeIndependent);

        if (!await this.BaseGroup.WaitForTerminationAsync(timeout, TerminationOptions.IncludeIndependent, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (timeout != Timeout.InfiniteTimeSpan)
        {
            timeout -= Stopwatch.GetElapsedTime(start);
            if (timeout < TimeSpan.Zero)
            {
                timeout = TimeSpan.Zero;
            }
        }

        return await base.WaitForTerminationAsync(timeout, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the independent group with the specified name under <see cref="IndependentGroup"/>, or creates it if there is none.
    /// </summary>
    /// <param name="unitName">The group name, compared using <see cref="StringComparison.Ordinal"/>.</param>
    /// <returns>The existing or new group.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitName"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">A non-independent group with this name exists under <see cref="IndependentGroup"/>.</exception>
    /// <exception cref="ObjectDisposedException"><see cref="IndependentGroup"/> has been disposed.</exception>
    /// <remarks>The returned group may already be terminated. Dispose a terminated group so that the next call creates a new one.</remarks>
    public ExecutionGroup GetOrAddUnitGroup(string unitName)
        => this.IndependentGroup.GetOrAddGroup(true, unitName);

    /// <summary>
    /// Requests termination of the whole tree, including all independent descendants, and releases the resources. Does not wait for running work.
    /// </summary>
    /// <param name="disposing"><see langword="true"/> to release both managed and unmanaged resources; <see langword="false"/> to release only unmanaged resources.</param>
    /// <remarks>
    /// For a clean shutdown, await <see cref="WaitForTerminationAsync(TimeSpan, TerminationOptions, CancellationToken)"/> before disposing the root.
    /// Afterwards, new executions cannot be attached to the root, and those attached to <see cref="BaseGroup"/> or <see cref="IndependentGroup"/> are terminated immediately.
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !this.IsDisposed)
        {// BaseGroup and IndependentGroup are independent, so default termination would only detach them and leave their work running.
            this.RequestTermination(TerminationOptions.IncludeIndependent);
        }

        base.Dispose(disposing);
    }

    /*public ExecutionCore? Find(long id)
    {
        using (this.SyncObject.EnterScope())
        {
            this.IdToCore.TryGetValue(id, out var core);
            return core;
        }
    }

    public bool FindCancellationToken(long id, out CancellationToken cancellationToken)
    {
        if (this.Find(id) is { } core)
        {
            cancellationToken = core.CancellationToken;
            return true;
        }
        else
        {
            cancellationToken = default;
            return false;
        }
    }*/
}
