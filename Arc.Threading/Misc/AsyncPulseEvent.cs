// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Wakes one asynchronous waiter. Use it to tell a single processing loop that there is something to do.
/// </summary>
/// <remarks>
/// <para>
/// Only one wait can be in progress at a time; a second one throws <see cref="InvalidOperationException"/>. <see cref="Pulse"/> can be called from any thread.
/// </para>
/// <para>
/// By default, a pulse without a waiter is retained and completes the next wait. Several retained pulses count as one,
/// so after each wait process everything that is available, not one item per pulse.
/// Everything written before a pulse is visible after the wait that it completes.
/// </para>
/// <para>
/// Timeout and cancellation return <see langword="false"/> and do not throw. This type does not need to be disposed.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var queue = new System.Collections.Concurrent.ConcurrentQueue&lt;int&gt;();
/// var pulse = new AsyncPulseEvent();
/// _ = new TaskCore(root, async core =>
/// {
///     while (await pulse.WaitAsync(core.CancellationToken))
///     {
///         while (queue.TryDequeue(out var item))
///         {
///             Console.WriteLine(item);
///         }
///     }
/// });
///
/// queue.Enqueue(1); // Write the data first,
/// pulse.Pulse(); // and then wake the loop.
/// </code>
/// </example>
public sealed class AsyncPulseEvent
{
    private static readonly TaskCompletionSource<bool> PulsedSentinel;

    private readonly bool retainPulseIfNoWaiter;
    private TaskCompletionSource<bool>? waiter; // null: No waiter, PulsedSentinel: Pulsed, Other: Waiting

