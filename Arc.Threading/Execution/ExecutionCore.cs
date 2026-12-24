// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Arc.Collections;

namespace Arc.Threading;

/// <summary>
/// Represents a cancellable node of an execution tree. This is the base class of every execution type.
/// </summary>
/// <remarks>
/// <para>
/// An execution is a <see cref="CancellationTokenSource"/> that also belongs to one <see cref="ExecutionRoot"/> and has a parent group.
/// Termination requests, waits, and signals flow from a group to its children.
/// </para>
/// <para>
/// Choose a type by the work to run:
/// <see cref="TaskCore"/> for an asynchronous loop or operation, <see cref="ThreadCore"/> for blocking work on its own thread,
/// <see cref="ReusableJobWorker{TJob}"/> for many small jobs, <see cref="ExecutionGroup"/> to control several executions together,
/// and <see cref="TaskCompletionCore"/> for an operation that other code marks as completed.
/// Use <see cref="ExecutionCore"/> itself only when a cancellation token tied to a parent is all you need.
/// </para>
/// <para>
/// To stop an execution, call <see cref="RequestTermination(TerminationOptions)"/>, then await <see cref="WaitForTerminationAsync(TerminationOptions, CancellationToken)"/>.
/// Termination is cooperative: running work must check <see cref="CanContinue"/>, observe <see cref="CancellationToken"/>, or use <see cref="TryDelay(TimeSpan, CancellationToken)"/>.
/// </para>
/// <para>
/// <c>Dispose()</c> requests termination and removes the execution from its parent and stack. It does not wait for running work,
/// and ancestors no longer wait for that work either, so wait first if a clean shutdown matters.
/// An instance whose exact type is <see cref="ExecutionCore"/> disposes itself when its termination is requested.
/// </para>
/// <para>
/// The inherited <see cref="CancellationTokenSource.Cancel()"/> and <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> cancel only this execution, not its descendants.
/// An execution created under, or moved to, a terminated parent is terminated immediately. Members can be called from any thread.
/// </para>
/// </remarks>
[DebuggerDisplay("{ToString()}")]
public class ExecutionCore : CancellationTokenSource, IDisposable
{
    private const int WaitInterval = 10;

    private static int lastId; // Source of default identifiers; 0 is reserved for the root and detached executions.

    #region FieldAndProperty

    private readonly ExecutionSignalHandler? signalHandler;

#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
#pragma warning disable SA1401 // Fields should be private
#pragma warning disable SA1202 // Elements should be ordered by access
    private bool disposed;
    private int sourceUsers = 1; // Dispose(bool) and each running CancelSource(); the last one releases the cancellation source.
    internal ExecutionGroup? parent; // Root.SyncObject
#pragma warning restore SA1202 // Elements should be ordered by access
#pragma warning restore SA1401 // Fields should be private
#pragma warning restore SA1307 // Accessible fields should begin with upper-case letter

    /// <summary>
    /// Gets the root of the tree that this execution belongs to. It never changes, even after the execution is detached or disposed.
    /// </summary>
    public ExecutionRoot Root { get; }

    /// <summary>
    /// Gets or sets the display name. The default is an empty string (<c>"Root"</c> for the root).
    /// </summary>
    /// <remarks>
    /// <see cref="ExecutionGroup.GetOrAddGroup(bool, string)"/> finds groups by this name. The name is not applied to the underlying thread.
    /// </remarks>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets the <see cref="ExecutionStack"/> this execution is on, or <see langword="null"/> if it is on none.
    /// </summary>
    /// <remarks>An execution is on at most one stack. Disposal removes it from the stack.</remarks>
    public ExecutionStack? Stack { get; internal set; } // Root.SyncObject

