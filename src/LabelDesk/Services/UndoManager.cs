using System.Collections.Generic;
using System.Linq;
using LabelDesk.Models;

namespace LabelDesk.Services;

public sealed class UndoSnapshot
{
    public List<AnnotationItem> Annotations { get; }
    public List<string> SelectedIds { get; }

    public UndoSnapshot(IEnumerable<AnnotationItem> annotations, IEnumerable<string> selectedIds)
    {
        Annotations = annotations.Select(a => a.Clone()).ToList();
        SelectedIds = selectedIds.ToList();
    }
}

public sealed class UndoManager
{
    private const int MaxHistory = 100;
    private readonly LinkedList<UndoSnapshot> _undoStack = new();
    private readonly Stack<UndoSnapshot> _redoStack = new();

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
    }

    public void Record(IEnumerable<AnnotationItem> currentAnnotations, IEnumerable<string> selectedIds)
    {
        _undoStack.AddLast(new UndoSnapshot(currentAnnotations, selectedIds));
        if (_undoStack.Count > MaxHistory)
            _undoStack.RemoveFirst();
        _redoStack.Clear();
    }

    public UndoSnapshot? Undo(IEnumerable<AnnotationItem> currentAnnotations, IEnumerable<string> selectedIds)
    {
        if (_undoStack.Count == 0) return null;
        _redoStack.Push(new UndoSnapshot(currentAnnotations, selectedIds));
        var prev = _undoStack.Last!.Value;
        _undoStack.RemoveLast();
        return prev;
    }

    public UndoSnapshot? Redo(IEnumerable<AnnotationItem> currentAnnotations, IEnumerable<string> selectedIds)
    {
        if (_redoStack.Count == 0) return null;
        _undoStack.AddLast(new UndoSnapshot(currentAnnotations, selectedIds));
        return _redoStack.Pop();
    }
}
