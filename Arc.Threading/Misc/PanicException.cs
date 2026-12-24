// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;

namespace Arc.Threading;

/// <summary>
/// Represents a fatal error defined by the application. This library never throws it, and throwing it does not terminate the process by itself.
/// </summary>
public class PanicException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PanicException"/> class.
    /// </summary>
    public PanicException()
        : base()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PanicException"/> class with a message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public PanicException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PanicException"/> class with a message and the exception that caused it.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this exception.</param>
    public PanicException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