    /// <summary>
    /// Gets or sets the parent group. Setting it moves this execution within the same root.
    /// </summary>
    /// <value>
    /// The parent group, or <see langword="null"/> for the root and for detached or disposed executions.
    /// </value>
    /// <remarks>
    /// <para>
    /// Setting <see langword="null"/> detaches this execution: it keeps running, but ancestors no longer terminate it, signal it, or wait for it.
    /// </para>
    /// <para>
    /// If the new parent is terminated, termination of this execution is requested immediately. The stack is not changed.
    /// Setting the current parent, or setting the parent of the root, has no effect.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The new parent is this execution or one of its descendants, or belongs to a different root.
    /// </exception>
    /// <exception cref="ObjectDisposedException">This execution or the new parent has been disposed.</exception>
    public ExecutionGroup? Parent
    {
        get
        {
            return this.parent;
        }

        set
        {
            var terminateImmediately = false;
            using (this.Root.SyncObject.EnterScope())
            {
                if (this.IsRoot || this.parent == value)
                {
                    return;
                }

                ObjectDisposedException.ThrowIf(this.IsDisposed, this);
                if (value is not null)
                {
                    ObjectDisposedException.ThrowIf(value.IsDisposed, value);
                    if (this.Root != value.Root)
                    {
                        ExecutionExtensions.ThrowDifferentParentException();
                    }

                    if (ReferenceEquals(this, value))
                    {
                        throw new InvalidOperationException("An execution cannot be its own parent.");
                    }

                    if (IsAncestorOf(this, value))
                    {
                        throw new InvalidOperationException("An execution cannot be moved under one of its descendants.");
                    }
                }

                this.parent?.RemoveChildInternal(this);
                if (value is not null)
                {
                    value.AddChildInternal(this);
                    terminateImmediately = value.IsTerminated;
                }
            }

            if (terminateImmediately)
            {
                this.RequestTermination();
            }
        }
    }

    /// <summary>
    /// Gets or sets the identifier used by <see cref="ExecutionGroup.FindChild(int)"/> and <see cref="ExecutionStack.Find(int)"/>.
    /// </summary>
    /// <remarks>
    /// A new execution gets a nonzero value that is unique within the process. The root uses 0, and disposal resets the value to 0.
    /// Uniqueness is not checked for a value that you set.
    /// </remarks>
    public int Id { get; set; }

    /// <summary>
    /// Gets a value indicating whether this execution is the <see cref="ExecutionRoot"/> of its tree.
    /// </summary>
    public bool IsRoot => ReferenceEquals(this, this.Root); // this.Id == 0;

    /// <summary>
    /// Gets or sets a value indicating whether termination requests and waits on an ancestor skip this execution and its subtree.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use it for work that must outlive its siblings. Specify <see cref="TerminationOptions.IncludeIndependent"/> to include independent descendants.
    /// Requests and waits made directly on this execution are not affected, and groups still forward signals to it.
    /// </para>
    /// <para>
    /// Disposing the parent group detaches an independent child without canceling it, so terminate it yourself.
    /// Disposing the <see cref="ExecutionRoot"/> cancels independent descendants too.
    /// </para>
    /// </remarks>
    public bool IsIndependent { get; set; }

    /// <summary>
    /// Gets a value indicating whether the work may continue. It becomes <see langword="false"/> once termination is requested.
    /// </summary>
    /// <remarks>Check this in synchronous loops. In asynchronous loops, <see cref="TryDelay(TimeSpan, CancellationToken)"/> checks it while waiting.</remarks>
    public virtual bool CanContinue => !this.IsCancellationRequested;

    /// <summary>
    /// Gets a value indicating whether this execution has terminated.
    /// </summary>
    /// <remarks>
    /// <see cref="TaskCore"/> and <see cref="ThreadCore"/> report <see langword="true"/> once their delegate has exited, or if it will never run because of a cancellation before the start.
    /// Other executions have no work of their own, so they report <see langword="true"/> as soon as cancellation is requested.
    /// <see cref="WaitForTerminationAsync(TimeSpan, TerminationOptions, CancellationToken)"/> waits for this value.
    /// </remarks>
    public virtual bool IsTerminated => this.IsCancellationRequested;

    /// <summary>
    /// Gets a value indicating whether this instance has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref this.disposed);

