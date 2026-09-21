using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LayerPatan.Core;
using LayerPatan.Services;

namespace LayerPatan.Integration;

/// <summary>
/// YMM4 のタイムラインのレイヤー名の列に、フォルダの帯と開閉ボタンを重ねて表示する。
/// レイヤー名の ItemsControl (スクロールする中身) に Adorner を付けるので、スクロールにもそのまま追従する。
/// </summary>
internal static class TimelineOverlay
{
    static readonly DispatcherTimer finder = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    static FrameworkElement? labels;
    static FolderBandAdorner? adorner;
    static int misses;

    public static void Start()
    {
        finder.Tick += (_, _) => Attach();
        finder.Start();
        TimelineHost.LayoutChanged += (_, _) => adorner?.Rebuild();
        LayerPatanService.TrackersChanged += (_, _) => adorner?.Rebuild();
        Attach();
    }

    /// <summary>表示中のタイムラインのレイヤー名 ItemsControl を探して Adorner を付ける (シーン切り替えで作り直される)。</summary>
    static void Attach()
    {
        try
        {
            var target = FindLabelItemsControl();
            if (target is null)
            {
                if (++misses % 30 == 1)
                    Log.Write("レイヤー名の一覧が見つかりません: " + DescribeItemsControls());
                if (labels is not null && !labels.IsVisible)
                    Detach();
                return;
            }
            if (ReferenceEquals(target, labels))
                return;
            Detach();
            if (AdornerLayer.GetAdornerLayer(target) is not { } layer)
            {
                Log.Write($"レイヤー名の一覧に AdornerLayer がありません ({target.GetType().FullName})");
                return;
            }
            Log.Write($"レイヤー名の一覧に接続 ({target.GetType().FullName})");
            labels = target;
            adorner = new FolderBandAdorner(target);
            layer.Add(adorner);
            target.AddHandler(FrameworkElement.ContextMenuOpeningEvent, new ContextMenuEventHandler(LayerMenu.OnContextMenuOpening), handledEventsToo: true);
            adorner.Rebuild();
        }
        catch (Exception ex)
        {
            Log.Write($"フォルダ表示の組み込みに失敗: {ex}");
        }
    }

    static void Detach()
    {
        if (labels is not null)
        {
            labels.RemoveHandler(FrameworkElement.ContextMenuOpeningEvent, new ContextMenuEventHandler(LayerMenu.OnContextMenuOpening));
            if (adorner is not null)
                AdornerLayer.GetAdornerLayer(labels)?.Remove(adorner);
        }
        labels = null;
        adorner = null;
    }

    /// <summary>
    /// レイヤー名の一覧 (YMM4 独自の FastCanvasItemsControl。ItemsControl ではない) を、Items が LayerLabels に
    /// バインドされていることで見分ける。
    /// </summary>
    static FrameworkElement? FindLabelItemsControl()
    {
        if (Application.Current?.MainWindow is not { } window)
            return null;
        var active = TimelineHost.ActiveTimeline;
        return Descendants(window)
            .OfType<FrameworkElement>()
            .Where(fe => fe.IsVisible && ItemsBindingPath(fe) == "LayerLabels")
            .OrderByDescending(fe => ReferenceEquals(TimelineViewModelAccess.TimelineOf(fe.DataContext), active))
            .FirstOrDefault();
    }

    static readonly Dictionary<Type, DependencyProperty?> itemsProperties = [];

    static string? ItemsBindingPath(FrameworkElement element)
    {
        var type = element.GetType();
        if (!itemsProperties.TryGetValue(type, out var property))
        {
            property = type.Name == "FastCanvasItemsControl"
                ? type.GetField("ItemsProperty", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null) as DependencyProperty
                : null;
            itemsProperties[type] = property;
        }
        return property is null ? null : BindingOperations.GetBinding(element, property)?.Path?.Path;
    }

    static string DescribeItemsControls()
    {
        if (Application.Current?.MainWindow is not { } window)
            return "MainWindow なし";
        var list = Descendants(window).OfType<FrameworkElement>()
            .Where(fe => fe.GetType().Name == "FastCanvasItemsControl")
            .Select(fe => $"{ItemsBindingPath(fe) ?? "-"}(visible={fe.IsVisible})");
        return "FastCanvasItemsControl: " + string.Join(", ", list);
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }
}