    static AsyncPulseEvent()
    {
        PulsedSentinel = new(); // Completed sentinel that represents a retained pulse.
        PulsedSentinel.SetResult(true);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AsyncPulseEvent"/> class.
    /// </summary>
    /// <param name="retainPulseIfNoWaiter">
    /// <see langword="true"/> to keep a pulse that arrives without a waiter for the next wait; <see langword="false"/> to drop it.
    /// </param>
    public AsyncPulseEvent(bool retainPulseIfNoWaiter = true)
    {
        this.retainPulseIfNoWaiter = retainPulseIfNoWaiter;
    }

    /// <summary>
    /// Completes the current wait. If there is none, the pulse is retained or dropped as specified in the constructor.
    /// </summary>
    /// <remarks>Can be called from any thread. It never blocks, and the waiter does not continue inside this call.</remarks>
    public void Pulse()
    {
        while (true)
        {
            var current = Volatile.Read(ref this.waiter);
            if (current is null && this.retainPulseIfNoWaiter)
            {// No waiter
                if (Interlocked.CompareExchange(ref this.waiter, PulsedSentinel, null) is null)
                {// Retain the pulse.
                    return;
                }
            }
            else if (current is null || ReferenceEquals(current, PulsedSentinel))
            {// Drop the pulse, or already pulsed
                // This path writes nothing, so the read above may have been reordered before the caller's preceding writes. The consumer could then
                // take the retained pulse (or start waiting) without seeing them, and no other pulse would follow. Check again after a full fence.
                Interlocked.MemoryBarrier();
                if (ReferenceEquals(Volatile.Read(ref this.waiter), current))
                {
                    return;
                }
            }
            else
            {// Waiting -> Pulse -> No Waiter
                if (Interlocked.CompareExchange(ref this.waiter, null, current) == current)
                {
                    if (current is Waiter registeredWaiter)
                    {
                        registeredWaiter.Finish(true);
                    }
                    else
                    {
                        current.TrySetResult(true);
                    }

                    return;
                }
            }
        }
    }

    /// <summary>
    /// Waits for a pulse without a time limit.
    /// </summary>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if a pulse was received; <see langword="false"/> if the wait was canceled.
    /// </returns>
    /// <exception cref="InvalidOperationException">Another wait is in progress.</exception>
    /// <remarks>If <paramref name="cancellationToken"/> is already canceled, the result is <see langword="false"/> and a retained pulse is kept.</remarks>
    public Task<bool> WaitAsync(CancellationToken cancellationToken = default)
        => this.WaitAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    /// <summary>
    /// Waits up to the specified time for a pulse.
    /// </summary>
    /// <param name="millisecondsTimeout">The maximum number of milliseconds to wait, -1 to wait indefinitely, or 0 to only check for a retained pulse.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if a pulse was received; <see langword="false"/> if the timeout elapsed or the wait was canceled.
    /// </returns>
    /// <exception cref="InvalidOperationException">Another wait is in progress.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="millisecondsTimeout"/> is less than -1.</exception>
    /// <remarks>If <paramref name="cancellationToken"/> is already canceled, the result is <see langword="false"/> and a retained pulse is kept.</remarks>
    public Task<bool> WaitAsync(int millisecondsTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(millisecondsTimeout, Timeout.Infinite);
        return this.WaitAsync(TimeSpan.FromMilliseconds(millisecondsTimeout), cancellationToken);
    }

    /// <summary>
    /// Waits up to the specified time for a pulse.
    /// </summary>
    /// <param name="timeout">The maximum time to wait, <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, or <see cref="TimeSpan.Zero"/> to only check for a retained pulse.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if a pulse was received; <see langword="false"/> if the timeout elapsed or the wait was canceled.
    /// </returns>
    /// <exception cref="InvalidOperationException">Another wait is in progress.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than -1 ms, or exceeds <see cref="int.MaxValue"/> milliseconds.</exception>
    /// <remarks>If <paramref name="cancellationToken"/> is already canceled, the result is <see langword="false"/> and a retained pulse is kept.</remarks>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        else if (timeout != Timeout.InfiniteTimeSpan &&
            timeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false); // Task.FromCanceled(cancellationToken);
        }

        while (true)
        {
            var current = Volatile.Read(ref this.waiter);
            if (ReferenceEquals(current, PulsedSentinel))
            {// Pulsed
                if (Interlocked.CompareExchange(ref this.waiter, null, PulsedSentinel) == PulsedSentinel)
                {
                    return Task.FromResult(true); // return Task.CompletedTask;
                }

                continue;
            }

            if (current is not null)
            {
                throw new InvalidOperationException("Only one waiter is allowed at a time.");
            }

            if (timeout == TimeSpan.Zero)
            {
                return Task.FromResult(false);
            }

            var needsCleanup = timeout != Timeout.InfiniteTimeSpan || cancellationToken.CanBeCanceled;
            TaskCompletionSource<bool> completion = needsCleanup
                ? new Waiter(this)
                : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref this.waiter, completion, null) != null)
            {
                continue;
            }

            if (!needsCleanup)
            {
                return completion.Task;
            }

            var tcs = (Waiter)completion;
            if (cancellationToken.CanBeCanceled)
            {
                tcs.CancellationRegistration = cancellationToken.UnsafeRegister(Waiter.Cancel, tcs);
            }

            if (timeout != Timeout.InfiniteTimeSpan)
            {
                tcs.TimeoutCts = CancellationTokenPool.Rent(); // new CancellationTokenSource(timeout);
                tcs.TimeoutCts.CancelAfter(timeout);
                tcs.TimeoutRegistration = tcs.TimeoutCts.Token.UnsafeRegister(Waiter.Cancel, tcs);
            }

            // Publish registrations before allowing the winning signal to clean them up.
            tcs.Initialize();
            return tcs.Task;
        }
    }

    private sealed class Waiter : TaskCompletionSource<bool>
    {
        private readonly AsyncPulseEvent owner;
        private int state; // 0: Initializing, 1: Ready, 2: Pulsed, 3: Canceled.

        public CancellationTokenRegistration CancellationRegistration { get; set; }

        public CancellationTokenRegistration TimeoutRegistration { get; set; }

        public CancellationTokenSource? TimeoutCts { get; set; }

        public Waiter(AsyncPulseEvent owner)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            this.owner = owner;
        }

        public static void Cancel(object? state)
        {
            var waiter = (Waiter)state!;
            if (Interlocked.CompareExchange(ref waiter.owner.waiter, null, waiter) == waiter)
            {
                waiter.Finish(false);
            }
        }

        public void Initialize()
        {
            var result = Interlocked.CompareExchange(ref this.state, 1, 0);
            if (result != 0)
            {
                this.CleanupAndComplete(result == 2);
            }
        }

        public void Finish(bool pulsed)
        {
            // Exactly one signal owns this waiter after unlinking it from the event.
            // If registration is still in progress, Initialize performs cleanup instead.
            if (Interlocked.Exchange(ref this.state, pulsed ? 2 : 3) == 1)
            {
                this.CleanupAndComplete(pulsed);
            }
        }

        private void CleanupAndComplete(bool pulsed)
        {
            this.CancellationRegistration.Dispose();
            this.TimeoutRegistration.Dispose();
            if (this.TimeoutCts is { } source)
            {
                CancellationTokenPool.Return(source);
            }

            this.TrySetResult(pulsed);
        }

        // Preserved alternatives from the original cancellation and timeout state classes:
        // cancellationState.Waiter.TrySetCanceled(cancellationState.CancellationToken);
        // cancellationState.Waiter.TrySetCanceled(cancellationState.CancellationToken);
        // timeoutState.Waiter.TrySetException(new TimeoutException());
        // public CancellationToken CancellationToken { get; }
        // this.CancellationToken = cancellationToken;
        /*, CancellationToken cancellationToken*/
    }
}
