using System;
using System.Collections.Generic;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal sealed class GraphHistory<T> where T : class
{
    private readonly List<T> _entries = new();

    public int Position { get; private set; }
    public IReadOnlyList<T> Entries => _entries;

    public void Add(T entry)
    {
        ForgetRedo();
        _entries.Add(entry);
        Position++;
    }

    public void ForgetRedo() => _entries.RemoveRange(Position, _entries.Count - Position);

    public IEnumerable<T> Steps(int from, int target)
    {
        if (from < 0 || from > _entries.Count || target < 0 || target > _entries.Count)
            throw new ArgumentOutOfRangeException(nameof(target));
        if (target > from)
            for (var index = from; index < target; index++)
                yield return _entries[index];
        else
            for (var index = from - 1; index >= target; index--)
                yield return _entries[index];
    }

    public void MoveTo(int target) => Position = target;
}
