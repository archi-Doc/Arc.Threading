// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Provides an exclusive lock that can be held across an <c>await</c>, for both synchronous and asynchronous callers.
/// </summary>
/// <remarks>
/// <para>
/// The lock is not reentrant: acquiring it again while holding it waits forever.
/// It does not belong to a thread or task, so any thread can release it. The order in which waiters acquire the lock is not guaranteed.
/// </para>
/// <para>
/// Prefer <see cref="EnterScope"/> and <see cref="EnterScopeAsync"/>, which always acquire the lock and release it on disposal.
/// With the other methods, call <see cref="Exit"/> exactly once for each result of <see langword="true"/>, and never after <see langword="false"/>.
/// </para>
/// <para>
/// Keep the instance private, because it uses itself as an internal monitor. It does not need to be disposed.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var mutex = new SemaphoreLock();
/// using (await mutex.EnterScopeAsync())
/// {
///     await Task.Delay(10); // The lock is held across the await.
/// }
///
/// if (await mutex.EnterAsync(TimeSpan.FromSeconds(1)))
/// {// Acquired before the timeout.
///     try
///     {
///         await Task.Delay(10);
///     }
///     finally
///     {
///         mutex.Exit();
///     }
/// }
/// </code>
/// </example>
public class SemaphoreLock : ILockable, IAsyncLockable
{// object:16, 1+2+4+8+8+8 -> 47
    private const int DefaultSpinCountBeforeWait = 35 * 4;

    /// <summary>
    /// Gets a value indicating whether any caller holds the lock.
    /// </summary>
    /// <remarks>The value can change at any time. Use <see cref="TryEnter"/> to acquire the lock only if it is free.</remarks>
    public bool IsLocked => Volatile.Read(ref this.entered);

    private object SyncObject => this; // lock (this) is a bad practice but...

    private bool entered = false;
    private ushort countOfWaitersPulsedToWake; // int -> ushort
    private int waitCount;
    private TaskNode? head;
    private TaskNode? tail;
    private Task<LockScope>? acquiredScopeTask; // Shared result of uncontended EnterScopeAsync() calls.

    /// <summary>
    /// Initializes a new instance of the <see cref="SemaphoreLock"/> class.
    /// </summary>
    public SemaphoreLock()
    {
    }

    /// <summary>
    /// Blocks until the lock is acquired, and returns a scope that releases it. Use it as <c>using (x.EnterScope())</c>.
    /// </summary>
    /// <returns>A scope that holds the lock.</returns>
    /// <exception cref="ThreadInterruptedException">The thread was interrupted while waiting. The lock was not acquired.</exception>
    public LockScope EnterScope()
        => new LockScope(this);

    /// <summary>
    /// Asynchronously acquires the lock, and returns a scope that releases it. Use it as <c>using (await x.EnterScopeAsync())</c>.
    /// </summary>
    /// <returns>A task that returns a scope that holds the lock.</returns>
    /// <remarks>
    /// This method has no timeout or cancellation. Use <see cref="EnterAsync(TimeSpan, CancellationToken)"/> if you need them.
    /// Do not forget the <c>await</c>: <c>using (x.EnterScopeAsync())</c> compiles, but disposes the task and not the scope.
    /// </remarks>
    public Task<LockScope> EnterScopeAsync()
    {
        var task = this.EnterAsync();
        if (task.IsCompletedSuccessfully && task.Result)
        {// Every uncontended acquisition yields the same scope value, so one completed task can be shared.
            return Volatile.Read(ref this.acquiredScopeTask) ?? this.CreateAcquiredScopeTask();
        }

        return this.EnterScopeAsyncCore(task);
    }

