// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Arc.Threading;

/// <summary>
/// Tracks executions of one root in the order they were pushed, separately from the parent-child tree.
/// </summary>
/// <remarks>
/// <para>
/// Use it for nested operations when you need the most recent one, for example to cancel the current command.
/// There is no pop method: an execution leaves the stack when it, or a group that contains it, is disposed.
/// </para>
/// <para>
/// An execution is on at most one stack. The stack does not affect termination, waiting, or signals. Members can be called from any thread.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var stack = new ExecutionStack(root);
/// using (var operation = stack.PushNew(root))
/// {
///     stack.LastCore?.RequestTermination(); // Cancels the most recent operation. Often called from another thread.
///     Console.WriteLine(operation.CanContinue); // False
/// }
///
/// Console.WriteLine(stack.IsEmpty); // True
/// </code>
/// </example>
public class ExecutionStack
{
    #region FieldAndProperty

    private readonly List<ExecutionCore> list = new(); // Root.SyncObject

    /// <summary>
    /// Gets the root whose executions this stack can track.
    /// </summary>
    public ExecutionRoot Root { get; }

    /// <summary>
    /// Gets the number of executions on the stack. The value may be out of date if other threads change the stack.
    /// </summary>
    public int Count => this.list.Count;

    /// <summary>
    /// Gets a value indicating whether the stack is empty. The value may be out of date if other threads change the stack.
    /// </summary>
    public bool IsEmpty => this.list.Count == 0;

    /// <summary>
    /// Gets the oldest execution on the stack, or <see langword="null"/> if the stack is empty.
    /// </summary>
    public ExecutionCore? FirstCore
    {
        get
        {
            using (this.Root.SyncObject.EnterScope())
            {
                return this.list.Count == 0 ? null : this.list[0];
            }
        }
    }

    /// <summary>
    /// Gets the most recently pushed execution on the stack, or <see langword="null"/> if the stack is empty.
    /// </summary>
    public ExecutionCore? LastCore
    {
        get
        {
            using (this.Root.SyncObject.EnterScope())
            {
                return this.list.Count == 0 ? null : this.list[^1];
            }
        }
    }

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="ExecutionStack"/> class.
    /// </summary>
    /// <param name="root">The root whose executions this stack tracks.</param>
    /// <exception cref="System.ArgumentNullException"><paramref name="root"/> is <see langword="null"/>.</exception>
    public ExecutionStack(ExecutionRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        this.Root = root;
    }

    /// <summary>
    /// Creates a non-independent <see cref="TaskCompletionGroup"/> under a parent and pushes it onto this stack.
    /// </summary>
    /// <param name="parent">The parent group. It must belong to the same root as this stack.</param>
    /// <param name="signalHandler">
    /// An optional handler for signals sent to the new group. It replaces the forwarding of signals to the group's children.
    /// </param>
    /// <returns>The new group. Dispose it to remove it from the stack and from its parent.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.InvalidOperationException"><paramref name="parent"/> belongs to a different root.</exception>
    /// <exception cref="System.ObjectDisposedException"><paramref name="parent"/> has been disposed.</exception>
    /// <remarks>If <paramref name="parent"/> is terminated, the new group is terminated immediately.</remarks>
    public TaskCompletionGroup PushNew(ExecutionGroup parent, ExecutionSignalHandler? signalHandler = default)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (this.Root != parent.Root)
        {
            ExecutionExtensions.ThrowDifferentRootException();
        }

        return new TaskCompletionGroup(parent, this, false, signalHandler);
    }

    /// <summary>
    /// Pushes an existing execution onto this stack.
    /// </summary>
    /// <param name="core">The execution to push. It must belong to the same root as this stack.</param>
    /// <returns>
    /// <see langword="true"/> if the execution is on this stack now; <see langword="false"/> if it is on another stack or has been disposed.
    /// </returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="core"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.InvalidOperationException"><paramref name="core"/> belongs to a different root.</exception>
    /// <remarks>An execution that is already on this stack keeps its position.</remarks>
    public bool TryPush(ExecutionCore core)
    {
        ArgumentNullException.ThrowIfNull(core);
        using (this.Root.SyncObject.EnterScope())
        {
            if (this.Root != core.Root)
            {
                ExecutionExtensions.ThrowDifferentRootException();
            }

            if (core.Stack is not null)
            {
                return core.Stack == this;
            }

            if (core.IsDisposed)
            {// Disposal detaches the core only once, so a disposed core added now would never be removed.
                return false;
            }

            this.AddInternal(core);
        }

        return true;
    }

    /// <summary>
    /// Finds an execution on this stack by its identifier.
    /// </summary>
    /// <param name="id">The <see cref="ExecutionCore.Id"/> to find.</param>
    /// <returns>The oldest matching execution, or <see langword="null"/> if there is none.</returns>
    public ExecutionCore? Find(int id)
    {
        using (this.Root.SyncObject.EnterScope())
        {
            foreach (var x in this.list)
            {
                if (x.Id == id)
                {
                    return x;
                }
            }
        }

        return null;
    }

    internal void AddInternal(ExecutionCore core)
    {
        core.Stack = this;
        this.list.Add(core);
    }

    internal void RemoveInternal(ExecutionCore core)
    {
        Debug.Assert(core.Stack == this);

        core.Stack = null;
        ExecutionExtensions.RemoveLastReference(this.list, core); // The most recently pushed execution is usually removed first.
    }
}
