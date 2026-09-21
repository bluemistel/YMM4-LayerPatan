using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LayerPatan.Core;
using LayerPatan.Services;
using LayerPatan.ViewModels;

namespace LayerPatan.Integration;

/// <summary>YMM4 のレイヤー名の右クリックメニューに「レイヤーフォルダ」を足す。</summary>
internal static class LayerMenu
{
    const string Tag = "LayerPatan.Menu";

    public static void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        try
        {
            if (TimelineHost.ActiveTimeline is not { } timeline || LayerPatanService.Find(timeline) is not { } tracker)
                return;
            var source = e.OriginalSource as DependencyObject;
            var layer = FindLayer(source);
            var owner = FindMenuOwner(source);
            if (layer is null || owner?.ContextMenu is not { } menu)
                return;

            RemoveOurItems(menu);
            menu.Items.Add(new Separator { Tag = Tag });
            menu.Items.Add(BuildRoot(tracker, layer.Value));
            RoutedEventHandler? closed = null;
            closed = (_, _) =>
            {
                menu.Closed -= closed;
                RemoveOurItems(menu);
            };
            menu.Closed += closed;
        }
        catch (Exception ex)
        {
            Log.Write($"メニューの追加に失敗: {ex}");
        }
    }

    static void RemoveOurItems(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<FrameworkElement>().Where(i => Equals(i.Tag, Tag)).ToList())
            menu.Items.Remove(item);
    }

    static int? FindLayer(DependencyObject? element)
    {
        for (var current = element; current is not null; current = Parent(current))
        {
            if (current is FrameworkElement { DataContext: { } dc } && dc.GetType().Name == "TimelineLayerLabelItemViewModel")
                return dc.GetType().GetProperty("Id")?.GetValue(dc) as int?;
        }
        return null;
    }

    static FrameworkElement? FindMenuOwner(DependencyObject? element)
    {
        for (var current = element; current is not null; current = Parent(current))
        {
            if (current is FrameworkElement { ContextMenu: not null } fe)
                return fe;
        }
        return null;
    }

    static DependencyObject? Parent(DependencyObject element) =>
        element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    static MenuItem Item(string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Write(ex.ToString());
                MessageBox.Show($"操作に失敗しました: {ex.Message}", "レイヤーフォルダ", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        return item;
    }

    static MenuItem BuildRoot(TimelineTracker tracker, int layer)
    {
        var root = new MenuItem { Header = "レイヤーフォルダ", Tag = Tag };
        var doc = tracker.Doc;

        // 選択中のレイヤー (Ctrl/Shift+クリックで複数選択) をまとめる
        var selected = tracker.Timeline.LayerSelection.SelectedLayers;
        var (requestedStart, requestedEnd) = selected.Contains(layer) ? (selected.Min(), selected.Max()) : (layer, layer);
        // フォルダの先頭レイヤー (フォルダの行) にはサブフォルダを作れないので、一段下から作る
        if (FolderTree.AdjustForFolderHeads(doc.Folders, requestedStart, requestedEnd) is var (start, end))
        {
            var rangeText = start == end ? $"L{start:D2}" : $"L{start:D2}–L{end:D2}";
            var header = start == end
                ? $"{rangeText} をフォルダにする (下に空のレイヤーを1つ追加)"
                : $"{rangeText} をフォルダにまとめる";
            root.Items.Add(Item(header, () => CreateFolder(tracker, start, end)));
            if (start != requestedStart)
            {
                var head = doc.Folders.First(f => f.Start == requestedStart);
                root.Items.Add(new MenuItem { Header = $"  (L{requestedStart:D2} は「{head.Name}」の先頭レイヤーのため、一段下から作成します)", IsEnabled = false });
            }
        }
        else
        {
            var rangeText = requestedStart == requestedEnd ? $"L{requestedStart:D2}" : $"L{requestedStart:D2}–L{requestedEnd:D2}";
            root.Items.Add(Item($"{rangeText} をフォルダにまとめる", () => { }, enabled: false));
            root.Items.Add(new MenuItem { Header = "  (既存のフォルダと一部だけ重なるか、先頭レイヤーが重なるため作成できません)", IsEnabled = false });
        }

        var folders = FolderTree.Ordered(doc.Folders).Where(f => f.Contains(layer)).Reverse().ToList();
        if (folders.FirstOrDefault() is { } innermost)
        {
            // よく使うので、フォルダのサブメニューの中だけでなくここにも出す
            root.Items.Add(new Separator());
            var target = innermost;
            root.Items.Add(Item($"「{target.Name}」の末尾にレイヤーを追加", () => tracker.InsertLayers(target.End + 1, 1, target.Id)));
            if (layer != target.Start)
                root.Items.Add(Item($"L{layer:D2} の下にレイヤーを追加 (「{target.Name}」内)", () => tracker.InsertLayers(layer + 1, 1, target.Id)));
        }
        foreach (var folder in folders)
        {
            root.Items.Add(new Separator());
            var sub = new MenuItem { Header = $"「{folder.Name}」 ({folder.Count}レイヤー)" };
            foreach (var item in FolderItems(tracker, folder.Id))
                sub.Items.Add(item);
            root.Items.Add(sub);
        }

        if (doc.Folders.Count > 0)
        {
            root.Items.Add(new Separator());
            root.Items.Add(Item("すべてのフォルダを開く", () => tracker.ExecuteUiOnly(d => d.Folders.ForEach(f => f.IsExpanded = true))));
            root.Items.Add(Item("すべてのフォルダを畳む", () => tracker.ExecuteUiOnly(d => d.Folders.ForEach(f => f.IsExpanded = false))));
        }
        return root;
    }

    public static IEnumerable<object> FolderItems(TimelineTracker tracker, Guid folderId)
    {
        if (tracker.Doc.Find(folderId) is not { } folder)
            yield break;

        yield return Item(folder.IsExpanded ? "畳む" : "開く", () => tracker.ExecuteUiOnly(d =>
        {
            if (d.Find(folderId) is { } f)
                f.IsExpanded = !f.IsExpanded;
        }));
        yield return Item("名前を変更...", () => Rename(tracker, folderId));

        var colors = new MenuItem { Header = "色" };
        foreach (var (name, color) in LayerPanelViewModel.Palette.Select(p => (p.Name, (Color?)p.Color)).Append(("既定", null)))
        {
            var swatch = new Border { Width = 12, Height = 12, Background = color is { } c ? new SolidColorBrush(c) : Brushes.Transparent, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1) };
            var item = Item(name, () => tracker.ExecuteUiOnly(d =>
            {
                if (d.Find(folderId) is { } f)
                    f.Color = color?.ToString();
            }));
            item.Icon = swatch;
            colors.Items.Add(item);
        }
        yield return colors;
        yield return Item("フォルダの色を YMM4 のレイヤー色にする", () => tracker.Execute(() =>
        {
            var c = folder.Color is { } text ? (Color)ColorConverter.ConvertFromString(text) : Colors.Transparent;
            for (var l = folder.Start; l <= folder.End; l++)
                tracker.Timeline.LayerSettings.Colors[l] = c;
        }));
        yield return new Separator();
        yield return Item(folder.IsHidden ? "フォルダを表示 (各レイヤーの状態に戻す)" : "フォルダを非表示", () => tracker.SetFolderHidden(folderId, !folder.IsHidden));
        yield return Item("フォルダの末尾にレイヤーを追加", () => tracker.InsertLayers(folder.End + 1, 1, folderId));
        yield return Item("中のアイテムを選択", () => tracker.SelectItemsInLayers(folder.Start, folder.End));
        yield return new Separator();
        yield return Item("フォルダ全体を制御するグループ制御を追加", () => tracker.AddGroupControlToFolder(folderId));
        var issues = LayerOps.FindGroupIssues(folder, tracker.GetGroups().Select(g => g.Span).ToList());
        yield return Item(issues.Count > 0 ? $"グループ制御の範囲をフォルダに合わせる ({issues.Count}件のずれ)" : "グループ制御の範囲をフォルダに合わせる", () => tracker.FitGroupsToFolder(folderId), issues.Count > 0);
        yield return new Separator();
        yield return Item("フォルダを解除 (レイヤーは残す)", () => tracker.Ungroup(folderId));
        yield return Item("フォルダと中のレイヤーを削除...", () =>
        {
            var message = $"フォルダ「{folder.Name}」と中の {folder.Count} レイヤーをアイテムごと削除します。";
            if (MessageBox.Show(message, "レイヤーフォルダ", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                tracker.DeleteLayers(folder.Start, folder.Count);
        });
    }

    /// <summary>名前を先に聞き、OK のときだけフォルダを作る (キャンセルなら何もしない)。</summary>
    static void CreateFolder(TimelineTracker tracker, int start, int end)
    {
        var index = tracker.Doc.Folders.Count + 1;
        var name = TextPrompt.Show("新しいフォルダの名前", $"フォルダ {index}");
        if (name is null)
            return;
        if (string.IsNullOrWhiteSpace(name))
            name = $"フォルダ {index}";
        var color = LayerPanelViewModel.Palette[(index - 1) % LayerPanelViewModel.Palette.Count].Color;
        tracker.CreateFolder(start, end, name.Trim(), color.ToString());
        tracker.Timeline.LayerSelection.Clear();
    }

    public static void Rename(TimelineTracker tracker, Guid folderId)
    {
        if (tracker.Doc.Find(folderId) is not { } folder)
            return;
        if (TextPrompt.Show("フォルダ名", folder.Name) is { } name && !string.IsNullOrWhiteSpace(name))
        {
            tracker.ExecuteUiOnly(d =>
            {
                if (d.Find(folderId) is { } f)
                    f.Name = name.Trim();
            });
        }
    }
}

/// <summary>名前入力用の小さなダイアログ。</summary>
internal static class TextPrompt
{
    public static string? Show(string title, string initial)
    {
        var box = new TextBox { Text = initial, MinWidth = 240, Margin = new Thickness(0, 0, 0, 10) };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 72, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 72 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } };
        var window = new Window
        {
            Title = title,
            Content = new StackPanel { Margin = new Thickness(12), Children = { box, buttons } },
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current?.MainWindow,
            ShowInTaskbar = false,
        };
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
            Keyboard.Focus(box);
        };
        return window.ShowDialog() == true ? box.Text : null;
    }
}