/// <summary>フォルダの帯・見出しを描く Adorner。</summary>
internal sealed class FolderBandAdorner : Adorner
{
    const double BandWidth = 4;
    const double BandGap = 2;
    static readonly Brush DefaultBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6C, 0x8E, 0xBF)));
    static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    readonly Canvas canvas = new() { ClipToBounds = true };
    readonly VisualCollection children;

    public FolderBandAdorner(UIElement adornedElement) : base(adornedElement)
    {
        children = new VisualCollection(this) { canvas };
        if (adornedElement is FrameworkElement fe)
            fe.SizeChanged += (_, _) => Rebuild();
    }

    static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    protected override int VisualChildrenCount => children.Count;

    protected override Visual GetVisualChild(int index) => children[index];

    protected override Size MeasureOverride(Size constraint)
    {
        canvas.Measure(constraint);
        return AdornedElement.RenderSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        canvas.Arrange(new Rect(AdornedElement.RenderSize));
        return finalSize;
    }

    public void Rebuild()
    {
        canvas.Children.Clear();
        var timeline = TimelineHost.ActiveTimeline;
        if (timeline is null || LayerPatanService.Find(timeline) is not { } tracker)
            return;
        var doc = tracker.Doc;
        if (doc.Folders.Count == 0)
            return;

        var layout = TimelineHost.LayoutOf(timeline);
        double h = TimelineHost.LayerHeight;
        var width = AdornedElement.RenderSize.Width;
        var parents = FolderTree.Parents(doc.Folders);
        int DepthOf(FolderNode f)
        {
            var depth = 0;
            for (var p = parents.GetValueOrDefault(f.Id); p is not null; p = parents.GetValueOrDefault(p.Id))
                depth++;
            return depth;
        }

        foreach (var folder in FolderTree.Ordered(doc.Folders))
        {
            // 畳まれた親の中にあるフォルダは見えない
            if (layout.IsHidden(folder.Start))
                continue;
            var depth = DepthOf(folder);
            var brush = ParseBrush(folder.Color) ?? DefaultBrush;
            var top = layout.LayerToY(folder.Start, h);
            var bottom = layout.LayerToY(folder.End, h) + layout.HeightOf(folder.End, h);
            if (!folder.IsExpanded)
                bottom = top + h;
            var x = depth * (BandWidth + BandGap);

            // 区間を示す縦の帯 (クリックは下のレイヤー名に通す)
            var band = new Border
            {
                Width = BandWidth,
                Height = Math.Max(2, bottom - top - 2),
                Background = brush,
                CornerRadius = new CornerRadius(1),
                Opacity = folder.IsHidden ? 0.4 : 0.9,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(band, x);
            Canvas.SetTop(band, top + 1);
            canvas.Children.Add(band);

            canvas.Children.Add(CreateHeader(folder, brush, x + BandWidth + 1, top, h, width, tracker));
        }
    }

    UIElement CreateHeader(FolderNode folder, Brush brush, double left, double top, double h, double width, TimelineTracker tracker)
    {
        var collapsed = !folder.IsExpanded;
        var chevron = new TextBlock
        {
            FontFamily = IconFont,
            FontSize = 9,
            Text = collapsed ? "" : "",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.White,
            Margin = new Thickness(2, 0, 3, 0),
        };
        var name = new TextBlock
        {
            Text = collapsed ? $"{folder.Name} ({folder.Count})" : folder.Name,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var panel = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(chevron, Dock.Left);
        panel.Children.Add(chevron);
        if (folder.IsHidden)
        {
            var eye = new TextBlock { FontFamily = IconFont, FontSize = 10, Text = "", Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 3, 0) };
            DockPanel.SetDock(eye, Dock.Left);
            panel.Children.Add(eye);
        }
        // 開いているときはレイヤー名の列が狭いので、名前は出さず ▼ だけ (名前はツールチップ)
        if (collapsed)
            panel.Children.Add(name);

        var header = new Border
        {
            Child = panel,
            Height = Math.Max(12, Math.Min(h - 2, 18)),
            CornerRadius = new CornerRadius(3),
            Background = WithAlpha(brush, collapsed ? (byte)0xF0 : (byte)0xD0),
            Cursor = Cursors.Hand,
            ToolTip = $"{folder.Name}  L{folder.Start:D2}–L{folder.End:D2} ({folder.Count}レイヤー)\nクリック: 開く/畳む  ダブルクリック: 名前の変更\n右クリック: フォルダのメニュー",
            Padding = new Thickness(0, 0, 4, 0),
        };
        // 畳んでいるときは行全体を覆ってフォルダの行にする。開いているときは右端に小さな札 (レイヤー名を隠さない)
        if (collapsed)
        {
            header.Width = Math.Max(40, width - left - 2);
            Canvas.SetLeft(header, left);
        }
        else
        {
            header.Padding = new Thickness(0, 0, 1, 0);
            Canvas.SetRight(header, 2);
        }
        Canvas.SetTop(header, top + Math.Max(1, (h - header.Height) / 2));

        header.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2)
            {
                LayerMenu.Rename(tracker, folder.Id);
                return;
            }
            tracker.ExecuteUiOnly(d =>
            {
                if (d.Find(folder.Id) is { } f)
                    f.IsExpanded = !f.IsExpanded;
            });
        };
        header.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu();
            foreach (var item in LayerMenu.FolderItems(tracker, folder.Id))
                menu.Items.Add(item);
            menu.PlacementTarget = header;
            menu.IsOpen = true;
        };
        return header;
    }

    static Brush WithAlpha(Brush brush, byte alpha)
    {
        if (brush is not SolidColorBrush solid)
            return brush;
        var c = solid.Color;
        return Freeze(new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)));
    }

    static Brush? ParseBrush(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        try
        {
            return Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(text)));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
