// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Arc.Threading;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Combines many requests into one delayed run of an asynchronous action. Use it for work such as saving after a burst of changes.
/// </summary>
/// <remarks>
/// <para>
/// The delay starts at the first request, and later requests do not extend it. Requests during the delay are combined into that run.
/// Requests during a run schedule one more run, which also waits for the delay and takes place even if the current run fails. Runs never overlap.
/// </para>
/// <para>
/// The action runs on the thread pool, never inside <see cref="Request"/>. Handle exceptions inside the action, because they are not reported to the caller.
/// Canceling the token drops a run that has not started and makes later requests do nothing. This type does not need to be disposed.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var executor = new DelayedTaskExecutor(
///     async cancellationToken => await Console.Out.WriteLineAsync("Saved"),
///     TimeSpan.FromMilliseconds(100),
///     root.CancellationToken);
/// executor.Request();
/// executor.Request(); // Combined with the first request: "Saved" is printed once.
/// </code>
/// </example>
public sealed class DelayedTaskExecutor
{
    private const int Idle = 0;
    private const int Waiting = 1;
    private const int Running = 2;
    private const int RerunRequested = 3;

    private readonly Func<CancellationToken, Task> action;
    private readonly TimeSpan delay;
    private readonly CancellationToken cancellationToken;
    private int state;

    /// <summary>
    /// Initializes a new instance of the <see cref="DelayedTaskExecutor"/> class. Nothing runs until <see cref="Request"/> is called.
    /// </summary>
    /// <param name="action">
    /// The asynchronous action to run. It receives <paramref name="cancellationToken"/>.
    /// </param>
    /// <param name="delay">
    /// The time between the first request and the run, or between the end of a run and the additional run requested during it. Zero runs the action as soon as possible.
    /// </param>
    /// <param name="cancellationToken">
    /// A token that stops this instance permanently.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative or exceeds 4,294,967,294 milliseconds.</exception>
    public DelayedTaskExecutor(Func<CancellationToken, Task> action, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (delay < TimeSpan.Zero || delay.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(delay));
        }

        this.action = action ?? throw new ArgumentNullException(nameof(action));
        this.delay = delay;
        this.cancellationToken = cancellationToken;
    }

    /// <summary>
    /// Requests a run after the delay, and returns immediately. Can be called from any thread.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if this request scheduled a run; <see langword="false"/> if it was combined with a run that is already scheduled,
    /// or if the cancellation token is canceled.
    /// </returns>
    /// <remarks>The run that serves this request sees everything written before the request.</remarks>
    public bool Request()
    {
        if (this.cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        // Full fence: a run that this request is coalesced into must see everything written before the request (pairs with RunAsync).
        Interlocked.MemoryBarrier();
        while (true)
        {
            switch (Volatile.Read(ref this.state))
            {
                case Idle:
                    if (Interlocked.CompareExchange(ref this.state, Waiting, Idle) == Idle)
                    {
                        _ = this.RunAsync();
                        return true;
                    }

                    break;

                case Running:
                    // Schedule one more execution after the current one completes.
                    if (Interlocked.CompareExchange(ref this.state, RerunRequested, Running) == Running)
                    {
                        return true;
                    }

                    break;

                default:
                    // Waiting: already scheduled. Coalesce requests during the delay.
                    // RerunRequested: already requested. Coalesce additional requests during execution.
                    return false;
            }
        }
    }

    private async Task RunAsync()
    {
        // Do not reset the state after the Running -> Idle transition.
        // The ownership of this loop is released at that point, and another loop may already be running.
        try
        {
            while (true)
            {
                // ForceYielding: a zero delay completes synchronously, which would otherwise run the action inline in Request().
                await Task.Delay(this.delay, this.cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

                // Only this loop can change the Waiting state; requests during the delay are coalesced.
                // Full fence: the state must be visible before the action reads what those requests wrote.
                Interlocked.Exchange(ref this.state, Running);

                await this.action(this.cancellationToken).ConfigureAwait(false);

                if (Interlocked.CompareExchange(ref this.state, Idle, Running) == Running)
                {// Running -> Idle
                    return;
                }

                // RerunRequested -> Waiting
                Volatile.Write(ref this.state, Waiting);
            }
        }
        catch (OperationCanceledException) when (this.cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref this.state, Idle);
        }
        catch
        {// Only the action can fault here, so this loop still owns the state (Running or RerunRequested).
            if (Interlocked.CompareExchange(ref this.state, Idle, Running) == RerunRequested)
            {// A failed run still honors a rerun accepted by Request() during it.
                Volatile.Write(ref this.state, Waiting);
                _ = this.RunAsync();
            }

            throw;
        }
    }
}
