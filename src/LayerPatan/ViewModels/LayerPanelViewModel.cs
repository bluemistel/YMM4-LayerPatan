using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LayerPatan.Core;
using LayerPatan.Services;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project.Items;

namespace LayerPatan.ViewModels;

/// <summary>
/// レイヤーフォルダ パネル。
/// YMM4 のタイムラインは全レイヤーを同じ高さで並べる作りのため、本体側の行を畳むことはできない。
/// そこでこのパネル上でレイヤーをフォルダ階層として表示し、畳む・隠す・並べ替えるをここから行う。
/// </summary>
public sealed class LayerPanelViewModel : ObservableObject, IToolViewModel, ITimelineToolViewModel, IDisposable
{
    public static readonly IReadOnlyList<(string Name, Color Color)> Palette =
    [
        ("赤", Color.FromRgb(0xE0, 0x5A, 0x5A)),
        ("橙", Color.FromRgb(0xE8, 0x9A, 0x3C)),
        ("黄", Color.FromRgb(0xD9, 0xC2, 0x3A)),
        ("緑", Color.FromRgb(0x5C, 0xB8, 0x5C)),
        ("水", Color.FromRgb(0x4C, 0xB5, 0xC9)),
        ("青", Color.FromRgb(0x4F, 0x7F, 0xE0)),
        ("紫", Color.FromRgb(0x9B, 0x6B, 0xD6)),
        ("灰", Color.FromRgb(0x8A, 0x8A, 0x8A)),
    ];

    static readonly Brush[] LaneBrushes =
    [
        Freeze(new SolidColorBrush(Color.FromRgb(0xF0, 0xA0, 0x30))),
        Freeze(new SolidColorBrush(Color.FromRgb(0x40, 0xB0, 0xE0))),
        Freeze(new SolidColorBrush(Color.FromRgb(0xC0, 0x70, 0xE0))),
    ];

    readonly Dictionary<string, RowViewModel> rowCache = [];
    readonly DispatcherTimer frameTimer;
    Dictionary<int, List<IItem>> itemsByLayer = [];
    TimelineTracker? tracker;
    ToolState? lastState;
    string statusText = "";
    bool followTimeline = true;
    bool showCurrentItem = true;
    bool disposed;

    public LayerPanelViewModel()
    {
        frameTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
        frameTimer.Tick += (_, _) =>
        {
            frameTimer.Stop();
            UpdateCurrentItems();
        };

        NewFolderCommand = new RelayCommand(p => NewFolder(p as RowViewModel), _ => tracker is not null);
        NewLayerCommand = new RelayCommand(p => NewLayer(p as RowViewModel, below: true), _ => tracker is not null);
        InsertLayerAboveCommand = new RelayCommand(p => NewLayer(p as RowViewModel, below: false));
        InsertLayerBelowCommand = new RelayCommand(p => NewLayer(p as RowViewModel, below: true));
        DeleteCommand = new RelayCommand(p => DeleteSelection(p as RowViewModel), _ => tracker is not null);
        DeleteFolderWithLayersCommand = new RelayCommand(p => DeleteFolderWithLayers(p as FolderRowViewModel));
        UngroupCommand = new RelayCommand(p => Ungroup(p as FolderRowViewModel));
        ToggleExpandCommand = new RelayCommand(p => ToggleExpand(p as FolderRowViewModel));
        ToggleVisibilityCommand = new RelayCommand(p => ToggleVisibility(p as RowViewModel));
        ExpandAllCommand = new RelayCommand(_ => SetAllExpanded(true), _ => tracker is not null);
        CollapseAllCommand = new RelayCommand(_ => SetAllExpanded(false), _ => tracker is not null);
        SelectItemsCommand = new RelayCommand(p => SelectItems(p as RowViewModel));
        ScrollToCommand = new RelayCommand(p => ScrollTo(p as RowViewModel));
        RenameCommand = new RelayCommand(p => BeginRename(p as FolderRowViewModel));
        CommitRenameCommand = new RelayCommand(p => CommitRename(p as FolderRowViewModel));
        SetColorCommand = new RelayCommand(SetColor);
        ApplyColorToLayersCommand = new RelayCommand(p => ApplyColorToLayers(p as FolderRowViewModel));
        FitGroupsCommand = new RelayCommand(p => FitGroups(p as FolderRowViewModel));
        AddGroupControlCommand = new RelayCommand(p => AddGroupControl(p as FolderRowViewModel));
        MoveOutOfFolderCommand = new RelayCommand(p => MoveOutOfFolder(p as RowViewModel));
    }

