using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace LabelDesk;

/// <summary>
/// ListBox with reliable Ctrl+click toggle, Shift+click / Ctrl+Shift+click range selection
/// (even after programmatic canvas-to-list synchronization), and smooth click-drag range selection.
/// </summary>
public class LabelListBox : ListBox
{
    private bool _isDragPointerDown;
    private int _dragAnchorIndex = -1;
    private int _lastDragIndex = -1;
    private object? _anchorItem;
    private bool _suppressSelectionChanged;

    /// <summary>
    /// Synchronizes the Shift+click range anchor after programmatic selection updates
    /// (for example when selection changes from the canvas, Ctrl+A, or Undo/Redo).
    /// </summary>
    public void SyncAnchorFromSelection()
    {
        if (SelectedItems.Count == 0)
        {
            _anchorItem = null;
            return;
        }

        if (_anchorItem != null && Items.Contains(_anchorItem) && SelectedItems.Contains(_anchorItem))
            return;

        _anchorItem = SelectedItems[SelectedItems.Count - 1];
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChanged)
            return;

        if (SelectedItems.Count == 1)
            _anchorItem = SelectedItems[0];
        else if (SelectedItems.Count == 0 && (_anchorItem == null || !Items.Contains(_anchorItem)))
            _anchorItem = null;

        base.OnSelectionChanged(e);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);

        if (SelectionMode != SelectionMode.Extended)
            return;

        var orig = e.OriginalSource as DependencyObject;
        if (FindAncestor<ButtonBase>(orig) != null)
            return;

        var itemContainer = FindAncestor<ListBoxItem>(orig);
        if (itemContainer == null)
            return;

        int idx = ItemContainerGenerator.IndexFromContainer(itemContainer);
        if (idx < 0 || idx >= Items.Count)
            return;

        // Let MouseDoubleClick handle rename cleanly without starting a range drag
        if (e.ClickCount >= 2)
        {
            ResetDragState();
            return;
        }

        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;

        if (shift)
        {
            int anchorIdx = ResolveAnchorIndex(idx);
            if (anchorIdx >= 0 && anchorIdx < Items.Count)
                _anchorItem = Items[anchorIdx];

            SelectRange(anchorIdx, idx, keepExisting: ctrl);
            itemContainer.Focus();
            ResetDragState();
            e.Handled = true;
            return;
        }

        if (ctrl)
        {
            object clickedItem = Items[idx];
            if (SelectedItems.Contains(clickedItem))
                SelectedItems.Remove(clickedItem);
            else
                SelectedItems.Add(clickedItem);

            _anchorItem = clickedItem;
            itemContainer.Focus();
            ResetDragState();
            e.Handled = true;
            return;
        }

        // Plain click: let ListBox handle single selection/focus, record anchor, and arm drag-select
        _anchorItem = Items[idx];
        _isDragPointerDown = true;
        _dragAnchorIndex = idx;
        _lastDragIndex = idx;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (!_isDragPointerDown || e.LeftButton != MouseButtonState.Pressed || _dragAnchorIndex < 0)
        {
            ResetDragState();
            return;
        }

        var hit = InputHitTest(e.GetPosition(this)) as DependencyObject;
        var item = FindAncestor<ListBoxItem>(hit);
        if (item == null) return;

        int currentIndex = ItemContainerGenerator.IndexFromContainer(item);
        if (currentIndex < 0 || currentIndex == _lastDragIndex)
            return;

        _lastDragIndex = currentIndex;
        SelectRange(_dragAnchorIndex, currentIndex, keepExisting: false);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ResetDragState();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        ResetDragState();
    }

    private void ResetDragState()
    {
        _isDragPointerDown = false;
        _dragAnchorIndex = -1;
        _lastDragIndex = -1;
    }

    private int ResolveAnchorIndex(int fallbackIndex)
    {
        if (_anchorItem != null)
        {
            int idx = Items.IndexOf(_anchorItem);
            if (idx >= 0) return idx;
        }

        if (SelectedItems.Count > 0)
        {
            int idx = Items.IndexOf(SelectedItems[SelectedItems.Count - 1]);
            if (idx >= 0) return idx;
        }

        return fallbackIndex;
    }

    private void SelectRange(int anchorIdx, int targetIdx, bool keepExisting)
    {
        if (Items.Count == 0) return;

        int start = Math.Clamp(Math.Min(anchorIdx, targetIdx), 0, Items.Count - 1);
        int end = Math.Clamp(Math.Max(anchorIdx, targetIdx), 0, Items.Count - 1);

        var desired = new HashSet<object>();
        if (keepExisting)
        {
            foreach (var existing in SelectedItems)
                desired.Add(existing);
        }

        for (int i = start; i <= end; i++)
            desired.Add(Items[i]);

        var toRemove = new List<object>();
        foreach (var existing in SelectedItems)
        {
            if (!desired.Contains(existing))
                toRemove.Add(existing);
        }

        var toAdd = new List<object>();
        for (int i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (desired.Contains(item) && !SelectedItems.Contains(item))
                toAdd.Add(item);
        }

        if (toRemove.Count == 0 && toAdd.Count == 0)
            return;

        _suppressSelectionChanged = true;
        try
        {
            foreach (var item in toRemove)
                SelectedItems.Remove(item);
            foreach (var item in toAdd)
                SelectedItems.Add(item);
        }
        finally
        {
            _suppressSelectionChanged = false;
        }

        base.OnSelectionChanged(new SelectionChangedEventArgs(
            SelectionChangedEvent,
            toRemove,
            toAdd));
    }

    private static T? FindAncestor<T>(DependencyObject? dep) where T : DependencyObject
    {
        while (dep != null)
        {
            if (dep is T match)
                return match;

            dep = dep is Visual or Visual3D
                ? VisualTreeHelper.GetParent(dep)
                : LogicalTreeHelper.GetParent(dep);
        }
        return null;
    }
}