    /// <summary>
    /// Gets the token that is canceled when termination of this execution is requested. Pass it to cancellable operations.
    /// </summary>
    /// <remarks>
    /// <see cref="ExecutionExtensions.AsExecutionCore(System.Threading.CancellationToken)"/> recovers this execution from the token.
    /// Unlike <see cref="CancellationTokenSource.Token"/>, this property does not throw after disposal.
    /// </remarks>
    public CancellationToken CancellationToken => ExecutionExtensions.ToCancellationToken(this);

    /// <summary>
    /// Gets the same token as <see cref="CancellationToken"/>.
    /// </summary>
    /// <remarks>This property hides <see cref="CancellationTokenSource.Token"/> and, unlike it, does not throw after disposal.</remarks>
    public new CancellationToken Token => ExecutionExtensions.ToCancellationToken(this);

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionCore"/> class and attaches it to a parent group.
    /// </summary>
    /// <param name="parent">The parent group. An <see cref="ExecutionRoot"/> is also a group.</param>
    /// <param name="signalHandler">
    /// An optional handler for signals. <see cref="SendSignal(ExecutionSignal)"/> calls it instead of <see cref="OnSignalReceived(ExecutionSignal)"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>
    /// If <paramref name="parent"/> is terminated, this execution is terminated before the constructor returns.
    /// An instance whose exact type is <see cref="ExecutionCore"/> is then also disposed.
    /// </remarks>
    public ExecutionCore(ExecutionGroup parent, ExecutionSignalHandler? signalHandler = default)
        : this(parent, null, false, signalHandler)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionCore"/> class, attaches it to a parent group, and sets its independence.
    /// </summary>
    /// <param name="parent">The parent group. An <see cref="ExecutionRoot"/> is also a group.</param>
    /// <param name="isIndependent">
    /// <see langword="true"/> to exclude this execution from termination requests and waits on its ancestors. See <see cref="IsIndependent"/>.
    /// </param>
    /// <param name="signalHandler">
    /// An optional handler for signals. <see cref="SendSignal(ExecutionSignal)"/> calls it instead of <see cref="OnSignalReceived(ExecutionSignal)"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>
    /// If <paramref name="parent"/> is terminated, this execution is terminated before the constructor returns.
    /// An instance whose exact type is <see cref="ExecutionCore"/> is then also disposed.
    /// </remarks>
    public ExecutionCore(ExecutionGroup parent, bool isIndependent, ExecutionSignalHandler? signalHandler = default)
        : this(parent, null, isIndependent, signalHandler)
    {
    }

    internal ExecutionCore(ExecutionGroup parent, ExecutionStack? stack, bool isIndependent, ExecutionSignalHandler? signalHandler)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (stack is not null && stack.Root != parent.Root)
        {
            ExecutionExtensions.ThrowDifferentRootException();
        }

        this.Root = parent.Root;
        this.IsIndependent = isIndependent;
        this.signalHandler = signalHandler;
        bool terminateImmediately;
        using (this.Root.SyncObject.EnterScope())
        {
            ObjectDisposedException.ThrowIf(parent.IsDisposed, parent);
            /*while (true)
            {
                var id = Random.Shared.NextInt64();
                if (this.Root.IdToCore.TryAdd(id, this))
                {
                    this.Id = id;
                    break;
                }
            }*/
            int id;
            do
            {
                id = Interlocked.Increment(ref lastId);
            }
            while (id == 0);

            this.Id = id;
            stack?.AddInternal(this);
            parent.AddChildInternal(this);
            terminateImmediately = parent.IsTerminated;
        }

