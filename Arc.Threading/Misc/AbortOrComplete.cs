// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Arc.Threading;

/// <summary>
/// Specifies whether an operation was aborted or completed. For use as a return value in applications; this library does not use it.
/// </summary>
public enum AbortOrComplete
{
    /// <summary>
    /// The operation was aborted, or an error occurred. This is the default value.
    /// </summary>
    Abort,

    /// <summary>
    /// The operation completed.
    /// </summary>
    Complete,
}