    static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    // ───────────────────────── IToolViewModel ─────────────────────────

    public string? Title => "レイヤーフォルダ";

    public event EventHandler<CreateNewToolViewRequestedEventArgs>? CreateNewToolViewRequested { add { } remove { } }

    // フォルダ情報はプロジェクトファイルに直接保存する (ProjectPersistence) ので、パネル自体は状態を持たない
    public ToolState SaveState() => lastState ?? new ToolState();

    public void LoadState(ToolState stateData) => lastState = stateData;

    public void SetTimelineToolInfo(TimelineToolInfo info)
    {
        var next = Integration.TimelineHost.Attach(info);
        if (ReferenceEquals(next, tracker))
            return;
        if (tracker is not null)
        {
            tracker.Changed -= Tracker_Changed;
            tracker.CurrentFrameChanged -= Tracker_CurrentFrameChanged;
        }
        tracker = next;
        tracker.Changed += Tracker_Changed;
        tracker.CurrentFrameChanged += Tracker_CurrentFrameChanged;
        rowCache.Clear();
        Rows.Clear();
        Rebuild();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        frameTimer.Stop();
        if (tracker is not null)
        {
            tracker.Changed -= Tracker_Changed;
            tracker.CurrentFrameChanged -= Tracker_CurrentFrameChanged;
        }
    }

    void Tracker_Changed(object? sender, EventArgs e) => Rebuild();

    void Tracker_CurrentFrameChanged(object? sender, EventArgs e)
    {
        if (showCurrentItem && !frameTimer.IsEnabled)
            frameTimer.Start();
    }

    // ───────────────────────── 表示 ─────────────────────────

    public ObservableCollection<RowViewModel> Rows { get; } = [];

    public IEnumerable<RowViewModel> SelectedRows => Rows.Where(r => r.IsSelected);

    public string StatusText { get => statusText; set => Set(ref statusText, value); }

    /// <summary>行を選択したとき YMM4 のタイムラインをそのレイヤーまでスクロールする。</summary>
    public bool FollowTimeline { get => followTimeline; set => Set(ref followTimeline, value); }

    public bool ShowCurrentItem
    {
        get => showCurrentItem;
        set
        {
            if (Set(ref showCurrentItem, value))
                UpdateCurrentItems();
        }
    }

    public IReadOnlyList<ColorChoice> ColorChoices { get; } =
        [.. Palette.Select(p => new ColorChoice(p.Name, p.Color)), new ColorChoice("なし", null)];