        if (terminateImmediately)
        {
            this.RequestTermination();
        }
    }

    private protected ExecutionCore()
    {// Root
        this.Root = (ExecutionRoot)this;
        this.Name = "Root";
        this.Id = 0;
        // this.Root.IdToCore[0] = this;
    }

    /// <summary>
    /// Waits for the specified time, and ends early without throwing if termination of this execution is requested.
    /// </summary>
    /// <param name="millisecondsDelay">The number of milliseconds to wait, or <see cref="Timeout.Infinite"/> to wait until canceled.</param>
    /// <param name="cancellationToken">An additional token that ends the wait.</param>
    /// <returns>
    /// <see langword="true"/> if the time elapsed; <see langword="false"/> if termination was requested or <paramref name="cancellationToken"/> was canceled.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="millisecondsDelay"/> is negative other than <see cref="Timeout.Infinite"/>.
    /// </exception>
    /// <remarks>See <see cref="TryDelay(TimeSpan, CancellationToken)"/> for the usual loop.</remarks>
    public Task<bool> TryDelay(int millisecondsDelay, CancellationToken cancellationToken = default)
        => this.TryDelay(TimeSpan.FromMilliseconds(millisecondsDelay), cancellationToken);

    /// <summary>
    /// Waits for the specified time, and ends early without throwing if termination of this execution is requested.
    /// </summary>
    /// <param name="delay">The time to wait, or <see cref="Timeout.InfiniteTimeSpan"/> to wait until canceled.</param>
    /// <param name="cancellationToken">An additional token that ends the wait.</param>
    /// <returns>
    /// <see langword="true"/> if the time elapsed; <see langword="false"/> if termination was requested or <paramref name="cancellationToken"/> was canceled.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="delay"/> is negative other than <see cref="Timeout.InfiniteTimeSpan"/>, or exceeds the range supported by <see cref="Task.Delay(TimeSpan)"/>.
    /// </exception>
    /// <example>
    /// The usual loop of a periodic task:
    /// <code>
    /// _ = new TaskCore(root, async core =>
    /// {
    ///     while (await core.TryDelay(TimeSpan.FromSeconds(1)))
    ///     {
    ///         Console.WriteLine("Tick");
    ///     }
    /// });
    /// </code>
    /// </example>
    public async Task<bool> TryDelay(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (delay < TimeSpan.Zero && delay != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(delay));
        }

        var internalToken = this.CancellationToken;
        if (internalToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (delay == TimeSpan.Zero)
        {
            return true;
        }

        var needsLink = cancellationToken.CanBeCanceled && cancellationToken != internalToken;
        using var linkedSource = needsLink ? CancellationTokenSource.CreateLinkedTokenSource(internalToken, cancellationToken) : null;

        // Cancellation is an expected result, so read it from the task status instead of throwing and catching an exception.
        var delayTask = Task.Delay(delay, linkedSource?.Token ?? internalToken);
        await delayTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return delayTask.IsCompletedSuccessfully;
    }

    /// <summary>
    /// Waits without a time limit until this execution, or the work under this group, has terminated. Does not request termination.
    /// </summary>
    /// <param name="options">Selects whether independent descendants are waited for.</param>
    /// <param name="cancellationToken">A token that ends the wait. It does not affect the execution.</param>
    /// <returns><see langword="true"/> if termination was observed; <see langword="false"/> if <paramref name="cancellationToken"/> was canceled first.</returns>
    /// <remarks>See <see cref="WaitForTerminationAsync(TimeSpan, TerminationOptions, CancellationToken)"/> for what is waited for.</remarks>
    public Task<bool> WaitForTerminationAsync(TerminationOptions options = default, CancellationToken cancellationToken = default)
        => this.WaitForTerminationAsync(Timeout.InfiniteTimeSpan, options, cancellationToken);

    /// <summary>
    /// Waits up to the specified time until this execution, or the work under this group, has terminated. Does not request termination.
    /// </summary>
    /// <param name="millisecondsTimeout">The maximum number of milliseconds to wait, <see cref="Timeout.Infinite"/> to wait indefinitely, or 0 to check once.</param>
    /// <param name="options">Selects whether independent descendants are waited for.</param>
    /// <param name="cancellationToken">A token that ends the wait. It does not affect the execution.</param>
    /// <returns><see langword="true"/> if termination was observed; <see langword="false"/> if the timeout elapsed or <paramref name="cancellationToken"/> was canceled first.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="millisecondsTimeout"/> is negative other than <see cref="Timeout.Infinite"/>.
    /// </exception>
    /// <remarks>See <see cref="WaitForTerminationAsync(TimeSpan, TerminationOptions, CancellationToken)"/> for what is waited for.</remarks>
    public Task<bool> WaitForTerminationAsync(int millisecondsTimeout, TerminationOptions options = default, CancellationToken cancellationToken = default)
        => this.WaitForTerminationAsync(TimeSpan.FromMilliseconds(millisecondsTimeout), options, cancellationToken);

    /// <summary>
    /// Waits up to the specified time until this execution, or the work under this group, has terminated. Does not request termination.
    /// </summary>
    /// <param name="timeout">The maximum time to wait, <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, or <see cref="TimeSpan.Zero"/> to check once.</param>
    /// <param name="options">Selects whether independent descendants are waited for.</param>
    /// <param name="cancellationToken">A token that ends the wait. It does not affect the execution.</param>
    /// <returns><see langword="true"/> if termination was observed; <see langword="false"/> if the timeout elapsed or <paramref name="cancellationToken"/> was canceled first.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="timeout"/> is negative other than <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Call <see cref="RequestTermination(TerminationOptions)"/> first; otherwise this waits until the work ends by itself.
    /// A non-group execution is waited for until <see cref="IsTerminated"/> is <see langword="true"/>.
    /// A group is only a container: its non-group descendants are waited for, and its own state is ignored, so an empty group counts as terminated.
    /// </para>
    /// <para>
    /// Independent descendants and their subtrees are skipped unless <see cref="TerminationOptions.IncludeIndependent"/> is specified.
    /// Executions that were detached or disposed are no longer in the tree and are not waited for.
    /// <see cref="ExecutionRoot"/> also terminates its <see cref="ExecutionRoot.BaseGroup"/> in this method.
    /// </para>
    /// <para>
    /// The result does not tell whether the work succeeded. Do not await this from the work that is being waited for, because it would wait for itself.
    /// The state is checked about every 10 milliseconds.
    /// </para>
    /// </remarks>
    public virtual async Task<bool> WaitForTerminationAsync(TimeSpan timeout, TerminationOptions options = default, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        PeriodicTimer? timer = null; // Created on the first poll and reused, so each poll does not allocate a delay.
        try
        {
            while (true)
            {
                using (this.Root.SyncObject.EnterScope())
                {
                    if (!HasActiveExecution(this, options))
                    {
                        return true;
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                var interval = TimeSpan.FromMilliseconds(WaitInterval);
                if (timeout != Timeout.InfiniteTimeSpan)
                {
                    var remaining = timeout - Stopwatch.GetElapsedTime(startTimestamp);
                    if (remaining <= TimeSpan.Zero)
                    {
                        return false;
                    }

                    if (remaining < interval)
                    {// Round up to whole milliseconds: a sub-millisecond period is invalid and a truncated delay would spin.
                        interval = TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds));
                    }
                }

                if (timer is null)
                {
                    timer = new PeriodicTimer(interval);
                }
                else if (timer.Period != interval)
                {
                    timer.Period = interval;
                }

                await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false); // Always true: the timer is disposed only below.
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            timer?.Dispose();
        }

        static bool HasActiveExecution(ExecutionCore core, TerminationOptions options)
        {
            if (core is ExecutionGroup group)
            {// ExecutionGroup is treated as a container. This method waits for non-group executions only.
                if (group.ChildCount > 0)
                {
                    var children = group.GetChildrenArrayInternal();
                    foreach (var x in children)
                    {// Like RequestTermination(), IsIndependent excludes descendants only, not the target itself.
                        if ((!x.IsIndependent || (options & TerminationOptions.IncludeIndependent) != 0) &&
                            HasActiveExecution(x, options))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }

            return !core.IsTerminated;
        }
    }

    /// <summary>
    /// Sends a signal to this execution. For a group, the signal is forwarded to all children by default.
    /// </summary>
    /// <param name="signal">The signal to send.</param>
    /// <remarks>
    /// Calls the signal handler passed to the constructor, or <see cref="OnSignalReceived(ExecutionSignal)"/> if there is none.
    /// A handler on a group therefore replaces forwarding to its children.
    /// The signal is processed synchronously on the calling thread, and exceptions propagate to the caller.
    /// Only <see cref="ExecutionSignal.Start"/> has a built-in effect; use <see cref="RequestTermination(TerminationOptions)"/> to cancel.
    /// </remarks>
    public void SendSignal(ExecutionSignal signal)
    {
        if (this.signalHandler is null)
        {
            this.OnSignalReceived(signal);
        }
        else
        {
            this.signalHandler.Invoke(this, signal);
        }
    }

    /// <summary>
    /// Handles a signal sent by <see cref="SendSignal(ExecutionSignal)"/>. Override it to react to signals; do not call it directly.
    /// </summary>
    /// <param name="signal">The received signal.</param>
    /// <remarks>
    /// The base implementation does nothing. It is not called if a signal handler was passed to the constructor.
    /// When you override it in a type derived from <see cref="TaskCore"/>, <see cref="ThreadCore"/>, or <see cref="ExecutionGroup"/>,
    /// call the base method to keep the start handling or the forwarding to children.
    /// </remarks>
    public virtual void OnSignalReceived(ExecutionSignal signal)
    {
    }

    /// <summary>
    /// Requests termination of this execution and its descendants, and returns without waiting for running work.
    /// </summary>
    /// <param name="options">
    /// Selects whether independent descendants are included. By default, they and their subtrees are skipped.
    /// </param>
    /// <remarks>
    /// <para>
    /// This cancels <see cref="CancellationToken"/> of each target. This execution itself is always canceled, even if it is independent.
    /// Executions attached during the request are canceled too. Repeated calls are harmless, and calls after disposal have no effect.
    /// </para>
    /// <para>
    /// Cancellation callbacks run synchronously on the calling thread, and their exceptions are ignored.
    /// Use <see cref="WaitForTerminationAsync(TimeSpan, TerminationOptions, CancellationToken)"/> to wait until the work has exited.
    /// </para>
    /// </remarks>
    public void RequestTermination(TerminationOptions options = default)
    {
        if (this.IsDisposed)
        {
            return;
        }

        this.RequestTerminationCore(false, options);
    }

    /// <summary>
    /// Returns a short string for debugging.
    /// </summary>
    /// <returns>The name and the lower 16 bits of the identifier in hexadecimal.</returns>
    public override string ToString()
    {
        return $"Core {this.Name} {(ushort)this.Id:x4}"; // Display only the lower 16 bits to keep DebuggerDisplay compact.
    }

    /// <summary>
    /// Checks the arguments of a derived constructor before the execution is attached to its parent.
    /// </summary>
    /// <param name="parent">The parent group.</param>
    /// <param name="method">The execution delegate.</param>
    /// <returns><paramref name="parent"/>, so that the call can be used in a <c>base(...)</c> argument.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> or <paramref name="method"/> is <see langword="null"/>.</exception>
    protected static ExecutionGroup ValidateArguments(ExecutionGroup parent, Delegate method)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(method);
        return parent;
    }

    /// <summary>
    /// Requests termination, removes this execution from its parent and stack, and releases its resources. Does not wait for running work.
    /// </summary>
    /// <param name="disposing"><see langword="true"/> to release both managed and unmanaged resources; <see langword="false"/> to release only unmanaged resources.</param>
    /// <remarks>
    /// <para>
    /// Non-independent descendants are canceled and detached. They are not disposed by this method, but types that dispose themselves still do so,
    /// such as thread and task cores when their delegates exit. Independent children are detached without being canceled.
    /// </para>
    /// <para>
    /// The identifiers of this execution and its non-independent descendants are reset to 0. Repeated calls have no effect.
    /// An override must call the base method.
    /// </para>
    /// </remarks>
    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref this.disposed, true))
        {
            return;
        }

        if (disposing)
        {
            this.RequestTerminationCore(remove: true, default);
            this.ReleaseSource(); // Calls base.Dispose(true), now or when a concurrent cancellation has finished.
        }
        else
        {
            base.Dispose(false);
        }
    }

    private static bool IsAncestorOf(ExecutionCore ancestor, ExecutionCore core)
    {
        var current = core.parent;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = current.parent;
        }

        return false;
    }

    /// <summary>
    /// Collects the executions of a subtree that are not canceled yet, descendants first. Requires <c>Root.SyncObject</c>.
    /// </summary>
    private static void CollectUncanceledInternal(ref TemporaryList<ExecutionCore> list, ExecutionCore core, TerminationOptions options)
    {
        if (core is ExecutionGroup group)
        {
            foreach (var x in group.GetChildrenSpanInternal())
            {
                if (!x.IsIndependent ||
                    (options & TerminationOptions.IncludeIndependent) != 0)
                {
                    CollectUncanceledInternal(ref list, x, options);
                }
            }
        }

        if (!core.IsCancellationRequested)
        {
            list.Add(core);
        }
    }

    /// <summary>
    /// Clears the parents, stacks, and identifiers of a subtree. Independent children only lose their parent. Requires <c>Root.SyncObject</c>.
    /// </summary>
    private static void DetachInternal(ExecutionCore core)
    {
        if (core is ExecutionGroup group)
        {// The traversal never adds or removes children of the group being iterated, so the list can be iterated without a snapshot.
            foreach (var x in group.GetChildrenSpanInternal())
            {
                if (x.IsIndependent)
                {
                    x.parent = null;
                }
                else
                {
                    DetachInternal(x);
                }
            }

            group.ClearInternal();
        }

        // core.Root.IdToCore.Remove(core.Id);
        core.Stack?.RemoveInternal(core); // core.Stack is cleared inside the called method.

        core.Id = 0;
        core.parent = default;
    }

    private void RequestTerminationCore(bool remove, TerminationOptions options)
    {
        if (this is not ExecutionGroup)
        {// No descendants: only disposal needs the lock.
            if (remove)
            {// Detach before canceling.
                using (this.Root.SyncObject.EnterScope())
                {
                    this.parent?.RemoveChildInternal(this);
                    DetachInternal(this);
                }
            }

            if (!this.IsCancellationRequested)
            {
                this.CancelSource();
            }

            return;
        }

        while (true)
        {
            TemporaryList<ExecutionCore> list = default;
            using (this.Root.SyncObject.EnterScope())
            {
                if (remove)
                {// Detach this group first, so lookups (GetOrAddGroup, FindChild, ExecutionStack) no longer return it.
                    this.parent?.RemoveChildInternal(this);
                    this.Stack?.RemoveInternal(this);
                }

                CollectUncanceledInternal(ref list, this, options);
                if (list.Count == 0)
                {
                    if (remove)
                    {// Detach descendants only once the subtree is fully canceled, so work attached to a descendant later terminates immediately.
                        DetachInternal(this);
                    }

                    return;
                }
            }

            foreach (var x in list)
            {
                x.CancelSource();
            }
        }
    }

    /// <summary>
    /// Cancels this execution only, and disposes an instance whose exact type is <see cref="ExecutionCore"/>.
    /// </summary>
    private void CancelSource()
    {
        // Disposing a CancellationTokenSource while another thread is canceling it can drop its callbacks, which would leave their waiters pending forever.
        // Therefore keep the source until Cancel() returns: if this execution is disposed in the meantime, its last user releases the source.
        Interlocked.Increment(ref this.sourceUsers);
        try
        {
            if (!this.IsCancellationRequested)
            {// Not released yet: disposal cancels the source before releasing it.
                ((CancellationTokenSource)this).Cancel();
            }
        }
        catch
        {// Intentionally ignored. Termination must continue.
        }
        finally
        {
            this.ReleaseSource();
            if (this.GetType() == typeof(ExecutionCore))
            {// Automatically remove the ExecutionCore after calling Cancel.
                this.Dispose();
            }
        }
    }

    private void ReleaseSource()
    {
        if (Interlocked.Decrement(ref this.sourceUsers) == 0)
        {
            base.Dispose(true);
        }
    }
}