    /// <summary>
    /// Acquires the lock only if it is free, without waiting for it to be released.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if the lock was acquired, and <see cref="Exit"/> must be called; otherwise, <see langword="false"/>.
    /// </returns>
    public bool TryEnter()
    {
        lock (this.SyncObject)
        {
            if (!Volatile.Read(ref this.entered))
            {
                Volatile.Write(ref this.entered, true);
                return true;
            }
            else
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Blocks until the lock is acquired. Call <see cref="Exit"/> to release it.
    /// </summary>
    /// <returns>Always <see langword="true"/>.</returns>
    /// <exception cref="ThreadInterruptedException">The thread was interrupted while waiting. The lock was not acquired.</exception>
    public bool Enter()
    {
        var lockTaken = false;
        TaskNode? asyncWaiter = null;

        try
        {
            if (Volatile.Read(ref this.entered) && Volatile.Read(ref this.head) is null)
            {// Spinning cannot succeed while async waiters are queued, because Exit() hands the lock directly to them.
                var spinCount = DefaultSpinCountBeforeWait; // SpinWait.SpinCountforSpinBeforeWait * 4
                SpinWait spinner = default;
                while (spinner.Count < spinCount)
                {
                    spinner.SpinOnce(sleep1Threshold: -1);
                    if (!Volatile.Read(ref this.entered) || Volatile.Read(ref this.head) is not null)
                    {
                        break;
                    }
                }
            }

            Monitor.Enter(this.SyncObject, ref lockTaken);
            this.waitCount++;

            if (this.head is not null && Volatile.Read(ref this.entered))
            {// Async waiters.
                asyncWaiter = this.AddAsyncWaiter();
            }
            else
            {// No async waiters.
                while (Volatile.Read(ref this.entered))
                {
                    try
                    {
                        Monitor.Wait(this.SyncObject);
                    }
                    finally
                    {
                        if (this.countOfWaitersPulsedToWake != 0)
                        {
                            this.countOfWaitersPulsedToWake--;
                        }
                    }
                }

                Volatile.Write(ref this.entered, true);
            }
        }
        finally
        {
            if (lockTaken)
            {
                this.waitCount--;
                if (!Volatile.Read(ref this.entered))
                {
                    // An interrupted waiter must pass an available lock to the next waiter.
                    this.ReleaseNextWaiter();
                }

                Monitor.Exit(this.SyncObject);
            }
        }

        if (asyncWaiter is null)
        {
            return true;
        }

        try
        {
            return asyncWaiter.Task.GetAwaiter().GetResult();
        }
        catch (ThreadInterruptedException)
        {
            var cleanupLockTaken = false;
            var interruptedAgain = false; // Merged into the original interruption, which is rethrown.
            try
            {
                EnterUninterruptibly(this.SyncObject, ref cleanupLockTaken, ref interruptedAgain);
                if (!this.RemoveAsyncWaiter(asyncWaiter))
                {
                    // A concurrent release may already have transferred ownership to this waiter.
                    this.ReleaseNextWaiter();
                }
            }
            finally
            {
                if (cleanupLockTaken)
                {
                    Monitor.Exit(this.SyncObject);
                }
            }

            throw; // Rethrows the original interruption.
        }
    }

    /// <summary>
    /// Asynchronously waits until the lock is acquired. Call <see cref="Exit"/> to release it.
    /// </summary>
    /// <returns>A task that always returns <see langword="true"/>.</returns>
    public Task<bool> EnterAsync()
    {
        lock (this.SyncObject)
        {
            if (!Volatile.Read(ref this.entered))
            {
                Volatile.Write(ref this.entered, true);
                return Task.FromResult(true);
            }
            else
            {
                return this.AddAsyncWaiter().Task;
            }
        }
    }

    /// <summary>
    /// Asynchronously waits up to the specified time to acquire the lock.
    /// </summary>
    /// <param name="millisecondsTimeout">The maximum number of milliseconds to wait, -1 to wait indefinitely, or 0 to try once without waiting.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the lock was acquired, and <see cref="Exit"/> must be called; <see langword="false"/> if the timeout elapsed.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="millisecondsTimeout"/> is less than -1.</exception>
    public Task<bool> EnterAsync(int millisecondsTimeout)
        => this.EnterAsync(TimeSpan.FromMilliseconds(millisecondsTimeout), default);

    /// <summary>
    /// Asynchronously waits up to the specified time to acquire the lock.
    /// </summary>
    /// <param name="timeout">
    /// The maximum time to wait, <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, or <see cref="TimeSpan.Zero"/> to try once without waiting.
    /// </param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the lock was acquired, and <see cref="Exit"/> must be called; <see langword="false"/> if the timeout elapsed.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than -1 ms, or exceeds 4,294,967,294 milliseconds.</exception>
    public Task<bool> EnterAsync(TimeSpan timeout)
        => this.EnterAsync(timeout, default);

    /// <summary>
    /// Asynchronously waits until the lock is acquired or the wait is canceled.
    /// </summary>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the lock was acquired, and <see cref="Exit"/> must be called; <see langword="false"/> if the wait was canceled.
    /// </returns>
    /// <remarks>
    /// Cancellation does not throw, so always check the result.
    /// If <paramref name="cancellationToken"/> is already canceled, the result is <see langword="false"/> even if the lock is free.
    /// </remarks>
    public Task<bool> EnterAsync(CancellationToken cancellationToken)
        => this.EnterAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    /// <summary>
    /// Asynchronously waits until the lock is acquired, the specified time elapses, or the wait is canceled.
    /// </summary>
    /// <param name="timeout">
    /// The maximum time to wait, <see cref="Timeout.InfiniteTimeSpan"/> to wait indefinitely, or <see cref="TimeSpan.Zero"/> to try once without waiting.
    /// </param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <returns>
    /// A task that returns <see langword="true"/> if the lock was acquired, and <see cref="Exit"/> must be called;
    /// <see langword="false"/> if the timeout elapsed or the wait was canceled.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative other than -1 ms, or exceeds 4,294,967,294 milliseconds.</exception>
    /// <remarks>
    /// Timeout and cancellation do not throw, so always check the result.
    /// If <paramref name="cancellationToken"/> is already canceled, the result is <see langword="false"/> even if the lock is free.
    /// If the lock is acquired at the same moment as a cancellation, the result is <see langword="true"/> and the caller holds the lock.
    /// </remarks>
    public Task<bool> EnterAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if ((timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan) || timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        lock (this.SyncObject)
        {
            if (!Volatile.Read(ref this.entered))
            {
                Volatile.Write(ref this.entered, true);
                return Task.FromResult(true);
            }
            else
            {
                if (timeout == TimeSpan.Zero)
                {// No waiting
                    return Task.FromResult(false);
                }

                if (timeout == Timeout.InfiniteTimeSpan && !cancellationToken.CanBeCanceled)
                {
                    return this.AddAsyncWaiter().Task;
                }

                // Register on the tokens directly: Task.WaitAsync and an async state machine would only add allocations.
                // The callbacks take this monitor, so they cannot observe the node before it is queued and fully registered.
                var cancelable = timeout == Timeout.InfiniteTimeSpan ? new CancelableTaskNode(this) : new TimedTaskNode(this, timeout);
                this.AppendAsyncWaiter(cancelable);

                // An already canceled token runs the callback inline under the reentrant monitor and completes the task with false.
                cancelable.Registration = cancellationToken.UnsafeRegister(CancelableTaskNode.CancelCallback, cancelable);
                return cancelable.Task;
            }
        }
    }

    /// <summary>
    /// Releases the lock. Call it exactly once for each successful acquisition, normally in a <c>finally</c> block.
    /// </summary>
    /// <remarks>
    /// Ownership is not checked, so an extra call can release a lock that another caller holds.
    /// Asynchronous waiters never continue inside this call. An interruption of the calling thread does not prevent the release.
    /// </remarks>
    /// <exception cref="SynchronizationLockException">The lock is not held.</exception>
    public void Exit()
    {
        var lockTaken = false;
        var interrupted = false;
        try
        {// If an interrupt escaped here, the lock would stay held forever: callers release it once, usually in a finally block.
            EnterUninterruptibly(this.SyncObject, ref lockTaken, ref interrupted);
            if (!Volatile.Read(ref this.entered))
            {
                throw new SynchronizationLockException();
            }

            this.ReleaseNextWaiter();
        }
        finally
        {
            ExitAndRestoreInterrupt(this.SyncObject, lockTaken, interrupted);
        }
    }

    /// <summary>
    /// Acquires the monitor even if the thread is interrupted while waiting, so cleanup cannot be skipped.
    /// </summary>
    /// <param name="syncObject">The monitor object.</param>
    /// <param name="lockTaken">Set to <see langword="true"/> when the monitor is acquired.</param>
    /// <param name="interrupted">Set to <see langword="true"/> if an interruption was suppressed.</param>
    private static void EnterUninterruptibly(object syncObject, ref bool lockTaken, ref bool interrupted)
    {
        while (!lockTaken)
        {
            try
            {
                Monitor.Enter(syncObject, ref lockTaken);
            }
            catch (ThreadInterruptedException)
            {// Monitor.Enter is interruptible while contended; retry.
                interrupted = true;
            }
        }
    }

    /// <summary>
    /// Releases a monitor acquired by <see cref="EnterUninterruptibly"/>, and restores the interruption it suppressed.
    /// </summary>
    /// <param name="syncObject">The monitor object.</param>
    /// <param name="lockTaken"><see langword="true"/> if the monitor was acquired.</param>
    /// <param name="interrupted"><see langword="true"/> if an interruption was suppressed.</param>
    private static void ExitAndRestoreInterrupt(object syncObject, bool lockTaken, bool interrupted)
    {
        if (lockTaken)
        {
            Monitor.Exit(syncObject);
        }

        if (interrupted)
        {// Deliver the interrupt at the next blocking call of this thread.
            Thread.CurrentThread.Interrupt();
        }
    }

    private Task<LockScope> CreateAcquiredScopeTask()
    {
        var task = Task.FromResult(new LockScope(this, true));
        Volatile.Write(ref this.acquiredScopeTask, task);
        return task;
    }

    private async Task<LockScope> EnterScopeAsyncCore(Task<bool> task)
        => new(this, await task.ConfigureAwait(false));

    private void ReleaseNextWaiter()
    {
        if (this.waitCount > 0 && this.countOfWaitersPulsedToWake == 0)
        {// waitersToNotify == 1
            this.countOfWaitersPulsedToWake++;
            Monitor.Pulse(this.SyncObject);
        }

        if (this.head is not null && this.waitCount == 0)
        {
            var waiterTask = this.head;
            this.RemoveAsyncWaiter(waiterTask);
            (waiterTask as CancelableTaskNode)?.Unregister();
            Volatile.Write(ref this.entered, true);
            waiterTask.TrySetResult(result: true);
        }
        else
        {
            Volatile.Write(ref this.entered, false);
        }
    }

    private TaskNode AddAsyncWaiter()
    {
        var node = new TaskNode();
        this.AppendAsyncWaiter(node);
        return node;
    }

    private void AppendAsyncWaiter(TaskNode node)
    {
        if (this.head is null)
        {
            this.head = node;
        }
        else
        {
            this.tail!.Next = node;
            node.Prev = this.tail;
        }

        this.tail = node;
    }

    private bool RemoveAsyncWaiter(TaskNode task)
    {
        var wasInList = this.head == task || task.Prev != null; // True if the task was in the list.

        if (task.Next is not null)
        {
            task.Next.Prev = task.Prev;
        }

        if (task.Prev is not null)
        {
            task.Prev.Next = task.Next;
        }

        if (this.head == task)
        {
            this.head = task.Next;
        }

        if (this.tail == task)
        {
            this.tail = task.Prev;
        }

        task.Next = null;
        task.Prev = null;

        return wasInList;
    }

    private class TaskNode : TaskCompletionSource<bool>
    {
#pragma warning disable SA1401 // Fields should be private
        internal TaskNode? Prev;
        internal TaskNode? Next;
#pragma warning restore SA1401 // Fields should be private

        internal TaskNode()
            : base(null, TaskCreationOptions.RunContinuationsAsynchronously)
        {
        }
    }

    private class CancelableTaskNode : TaskNode
    {
        internal static readonly Action<object?> CancelCallback = static state => ((CancelableTaskNode)state!).Cancel();

#pragma warning disable SA1401 // Fields should be private
        internal CancellationTokenRegistration Registration;
#pragma warning restore SA1401 // Fields should be private

        private readonly SemaphoreLock owner;

        internal CancelableTaskNode(SemaphoreLock owner)
        {
            this.owner = owner;
        }

        /// <summary>
        /// Releases the registrations. Called once, when the node leaves the queue, under the monitor of the owner.
        /// </summary>
        internal virtual void Unregister()
        {// Unregister instead of Dispose: Dispose waits for a running callback, which may be blocked on the monitor.
            this.Registration.Unregister();
        }

        private void Cancel()
        {// Runs on the canceling thread: an interrupt there must neither drop the cancellation nor escape from CancellationTokenSource.Cancel().
            var lockTaken = false;
            var interrupted = false;
            bool removed;
            try
            {
                EnterUninterruptibly(this.owner.SyncObject, ref lockTaken, ref interrupted);
                removed = this.owner.RemoveAsyncWaiter(this); // False if already granted.
                if (removed)
                {
                    this.Unregister();
                }
            }
            finally
            {
                ExitAndRestoreInterrupt(this.owner.SyncObject, lockTaken, interrupted);
            }

            if (removed)
            {
                this.TrySetResult(false);
            }
        }
    }

    private sealed class TimedTaskNode : CancelableTaskNode
    {
        private readonly CancellationTokenSource timeoutSource;
        private readonly CancellationTokenRegistration timeoutRegistration;

        internal TimedTaskNode(SemaphoreLock owner, TimeSpan timeout)
            : base(owner)
        {// Starts the timer before the node is queued: if this throws, no waiter is left behind.
            this.timeoutSource = CancellationTokenPool.Rent();
            this.timeoutRegistration = this.timeoutSource.Token.UnsafeRegister(CancelCallback, this);
            this.timeoutSource.CancelAfter(timeout);
        }

        internal override void Unregister()
        {
            base.Unregister();
            this.timeoutRegistration.Unregister();
            try
            {// A source whose timer has fired cannot be reset, so the pool disposes it instead of reusing it.
                CancellationTokenPool.Return(this.timeoutSource);
            }
            catch (ThreadInterruptedException)
            {// Stopping the timer may block. The caller must still complete this waiter, so abandon the source and deliver the interrupt later.
                Thread.CurrentThread.Interrupt();
            }
        }
    }
}
