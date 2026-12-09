using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LabelDesk;

/// <summary>
/// ListBox with smooth click-and-drag range selection across items.
/// </summary>
public class LabelListBox : ListBox
{
    private bool _isDragSelecting;
    private int _dragAnchorIndex = -1;

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);

        if (SelectionMode != SelectionMode.Extended)
            return;

        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
            return;

        var item = FindAncestorItem(e.OriginalSource as DependencyObject);
        if (item != null)
        {
            int idx = ItemContainerGenerator.IndexFromContainer(item);
            if (idx >= 0)
            {
                _isDragSelecting = true;
                _dragAnchorIndex = idx;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (!_isDragSelecting || e.LeftButton != MouseButtonState.Pressed || _dragAnchorIndex < 0)
        {
            _isDragSelecting = false;
            return;
        }

        var hit = InputHitTest(e.GetPosition(this)) as DependencyObject;
        var item = FindAncestorItem(hit);
        if (item == null) return;

        int currentIndex = ItemContainerGenerator.IndexFromContainer(item);
        if (currentIndex < 0) return;

        int start = System.Math.Min(_dragAnchorIndex, currentIndex);
        int end = System.Math.Max(_dragAnchorIndex, currentIndex);

        SelectedItems.Clear();
        for (int i = start; i <= end && i < Items.Count; i++)
        {
            SelectedItems.Add(Items[i]);
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _isDragSelecting = false;
        _dragAnchorIndex = -1;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _isDragSelecting = false;
        _dragAnchorIndex = -1;
    }

    private static ListBoxItem? FindAncestorItem(DependencyObject? dep)
    {
        while (dep != null)
        {
            if (dep is ListBoxItem lbi)
                return lbi;
            dep = VisualTreeHelper.GetParent(dep);
        }
        return null;
    }
}
