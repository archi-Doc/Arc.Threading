// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;

namespace Arc.Threading;

/// <summary>
/// Specifies which descendants a termination request or wait includes.
/// </summary>
/// <remarks>The target of the call itself is always included. See <see cref="ExecutionCore.IsIndependent"/>.</remarks>
[Flags]
public enum TerminationOptions : byte
{
    /// <summary>
    /// Skips independent descendants and their subtrees. This is the default.
    /// </summary>
    None = 0,

    /// <summary>
    /// Includes independent descendants and their subtrees.
    /// </summary>
    IncludeIndependent = 1 << 0,
}
