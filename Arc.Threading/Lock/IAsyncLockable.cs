// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Tasks;

namespace Arc.Threading;

/// <summary>
/// Defines an exclusive lock that can also be acquired asynchronously. <see cref="SemaphoreLock"/> implements it.
/// </summary>
public interface IAsyncLockable : ILockable
{
    /// <summary>
    /// Asynchronously acquires the lock and returns a scope that releases it. Use it as <c>using (await x.EnterScopeAsync())</c>.
    /// </summary>
    /// <returns>A task that returns the scope. <see cref="LockScope.IsLocked"/> is <see langword="false"/> if the lock was not acquired.</returns>
    async Task<LockScope> EnterScopeAsync()
    {
        var lockTaken = await this.EnterAsync().ConfigureAwait(false);
        return new(this, lockTaken);
    }

    /// <summary>
    /// Asynchronously waits until the lock is acquired.
    /// </summary>
    /// <returns>A task that returns <see langword="true"/> if the lock was acquired. Call <see cref="ILockable.Exit"/> only in that case.</returns>
    Task<bool> EnterAsync();
}
