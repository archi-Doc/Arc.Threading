// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading;

namespace Arc.Threading;

/// <summary>
/// Defines an object that exposes the <see cref="Lock"/> guarding its state, so that callers can group several operations under it.
/// </summary>
public interface ILockProvider
{
    /// <summary>
    /// Gets the lock that guards this object. Use it with a <c>lock</c> statement or <see cref="Lock.EnterScope"/>.
    /// </summary>
    Lock LockObject { get; }
}