    public void Rebuild()
    {
        if (tracker is null || disposed)
            return;

        var timeline = tracker.Timeline;
        var doc = tracker.Doc;
        var settings = timeline.LayerSettings;

        itemsByLayer = timeline.Items
            .GroupBy(i => i.Layer)
            .ToDictionary(g => g.Key, g => g.OrderBy(i => i.Frame).ToList());
        var groups = tracker.GetGroups();
        var spans = groups.Select(g => g.Span).ToList();
        var lanes = BuildLanes(spans);

        var maxLayer = new[]
        {
            timeline.MaxLayer,
            settings.MaxLayer,
            doc.Folders.Select(f => f.End).DefaultIfEmpty(0).Max(),
            itemsByLayer.Keys.DefaultIfEmpty(0).Max(),
        }.Max();
        var lastLayer = maxLayer + 1; // 末尾に空レイヤーを1行 (ドロップ先・新規フォルダ用)

        var parents = FolderTree.Parents(doc.Folders);
        var ordered = FolderTree.Ordered(doc.Folders);
        var rows = new List<RowViewModel>();

        void EmitLayer(int layer, int depth, FolderNode? parent)
        {
            var row = (LayerRowViewModel)GetRow($"L{layer}", () => new LayerRowViewModel(layer));
            row.Depth = depth;
            row.ParentFolderId = parent?.Id;
            var setting = settings.Items.FirstOrDefault(s => s.Layer == layer);
            row.CustomLabel = setting?.Label;
            row.Label = settings.Labels[layer];
            var color = settings.Colors[layer];
            row.ColorBrush = color.A == 0 ? null : Freeze(new SolidColorBrush(color));
            row.IsVisible = settings.IsVisibles[layer];
            row.IsSuppressed = doc.Suppressed.ContainsKey(layer);
            row.OwnVisible = doc.Suppressed.TryGetValue(layer, out var own) ? own : row.IsVisible;
            row.ItemCount = itemsByLayer.TryGetValue(layer, out var list) ? list.Count : 0;
            row.Lanes = lanes.TryGetValue(layer, out var laneList) ? laneList : [];
            var controlling = spans.Where(s => s.Controls(layer)).Select(s => $"L{s.Layer:D2}").Distinct().ToList();
            var controlled = spans.Where(s => s.Layer == layer).Select(s => $"L{s.Layer + 1:D2}–{s.LastControlled:D2}").Distinct().ToList();
            row.GroupInfo = string.Join("\n", new[]
            {
                controlled.Count > 0 ? $"グループ制御: {string.Join(", ", controlled)} を制御" : null,
                controlling.Count > 0 ? $"{string.Join(", ", controlling)} のグループ制御下" : null,
            }.Where(s => s is not null));
            rows.Add(row);
        }

        void Emit(int start, int end, int depth, FolderNode? parent)
        {
            var cursor = start;
            var children = ordered.Where(f => parents.GetValueOrDefault(f.Id)?.Id == parent?.Id).OrderBy(f => f.Start);
            foreach (var child in children)
            {
                for (; cursor < child.Start; cursor++)
                    EmitLayer(cursor, depth, parent);
                EmitFolder(child, depth, parent, spans);
                if (child.IsExpanded)
                    Emit(child.Start, child.End, depth + 1, child);
                cursor = child.End + 1;
            }
            for (; cursor <= end; cursor++)
                EmitLayer(cursor, depth, parent);
        }

        void EmitFolder(FolderNode folder, int depth, FolderNode? parent, List<GroupSpan> groupSpans)
        {
            var row = (FolderRowViewModel)GetRow($"F{folder.Id}", () => new FolderRowViewModel(folder.Id));
            row.Depth = depth;
            row.ParentFolderId = parent?.Id;
            row.SetRange(folder.Start, folder.End);
            if (!row.IsEditing)
                row.Name = folder.Name;
            row.IsExpanded = folder.IsExpanded;
            row.IsHidden = folder.IsHidden;
            row.ColorBrush = ParseColor(folder.Color) is { } c ? Freeze(new SolidColorBrush(c)) : null;
            row.ItemCount = Enumerable.Range(folder.Start, folder.Count).Sum(l => itemsByLayer.TryGetValue(l, out var list) ? list.Count : 0);
            row.Warning = string.Join("\n", LayerOps.FindGroupIssues(folder, groupSpans).Select(issue =>
            {
                var g = groupSpans[issue.GroupIndex];
                return issue.Kind == LayerOps.GroupIssueKind.LeaksOutOfFolder
                    ? $"L{g.Layer:D2} のグループ制御がフォルダの外 (L{g.LastControlled:D2}) まで効いています"
                    : $"L{g.Layer:D2} のグループ制御がフォルダの途中 (L{g.LastControlled:D2}) までしか効いていません";
            }));
            rows.Add(row);
        }

        Emit(0, lastLayer, 0, null);
        SyncRows(rows);
        UpdateCurrentItems();
    }

    RowViewModel GetRow(string key, Func<RowViewModel> create)
    {
        if (!rowCache.TryGetValue(key, out var row))
        {
            row = create();
            rowCache[key] = row;
        }
        return row;
    }

