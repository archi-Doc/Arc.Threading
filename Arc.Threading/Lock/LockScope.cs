// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;

namespace Arc.Threading;

/// <summary>
/// Holds a lock and releases it on disposal. Returned by <c>EnterScope()</c> and <c>EnterScopeAsync()</c>, and normally used in a <c>using</c> statement.
/// </summary>
/// <remarks>Do not copy a scope. Each copy would release the lock again.</remarks>
public struct LockScope : IDisposable
{
    private readonly ILockable lockable;
    private bool locked;

    /// <summary>
    /// Initializes a new instance of the <see cref="LockScope"/> struct and acquires the lock, blocking until it is available.
    /// </summary>
    /// <param name="lockable">The lock to acquire.</param>
    /// <exception cref="ArgumentNullException"><paramref name="lockable"/> is <see langword="null"/>.</exception>
    public LockScope(ILockable lockable)
    {
        ArgumentNullException.ThrowIfNull(lockable);
        this.lockable = lockable;
        this.locked = lockable.Enter();
    }

    internal LockScope(ILockable lockable, bool locked)
    {
        this.lockable = lockable;
        this.locked = locked;
    }

    /// <summary>
    /// Gets the lock that this scope releases.
    /// </summary>
    public ILockable Lockable => this.lockable;

    /// <summary>
    /// Gets a value indicating whether this scope holds the lock. It is <see langword="false"/> after disposal.
    /// </summary>
    public bool IsLocked => this.locked;

    /// <summary>
    /// Releases the lock if this scope holds it. Repeated calls on the same instance have no effect.
    /// </summary>
    public void Dispose()
    {
        if (this.locked)
        {
            this.lockable.Exit();
            this.locked = false;
        }
    }
}
