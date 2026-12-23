// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Arc.Threading;

/// <summary>
/// Wakes the processing loop of a worker: an allocation-free <see cref="AsyncPulseEvent"/> for exactly one consumer.
/// </summary>
/// <remarks>
/// The instance itself is the source of every wait, so the consumer must await each wait exactly once before it starts the next one.
/// <see cref="Pulse"/> is thread-safe and never runs the continuation inline. A pulse without a waiter is retained, and further pulses are coalesced into it.
/// </remarks>
internal sealed class WorkerPulse : IValueTaskSource<bool>
{
    private const int StateNone = 0;
    private const int StatePulsed = 1; // A pulse is retained.
    private const int StateWaiting = 2; // The source is armed; the pulse that leaves this state completes it.

    private ManualResetValueTaskSourceCore<bool> source = new() { RunContinuationsAsynchronously = true }; // Mutable struct: must not be readonly.
    private int state;
    private CancellationToken cancellationToken; // This and the registration are accessed only by the consumer.
    private CancellationTokenRegistration registration;

    /// <summary>
    /// Releases the waiting consumer, or retains the pulse for its next wait.
    /// </summary>
    public void Pulse()
    {
        while (true)
        {
            var current = Volatile.Read(ref this.state);
            if (current == StatePulsed)
            {// Already pulsed. Check again after a full fence, as AsyncPulseEvent.Pulse() does, so the consumer of that pulse sees the caller's preceding writes.
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref this.state) == StatePulsed)
                {
                    return;
                }
            }
            else if (Interlocked.CompareExchange(ref this.state, current == StateWaiting ? StateNone : StatePulsed, current) == current)
            {
                if (current == StateWaiting)
                {
                    this.source.SetResult(true);
                }

                return;
            }
        }
    }

    /// <summary>
    /// Waits for a pulse or cancellation.
    /// </summary>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns><see langword="true"/> if a pulse was consumed; <see langword="false"/> if <paramref name="cancellationToken"/> is canceled.</returns>
    public ValueTask<bool> WaitAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new(false);
        }

        if (Volatile.Read(ref this.state) != StatePulsed)
        {
            this.source.Reset(); // Must precede StateWaiting: a pulse may complete the source as soon as that state is visible.
            if (Interlocked.CompareExchange(ref this.state, StateWaiting, StateNone) == StateNone)
            {
                this.cancellationToken = cancellationToken;
                this.registration = cancellationToken.UnsafeRegister(static state => ((WorkerPulse)state!).Pulse(), this);
                return new(this, this.source.Version);
            }
        }

        // Consume the retained pulse. Only the consumer leaves StatePulsed. Full fence: what was written before the pulse must be visible from here on.
        Interlocked.Exchange(ref this.state, StateNone);
        return new(true);
    }

    bool IValueTaskSource<bool>.GetResult(short token)
    {
        this.registration.Unregister(); // Does not wait for a running callback; its pulse is harmless.
        this.registration = default;
        this.source.GetResult(token);
        return !this.cancellationToken.IsCancellationRequested;
    }

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
        => this.source.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => this.source.OnCompleted(continuation, state, token, flags);
}
