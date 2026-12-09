using System;
using System.Collections.Generic;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed class GraphHistory<T> where T : class
{
    private readonly Stack<T> _undo = new();
    private readonly Stack<T> _redo = new();

    public int Position => _undo.Count;
    public bool CanRedo => _redo.Count > 0;

    public void Add(T entry)
    {
        _undo.Push(entry);
        _redo.Clear();
    }

    public void ForgetRedo() => _redo.Clear();

    public TResult? Replay<TResult>(bool redo, Func<T, TResult> apply) where TResult : class
    {
        var source = redo ? _redo : _undo;
        var destination = redo ? _undo : _redo;
        if (!source.TryPeek(out var entry))
            return null;
        var result = apply(entry);
        source.Pop();
        destination.Push(entry);
        return result;
    }
}
