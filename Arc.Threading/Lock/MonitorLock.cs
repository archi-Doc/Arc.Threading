// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Provides a reentrant exclusive lock for synchronous code, based on <see cref="Monitor"/>.
/// </summary>
/// <remarks>
/// The lock belongs to a thread: release it on the thread that acquired it, and never hold it across an <c>await</c>.
/// Use <see cref="SemaphoreLock"/> for asynchronous code.
/// </remarks>
public class MonitorLock : ILockable
{
    private readonly object syncObject = new();

    /// <summary>
    /// Acquires the lock and returns a scope that releases it. Use it as <c>using (x.EnterScope())</c>.
    /// </summary>
    /// <returns>A scope that holds the lock. Dispose it on the same thread.</returns>
    public LockScope EnterScope()
        => new LockScope(this);

    /// <summary>
    /// Gets a value indicating whether the current thread holds the lock.
    /// </summary>
    public bool IsLocked
        => Monitor.IsEntered(this.syncObject);

    /// <summary>
    /// Blocks until the lock is acquired. The thread that holds the lock can acquire it again.
    /// </summary>
    /// <returns>Always <see langword="true"/>.</returns>
    public bool Enter()
    {
        var lockTaken = false;
        Monitor.Enter(this.syncObject, ref lockTaken);
        return lockTaken;
    }

    /// <summary>
    /// Releases the lock. Call it once for each <see cref="Enter"/>, on the same thread.
    /// </summary>
    /// <exception cref="SynchronizationLockException">The current thread does not hold the lock.</exception>
    public void Exit()
    {
        Monitor.Exit(this.syncObject);
    }
}
