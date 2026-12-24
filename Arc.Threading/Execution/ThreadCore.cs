// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Runs a synchronous delegate on a dedicated thread, as a node of an execution tree. Use it for blocking work.
/// </summary>
/// <remarks>
/// <para>
/// The thread starts in the constructor unless <see cref="ExecutionCoreOptions.DelayedStart"/> is set.
/// It is a foreground thread, so it keeps the process alive until the delegate returns.
/// To change thread settings such as <see cref="System.Threading.Thread.IsBackground"/> or <see cref="System.Threading.Thread.Name"/> before the start,
/// create the core with <see cref="ExecutionCoreOptions.DelayedStart"/>, set them on <see cref="Thread"/>, and send <see cref="ExecutionSignal.Start"/>.
/// </para>
/// <para>
/// The delegate must return when termination is requested. An <see cref="OperationCanceledException"/> that escapes after the request is a normal exit.
/// Any other exception is unhandled and terminates the process.
/// </para>
/// <para>
/// The core disposes itself when the delegate exits, unless <see cref="ExecutionCoreOptions.NoDisposeOnCompletion"/> is set.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var reader = new ThreadCore(root, core =>
/// {
///     while (core.CanContinue)
///     {
///         Thread.Sleep(100); // Blocking work.
///     }
/// });
///
/// reader.RequestTermination();
/// await reader.WaitForTerminationAsync();
/// </code>
/// </example>
public class ThreadCore : ExecutionCore
{
    private const int StateCreated = 0;
    private const int StateStarted = 1;
    private const int StateAbandoned = 2; // Cancellation won the start race; the thread never starts.

    private readonly Action<ThreadCore> method;
    private int state;
    private bool keepAbandonedCore; // Set while this constructor starts a derived instance, whose constructor has not run yet.

    /// <summary>
    /// Gets a value indicating whether the thread has exited, or will never run because this core was canceled before it started.
    /// </summary>
    public override bool IsTerminated
    {
        get
        {
            // Read cancellation before the state: a start claimed after this read observes the cancellation and abandons the thread.
            var canceled = this.IsCancellationRequested;
            var state = Volatile.Read(ref this.state);
            return state == StateAbandoned || (canceled && state == StateCreated) ||
                (this.Thread is { } thread && (thread.ThreadState & ThreadState.Stopped) != 0);
        }
    }

    /// <summary>
    /// Gets the thread that runs the delegate.
    /// </summary>
    /// <remarks>
    /// Do not start this thread yourself; send <see cref="ExecutionSignal.Start"/>.
    /// With <see cref="ExecutionCoreOptions.DelayedStart"/>, thread settings can be changed before the start.
    /// </remarks>
    public Thread Thread { get; }

    /// <summary>
    /// Gets the options passed to the constructor.
    /// </summary>
    public ExecutionCoreOptions Options { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ThreadCore"/> class and starts it unless <see cref="ExecutionCoreOptions.DelayedStart"/> is set.
    /// </summary>
    /// <param name="parent">The parent group. Pass an <see cref="ExecutionRoot"/> for top-level work.</param>
    /// <param name="method">The delegate to run on the thread. It receives this core. Do not pass an <c>async</c> lambda; use <see cref="TaskCore"/> for asynchronous work.</param>
    /// <param name="options">Specifies when the core starts and whether it disposes itself.</param>
    /// <exception cref="ArgumentNullException"><paramref name="parent"/> or <paramref name="method"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>
    /// <para>
    /// If <paramref name="parent"/> is terminated, the delegate never runs.
    /// With the default options, an instance of exactly <see cref="ThreadCore"/> is then disposed before the constructor returns.
    /// An instance of a derived type is not, so its owner must dispose it.
    /// </para>
    /// <para>
    /// In a derived type, the delegate may start before the derived constructor body runs.
    /// If it uses fields set there, specify <see cref="ExecutionCoreOptions.DelayedStart"/> and send <see cref="ExecutionSignal.Start"/> at the end of the derived constructor.
    /// </para>
    /// </remarks>
    public ThreadCore(ExecutionGroup parent, Action<ThreadCore> method, ExecutionCoreOptions options = default)
        : base(ValidateArguments(parent, method))
    {
        this.method = method;
        this.Options = options;

        this.Thread = new Thread(static state =>
        {
            var core = (ThreadCore)state!;
            try
            {
                core.method(core);
            }
            catch (OperationCanceledException) when (core.IsCancellationRequested)
            {// Cooperative termination is a normal exit, not an unhandled exception.
            }
            finally
            {
                if ((core.Options & ExecutionCoreOptions.NoDisposeOnCompletion) == 0)
                {
                    // Do not join this thread from Dispose().
                    // DisposeOnCompletion calls Dispose from the thread itself.
                    core.Dispose();
                }
            }
        });

        if ((this.Options & ExecutionCoreOptions.DelayedStart) == 0)
        {
            this.keepAbandonedCore = this.GetType() != typeof(ThreadCore);
            try
            {
                this.SendSignal(ExecutionSignal.Start);
            }
            finally
            {
                this.keepAbandonedCore = false;
            }
        }
    }

    /// <summary>
    /// Starts the thread when <see cref="ExecutionSignal.Start"/> is received for the first time. Other signals are ignored.
    /// </summary>
    /// <param name="signal">The received signal.</param>
    /// <remarks>
    /// If this core was canceled before it started, the delegate never runs.
    /// The core is then disposed unless <see cref="ExecutionCoreOptions.NoDisposeOnCompletion"/> is set, or unless this is the automatic start of a derived instance in the constructor.
    /// The signal is ignored after disposal.
    /// </remarks>
    /// <exception cref="ThreadStateException">The thread was started directly instead of through this signal.</exception>
    public override void OnSignalReceived(ExecutionSignal signal)
    {
        if (signal != ExecutionSignal.Start || this.IsDisposed)
        {
            return;
        }

        var thread = this.Thread;
        if (thread is null)
        {// A group broadcast reached this core during base construction.
            return;
        }

        if (this.IsCancellationRequested)
        {// Canceled before start: the delegate never runs, so its self-dispose never runs either.
            if (Interlocked.CompareExchange(ref this.state, StateAbandoned, StateCreated) == StateCreated)
            {
                this.DisposeUnstarted();
            }

            return;
        }

        if (Interlocked.CompareExchange(ref this.state, StateStarted, StateCreated) != StateCreated)
        {
            return;
        }

        if (this.IsCancellationRequested)
        {// Canceled after the check above; IsTerminated may already have reported this core as terminated.
            Volatile.Write(ref this.state, StateAbandoned);
            this.DisposeUnstarted();
            return;
        }

        try
        {
            thread.Start(this);
        }
        catch
        {
            // Allow a later Start signal to retry only while the thread is still unstarted.
            // A thread that was started directly keeps the started state, so IsTerminated waits for its actual exit.
            if ((thread.ThreadState & ThreadState.Unstarted) != 0)
            {
                Volatile.Write(ref this.state, StateCreated);
            }

            throw;
        }
    }

    private void DisposeUnstarted()
    {
        if ((this.Options & ExecutionCoreOptions.NoDisposeOnCompletion) == 0 && !this.keepAbandonedCore)
        {// A derived Dispose(bool) must not run before the derived constructor body.
            this.Dispose();
        }
    }
}
