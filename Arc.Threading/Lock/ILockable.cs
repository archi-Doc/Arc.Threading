// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Defines an exclusive lock. <see cref="SemaphoreLock"/> and <see cref="MonitorLock"/> implement it.
/// </summary>
public interface ILockable
{
    /// <summary>
    /// Acquires the lock and returns a scope that releases it. Use it as <c>using (x.EnterScope())</c>.
    /// </summary>
    /// <returns>The scope. <see cref="LockScope.IsLocked"/> is <see langword="false"/> if the lock was not acquired.</returns>
    LockScope EnterScope() => new LockScope(this);

    /// <summary>
    /// Blocks until the lock is acquired.
    /// </summary>
    /// <returns><see langword="true"/> if the lock was acquired. Call <see cref="Exit"/> only in that case.</returns>
    bool Enter();

    /// <summary>
    /// Releases the lock. Call it exactly once for each successful acquisition.
    /// </summary>
    /// <exception cref="SynchronizationLockException">The lock is not held, or a lock that belongs to a thread is held by another thread.</exception>
    void Exit();

    /// <summary>
    /// Gets a value indicating whether the lock is held.
    /// </summary>
    /// <remarks>
    /// The meaning depends on the type: <see cref="SemaphoreLock"/> reports whether any caller holds it, and <see cref="MonitorLock"/> whether the current thread holds it.
    /// </remarks>
    bool IsLocked { get; }
}