    /// <summary>選択状態やスクロール位置を保つため、コレクションは差分で更新する。</summary>
    void SyncRows(List<RowViewModel> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < Rows.Count && ReferenceEquals(Rows[i], rows[i]))
                continue;
            var index = -1;
            for (var j = i + 1; j < Rows.Count; j++)
            {
                if (ReferenceEquals(Rows[j], rows[i]))
                {
                    index = j;
                    break;
                }
            }
            if (index >= 0)
                Rows.Move(index, i);
            else
                Rows.Insert(i, rows[i]);
        }
        while (Rows.Count > rows.Count)
        {
            var removed = Rows[^1];
            removed.IsSelected = false;
            Rows.RemoveAt(Rows.Count - 1);
        }
        var alive = rows.Select(r => r.Key).ToHashSet();
        foreach (var key in rowCache.Keys.Where(k => !alive.Contains(k)).ToList())
            rowCache.Remove(key);
    }

    /// <summary>グループ制御の範囲を縦線で表すための割り当て (最大3本)。</summary>
    static Dictionary<int, IReadOnlyList<GroupLane>> BuildLanes(List<GroupSpan> spans)
    {
        var result = new Dictionary<int, List<GroupLane>>();
        var laneEnds = new List<int>();
        foreach (var span in spans.Distinct().OrderBy(s => s.Layer).ThenByDescending(s => s.Range))
        {
            var lane = laneEnds.FindIndex(end => end < span.Layer);
            if (lane < 0)
            {
                if (laneEnds.Count >= LaneBrushes.Length)
                    continue;
                laneEnds.Add(span.LastControlled);
                lane = laneEnds.Count - 1;
            }
            else
            {
                laneEnds[lane] = span.LastControlled;
            }
            var tip = $"L{span.Layer:D2} のグループ制御 (L{span.Layer + 1:D2}–{span.LastControlled:D2})";
            for (var layer = span.Layer; layer <= span.LastControlled; layer++)
            {
                var glyph = layer == span.Layer ? "┬" : layer == span.LastControlled ? "└" : "│";
                if (!result.TryGetValue(layer, out var list))
                    result[layer] = list = [];
                while (list.Count < lane)
                    list.Add(new GroupLane(" ", Brushes.Transparent, ""));
                if (list.Count == lane)
                    list.Add(new GroupLane(glyph, LaneBrushes[lane], tip));
            }
        }
        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<GroupLane>)p.Value);
    }

    void UpdateCurrentItems()
    {
        if (tracker is null)
            return;
        var frame = tracker.Timeline.CurrentFrame;
        var active = new HashSet<int>();
        foreach (var row in Rows.OfType<LayerRowViewModel>())
        {
            var item = showCurrentItem && itemsByLayer.TryGetValue(row.Layer, out var list)
                ? list.FirstOrDefault(i => i.Frame <= frame && frame < i.Frame + i.Length)
                : null;
            row.CurrentItem = item is null ? "" : Describe(item);
        }
        if (!showCurrentItem)
            return;
        foreach (var (layer, list) in itemsByLayer)
        {
            if (list.Any(i => i.Frame <= frame && frame < i.Frame + i.Length))
                active.Add(layer);
        }
        foreach (var row in Rows.OfType<FolderRowViewModel>())
        {
            var count = active.Count(l => row.First <= l && l <= row.Last);
            row.Summary = count == 0 ? "" : $"表示中 {count}";
        }
    }

    static string Describe(IItem item)
    {
        var text = string.IsNullOrWhiteSpace(item.Remark) ? item.Label : item.Remark;
        text = text.ReplaceLineEndings(" ");
        return text.Length > 40 ? text[..40] + "…" : text;
    }

    static Color? ParseColor(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        try
        {
            return (Color)ColorConverter.ConvertFromString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    void ShowStatus(string text)
    {
        StatusText = text;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (StatusText == text)
                StatusText = "";
        };
        timer.Start();
    }

    // ───────────────────────── コマンド ─────────────────────────

    public ICommand NewFolderCommand { get; }
    public ICommand NewLayerCommand { get; }
    public ICommand InsertLayerAboveCommand { get; }
    public ICommand InsertLayerBelowCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DeleteFolderWithLayersCommand { get; }
    public ICommand UngroupCommand { get; }
    public ICommand ToggleExpandCommand { get; }
    public ICommand ToggleVisibilityCommand { get; }
    public ICommand ExpandAllCommand { get; }
    public ICommand CollapseAllCommand { get; }
    public ICommand SelectItemsCommand { get; }
    public ICommand ScrollToCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand CommitRenameCommand { get; }
    public ICommand SetColorCommand { get; }
    public ICommand ApplyColorToLayersCommand { get; }
    public ICommand FitGroupsCommand { get; }
    public ICommand AddGroupControlCommand { get; }
    public ICommand MoveOutOfFolderCommand { get; }

    /// <summary>コマンドの対象: 右クリックした行が選択中ならその選択全体、そうでなければその行だけ。</summary>
    List<RowViewModel> Targets(RowViewModel? row)
    {
        if (row is null || row.IsSelected)
        {
            var selected = SelectedRows.ToList();
            if (selected.Count > 0)
                return selected;
        }
        return row is null ? [] : [row];
    }

    FolderNode? FindFolder(Guid? id) => id is { } value ? tracker?.Doc.Find(value) : null;

    void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Write(ex.ToString());
            ShowStatus($"操作に失敗しました: {ex.Message}");
        }
    }

    void NewFolder(RowViewModel? row)
    {
        if (tracker is null)
            return;
        var targets = Targets(row);
        int start, end;
        if (targets.Count == 0)
        {
            // 何も選んでいなければ末尾の空レイヤーでフォルダを作る
            start = end = Rows.OfType<LayerRowViewModel>().Select(r => r.Layer).DefaultIfEmpty(0).Max();
        }
        else
        {
            start = targets.Min(r => r.First);
            end = targets.Max(r => r.Last);
        }
        if (FolderTree.AdjustForFolderHeads(tracker.Doc.Folders, start, end) is not var (adjustedStart, adjustedEnd))
        {
            ShowStatus("既存のフォルダと一部だけ重なるか、フォルダの先頭レイヤーと重なるため作成できません。");
            return;
        }
        if (adjustedStart != start)
            ShowStatus($"L{start:D2} はフォルダの先頭レイヤーのため、L{adjustedStart:D2} から作成しました。");
        (start, end) = (adjustedStart, adjustedEnd);
        var index = tracker.Doc.Folders.Count + 1;
        var color = Palette[(index - 1) % Palette.Count].Color;
        Run(() =>
        {
            var folderId = tracker.CreateFolder(start, end, $"フォルダ {index}", color.ToString());
            foreach (var r in Rows)
                r.IsSelected = false;
            if (rowCache.TryGetValue($"F{folderId}", out var created))
            {
                created.IsSelected = true;
                ((FolderRowViewModel)created).IsEditing = true;
            }
        });
    }

    /// <summary>新しいレイヤーを挿入する。フォルダ行なら末尾に、フォルダ内のレイヤーなら同じフォルダに入れる。</summary>
    void NewLayer(RowViewModel? row, bool below)
    {
        if (tracker is null)
            return;
        row ??= SelectedRows.LastOrDefault();
        if (row is null)
        {
            ShowStatus("挿入する位置のレイヤーかフォルダを選んでください。");
            return;
        }
        Run(() =>
        {
            switch (row)
            {
                case FolderRowViewModel folder when below:
                    tracker.InsertLayers(folder.Last + 1, 1, folder.Id);
                    break;
                case FolderRowViewModel folder:
                    tracker.InsertLayers(folder.First, 1, folder.ParentFolderId);
                    break;
                case LayerRowViewModel layer:
                    tracker.InsertLayers(below ? layer.Layer + 1 : layer.Layer, 1, layer.ParentFolderId);
                    break;
            }
        });
    }

    void DeleteSelection(RowViewModel? row)
    {
        if (tracker is null)
            return;
        var targets = Targets(row);
        var folders = targets.OfType<FolderRowViewModel>().ToList();
        var layers = targets.OfType<LayerRowViewModel>()
            .Where(l => !folders.Any(f => f.First <= l.Layer && l.Layer <= f.Last))
            .Select(l => l.Layer)
            .OrderByDescending(l => l)
            .ToList();
        if (layers.Count > 0)
        {
            var itemCount = layers.Sum(l => itemsByLayer.TryGetValue(l, out var list) ? list.Count : 0);
            var message = $"{layers.Count} 枚のレイヤーを削除します (アイテム {itemCount} 個も削除されます)。\n元に戻すには YMM4 の「元に戻す」を使ってください。";
            if (MessageBox.Show(message, "レイヤーフォルダ", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
            Run(() =>
            {
                foreach (var layer in layers)
                    tracker.DeleteLayers(layer, 1);
            });
        }
        // フォルダ行の削除キーは「フォルダの解除」(レイヤーは消さない)
        foreach (var folder in folders)
            Run(() => tracker.Ungroup(folder.Id));
    }

    void DeleteFolderWithLayers(FolderRowViewModel? row)
    {
        if (tracker is null || FindFolder(row?.Id) is not { } folder)
            return;
        var itemCount = Enumerable.Range(folder.Start, folder.Count).Sum(l => itemsByLayer.TryGetValue(l, out var list) ? list.Count : 0);
        var message = $"フォルダ「{folder.Name}」と中の {folder.Count} レイヤー (アイテム {itemCount} 個) を削除します。";
        if (MessageBox.Show(message, "レイヤーフォルダ", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        Run(() => tracker.DeleteLayers(folder.Start, folder.Count));
    }

    void Ungroup(FolderRowViewModel? row)
    {
        foreach (var folder in Targets(row).OfType<FolderRowViewModel>())
            Run(() => tracker?.Ungroup(folder.Id));
    }

    void ToggleExpand(FolderRowViewModel? row)
    {
        if (tracker is null || row is null)
            return;
        tracker.ExecuteUiOnly(d =>
        {
            if (d.Find(row.Id) is { } f)
                f.IsExpanded = !f.IsExpanded;
        });
    }

    void SetAllExpanded(bool expanded) =>
        tracker?.ExecuteUiOnly(d => d.Folders.ForEach(f => f.IsExpanded = expanded));

    void ToggleVisibility(RowViewModel? row)
    {
        if (tracker is null || row is null)
            return;
        Run(() =>
        {
            switch (row)
            {
                case FolderRowViewModel folder:
                    tracker.SetFolderHidden(folder.Id, !folder.IsHidden);
                    break;
                case LayerRowViewModel layer:
                    tracker.ToggleLayerVisibility(layer.Layer);
                    break;
            }
        });
    }

    void SelectItems(RowViewModel? row)
    {
        if (tracker is null)
            return;
        var targets = Targets(row);
        if (targets.Count == 0)
            return;
        var layers = targets.SelectMany(r => Enumerable.Range(r.First, r.Last - r.First + 1)).ToHashSet();
        tracker.Timeline.SelectItems(tracker.Timeline.Items.Where(i => layers.Contains(i.Layer)));
    }

    void ScrollTo(RowViewModel? row)
    {
        if (tracker is not null && row is not null)
            TimelineScroller.TryScrollToLayer(tracker.Timeline, row.First);
    }

    /// <summary>一覧で行を選んだとき (View から呼ばれる)。</summary>
    public void OnRowActivated(RowViewModel row)
    {
        if (FollowTimeline)
            ScrollTo(row);
    }

    void BeginRename(FolderRowViewModel? row)
    {
        if (row is not null)
            row.IsEditing = true;
    }

    void CommitRename(FolderRowViewModel? row)
    {
        if (tracker is null || row is null || !row.IsEditing)
            return;
        row.IsEditing = false;
        var name = string.IsNullOrWhiteSpace(row.Name) ? "フォルダ" : row.Name.Trim();
        tracker.ExecuteUiOnly(d =>
        {
            if (d.Find(row.Id) is { } f)
                f.Name = name;
        });
    }

    void SetColor(object? parameter)
    {
        if (tracker is null || parameter is not object[] { Length: 2 } args || args[0] is not FolderRowViewModel row || args[1] is not ColorChoice choice)
            return;
        tracker.ExecuteUiOnly(d =>
        {
            if (d.Find(row.Id) is { } f)
                f.Color = choice.Color?.ToString();
        });
    }

    /// <summary>フォルダの色を YMM4 のレイヤー色としても設定する (タイムライン上でもまとまりが分かる)。</summary>
    void ApplyColorToLayers(FolderRowViewModel? row)
    {
        if (tracker is null || FindFolder(row?.Id) is not { } folder)
            return;
        var color = ParseColor(folder.Color) ?? Colors.Transparent;
        Run(() => tracker.Execute(() =>
        {
            for (var layer = folder.Start; layer <= folder.End; layer++)
                tracker.Timeline.LayerSettings.Colors[layer] = color;
        }));
    }

    void FitGroups(FolderRowViewModel? row)
    {
        if (tracker is null || row is null)
            return;
        Run(() =>
        {
            var count = tracker.FitGroupsToFolder(row.Id);
            ShowStatus(count == 0 ? "範囲のずれているグループ制御はありません。" : $"{count} 個のグループ制御の範囲をフォルダに合わせました。");
        });
    }

    void AddGroupControl(FolderRowViewModel? row)
    {
        if (tracker is null || row is null)
            return;
        Run(() =>
        {
            if (!tracker.AddGroupControlToFolder(row.Id))
                ShowStatus("グループ制御を配置できませんでした。");
        });
    }

    /// <summary>フォルダの中のレイヤー/フォルダを、そのフォルダの外 (すぐ下) へ出す。</summary>
    void MoveOutOfFolder(RowViewModel? row)
    {
        if (tracker is null || row is null || FindFolder(row.ParentFolderId) is not { } parent)
            return;
        var grandParent = FolderTree.Parents(tracker.Doc.Folders).GetValueOrDefault(parent.Id);
        // 先頭の子なら上へ、それ以外はフォルダの直後へ出す
        var target = row.First == parent.Start ? parent.Start : parent.End + 1;
        Run(() => MoveRows([row], target, grandParent?.Id));
    }

    // ───────────────────────── ドラッグ & ドロップ ─────────────────────────

    /// <summary>ドラッグする行から、移動するブロック [s, s+n-1] を求める。同じ階層で連続していなければ null。</summary>
    static (int Start, int Count, List<Guid> Folders)? GetBlock(IReadOnlyList<RowViewModel> rows)
    {
        if (rows.Count == 0)
            return null;
        var sorted = rows.OrderBy(r => r.First).ToList();
        var parent = sorted[0].ParentFolderId;
        for (var i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].ParentFolderId != parent || sorted[i].First != sorted[i - 1].Last + 1)
                return null;
        }
        var folders = sorted.OfType<FolderRowViewModel>().Select(f => f.Id).ToList();
        return (sorted[0].First, sorted[^1].Last - sorted[0].First + 1, folders);
    }

    /// <summary>ドロップ位置 → (挿入位置 t, 所属させるフォルダ)。</summary>
    (int Target, Guid? Into)? ResolveDrop(RowViewModel target, DropZone zone) => (target, zone) switch
    {
        (LayerRowViewModel l, DropZone.Before) => (l.Layer, l.ParentFolderId),
        (LayerRowViewModel l, _) => (l.Layer + 1, l.ParentFolderId),
        (FolderRowViewModel f, DropZone.Before) => (f.First, f.ParentFolderId),
        (FolderRowViewModel f, DropZone.Into) => (f.Last + 1, f.Id),
        // 開いたフォルダの直後 = 先頭レイヤー (フォルダの行) の次
        (FolderRowViewModel f, DropZone.After) when f.IsExpanded => (f.First + 1, f.Id),
        (FolderRowViewModel f, DropZone.After) => (f.Last + 1, f.ParentFolderId),
        _ => null,
    };

    /// <summary>ドラッグ開始時に移動対象となる行: 掴んだ行が選択中なら選択全体。</summary>
    public List<RowViewModel> GetDragRows(RowViewModel pressed)
    {
        if (!pressed.IsSelected)
            return [pressed];
        var selected = SelectedRows.ToList();
        // 選択の中にフォルダがあれば、その中身の行は親フォルダと一緒に動くので除く
        var folders = selected.OfType<FolderRowViewModel>().ToList();
        return selected.Where(r => !folders.Any(f => !ReferenceEquals(f, r) && f.First <= r.First && r.Last <= f.Last && r.Depth > f.Depth)).ToList();
    }

    public bool CanDrop(IReadOnlyList<RowViewModel> rows, RowViewModel target, DropZone zone)
    {
        if (tracker is null || GetBlock(rows) is not { } block || ResolveDrop(target, zone) is not { } drop)
            return false;
        if (!LayerOps.IsValidMoveTarget(block.Start, block.Count, drop.Target))
            return false;
        // 自分自身 (または子孫) の中へは入れられない
        if (drop.Into is { } into && FindFolder(into) is { } intoFolder && block.Start <= intoFolder.Start && intoFolder.End <= block.Start + block.Count - 1)
            return false;
        var unchanged = (drop.Target == block.Start || drop.Target == block.Start + block.Count) && drop.Into == rows[0].ParentFolderId;
        return !unchanged;
    }

    public void Drop(IReadOnlyList<RowViewModel> rows, RowViewModel target, DropZone zone)
    {
        if (!CanDrop(rows, target, zone) || ResolveDrop(target, zone) is not { } drop)
            return;
        Run(() => MoveRows(rows, drop.Target, drop.Into));
    }

    void MoveRows(IReadOnlyList<RowViewModel> rows, int target, Guid? into)
    {
        if (tracker is null)
            return;
        if (GetBlock(rows) is not { } block)
        {
            ShowStatus("同じ階層で連続した行だけをまとめて移動できます。");
            return;
        }
        if (!LayerOps.IsValidMoveTarget(block.Start, block.Count, target))
            return;
        tracker.MoveBlock(block.Start, block.Count, target, into, block.Folders);
    }
}

public sealed record ColorChoice(string Name, Color? Color)
{
    public Brush Brush { get; } = Color is { } c ? new SolidColorBrush(c) : Brushes.Transparent;
}
