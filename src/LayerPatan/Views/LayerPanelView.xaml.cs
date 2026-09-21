using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LayerPatan.ViewModels;

namespace LayerPatan.Views;

public partial class LayerPanelView : UserControl
{
    const string DragFormat = "LayerPatan.Rows";

    Point? pressPoint;
    RowViewModel? pressedRow;
    /// <summary>複数選択中の行を押したとき、ドラッグしなければ押した行だけを選択し直す。</summary>
    bool selectOnlyOnRelease;
    RowViewModel? dropTargetRow;

    public LayerPanelView()
    {
        InitializeComponent();
    }

    LayerPanelViewModel? ViewModel => DataContext as LayerPanelViewModel;

    static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T)
            element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return element as T;
    }

    static RowViewModel? RowFrom(object? source) =>
        FindAncestor<ListBoxItem>(source as DependencyObject)?.DataContext as RowViewModel;

    // ───────────────────────── 選択・キー操作 ─────────────────────────

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is RowViewModel row && Keyboard.Modifiers == ModifierKeys.None)
            ViewModel?.OnRowActivated(row);
    }

    void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is not { } vm || FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null || FindAncestor<TextBox>(e.OriginalSource as DependencyObject) is not null)
            return;
        switch (RowFrom(e.OriginalSource))
        {
            case FolderRowViewModel folder:
                vm.ToggleExpandCommand.Execute(folder);
                e.Handled = true;
                break;
            case LayerRowViewModel layer:
                vm.SelectItemsCommand.Execute(layer);
                e.Handled = true;
                break;
        }
    }

    void List_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm || e.OriginalSource is TextBox)
            return;
        var current = List.SelectedItem as RowViewModel;
        switch (e.Key)
        {
            case Key.Delete:
                vm.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F2 when current is FolderRowViewModel folder:
                vm.RenameCommand.Execute(folder);
                e.Handled = true;
                break;
            case Key.G when Keyboard.Modifiers == ModifierKeys.Control:
                vm.NewFolderCommand.Execute(null);
                e.Handled = true;
                break;
        }
        if (!e.Handled && current is FolderRowViewModel target)
        {
            var toggle = e.Key == Key.Enter
                || (e.Key == Key.Left && target.IsExpanded)
                || (e.Key == Key.Right && !target.IsExpanded);
            if (toggle)
            {
                vm.ToggleExpandCommand.Execute(target);
                e.Handled = true;
            }
        }
    }

    // ───────────────────────── 名前の変更 ─────────────────────────

    void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox box && box.IsVisible)
        {
            Dispatcher.BeginInvoke(() =>
            {
                box.Focus();
                box.SelectAll();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: FolderRowViewModel row } || ViewModel is not { } vm)
            return;
        if (e.Key == Key.Enter)
        {
            vm.CommitRenameCommand.Execute(row);
            List.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            row.IsEditing = false;
            vm.Rebuild(); // 元の名前に戻す
            List.Focus();
            e.Handled = true;
        }
    }

    void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: FolderRowViewModel row })
            ViewModel?.CommitRenameCommand.Execute(row);
    }

    // ───────────────────────── ドラッグ & ドロップ ─────────────────────────

    void List_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        pressPoint = null;
        pressedRow = null;
        selectOnlyOnRelease = false;
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<ButtonBase>(source) is not null || FindAncestor<TextBox>(source) is not null || FindAncestor<ScrollBar>(source) is not null)
            return;
        if (RowFrom(source) is not { } row)
            return;
        pressPoint = e.GetPosition(List);
        pressedRow = row;
        // 選択済みの行を修飾キー無しで押した場合、既定動作だと他の選択が外れて複数行ドラッグができない
        if (row.IsSelected && Keyboard.Modifiers == ModifierKeys.None && List.SelectedItems.Count > 1)
        {
            selectOnlyOnRelease = true;
            e.Handled = true;
        }
    }

    void List_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (selectOnlyOnRelease && pressedRow is not null)
        {
            foreach (var row in ViewModel?.Rows ?? [])
                row.IsSelected = ReferenceEquals(row, pressedRow);
            ViewModel?.OnRowActivated(pressedRow);
        }
        pressPoint = null;
        pressedRow = null;
        selectOnlyOnRelease = false;
    }

    void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || pressPoint is not { } start || pressedRow is null || ViewModel is not { } vm)
            return;
        var delta = e.GetPosition(List) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var rows = vm.GetDragRows(pressedRow);
        pressPoint = null;
        selectOnlyOnRelease = false;
        try
        {
            DragDrop.DoDragDrop(List, new DataObject(DragFormat, rows), DragDropEffects.Move);
        }
        finally
        {
            ClearDropTarget();
            pressedRow = null;
        }
    }

    void List_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        AutoScroll(e);
        if (ViewModel is not { } vm || e.Data.GetData(DragFormat) is not List<RowViewModel> rows)
        {
            ClearDropTarget();
            return;
        }
        var container = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not RowViewModel target)
        {
            // 一覧の余白 = 末尾の行の後ろ
            target = vm.Rows.LastOrDefault()!;
            if (target is null)
                return;
            SetDropTarget(target, DropZone.After, rows, e);
            return;
        }
        var y = e.GetPosition(container).Y / Math.Max(1, container.ActualHeight);
        var zone = target is FolderRowViewModel
            ? y < 0.25 ? DropZone.Before : y > 0.75 ? DropZone.After : DropZone.Into
            : y < 0.5 ? DropZone.Before : DropZone.After;
        SetDropTarget(target, zone, rows, e);
    }

    void SetDropTarget(RowViewModel target, DropZone zone, List<RowViewModel> rows, DragEventArgs e)
    {
        var allowed = ViewModel!.CanDrop(rows, target, zone);
        if (!ReferenceEquals(dropTargetRow, target))
            ClearDropTarget();
        dropTargetRow = target;
        target.DropZone = allowed ? zone : DropZone.None;
        e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
    }

    void ClearDropTarget()
    {
        if (dropTargetRow is not null)
            dropTargetRow.DropZone = DropZone.None;
        dropTargetRow = null;
    }

    void List_DragLeave(object sender, DragEventArgs e)
    {
        // 行と行の境目でも DragLeave が来るので、一覧の外に出たときだけ消す
        var position = e.GetPosition(List);
        if (position.X < 0 || position.Y < 0 || position.X > List.ActualWidth || position.Y > List.ActualHeight)
            ClearDropTarget();
    }

    void List_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is { } vm && dropTargetRow is { DropZone: not DropZone.None } target && e.Data.GetData(DragFormat) is List<RowViewModel> rows)
        {
            var zone = target.DropZone;
            ClearDropTarget();
            vm.Drop(rows, target, zone);
        }
        ClearDropTarget();
    }

    void AutoScroll(DragEventArgs e)
    {
        if (FindDescendant<ScrollViewer>(List) is not { } viewer)
            return;
        var y = e.GetPosition(List).Y;
        const double margin = 24;
        if (y < margin)
            viewer.LineUp();
        else if (y > List.ActualHeight - margin)
            viewer.LineDown();
    }

    static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                return found;
            if (FindDescendant<T>(child) is { } nested)
                return nested;
        }
        return null;
    }
}
