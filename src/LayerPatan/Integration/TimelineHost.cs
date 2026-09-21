using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using LayerPatan.Core;
using LayerPatan.Services;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Settings;
using YukkuriMovieMaker.UndoRedo;

namespace LayerPatan.Integration;

/// <summary>
/// YMM4 本体のタイムラインへの組み込みの中心。
/// ・起動時に YMM4 のメインウィンドウから開いているプロジェクト (Scenes / UndoRedoManager / 表示中の Timeline) を取得する
/// ・タイムラインごとの行配置 (畳んだフォルダを詰めた LayerLayout) を提供する (Harmony パッチから参照される)
/// ・フォルダの開閉で行配置が変わったら YMM4 のタイムライン表示を再計算させる
/// </summary>
internal static class TimelineHost
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    static readonly ConditionalWeakTable<Timeline, LayoutBox> layouts = new();
    static readonly List<TimelineTracker> hooked = [];
    static DispatcherTimer? bootTimer;
    static object? mainModel;
    static bool started;
    static int connectAttempts;

    sealed class LayoutBox
    {
        public LayerLayout Layout = LayerLayout.Identity;
    }

    /// <summary>表示中のタイムライン (パッチでタイムラインが特定できない箇所はこれを使う)。</summary>
    public static Timeline? ActiveTimeline { get; private set; }

    public static bool IsActive => started && PatchInstaller.IsInstalled;

    public static event EventHandler? LayoutChanged;

    // ───────────────────────── 起動 ─────────────────────────

    /// <summary>プラグインの読み込み時に呼ばれる。メインウィンドウができるまで待ってから接続する。</summary>
    public static void Start()
    {
        Log.Write($"起動 (LayerPatan {typeof(TimelineHost).Assembly.GetName().Version}, YMM4 {typeof(Timeline).Assembly.GetName().Version})");
        if (bootTimer is not null || Application.Current is null)
            return;
        // 起動時に開かれるプロジェクト (前回のファイル・バックアップからの復元) の読み込みに間に合うよう、
        // パッチはメインウィンドウを待たずにここで当てる (行配置の差し替えは接続するまで何もしない)
        try
        {
            PatchInstaller.Install();
            ProjectPersistence.Install();
        }
        catch (Exception ex)
        {
            Log.Write($"パッチの適用に失敗: {ex}");
        }
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            bootTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
            bootTimer.Tick += (_, _) =>
            {
                if (TryConnect())
                    bootTimer.Stop();
            };
            bootTimer.Start();
        });
    }

    static bool TryConnect()
    {
        try
        {
            var mainViewModel = Application.Current?.MainWindow?.DataContext;
            var model = mainViewModel?.GetType().GetField("model", Flags)?.GetValue(mainViewModel);
            if (model is null)
            {
                if (++connectAttempts % 20 == 1)
                    Log.Write($"メインウィンドウ待ち (DataContext={mainViewModel?.GetType().FullName ?? "null"})");
                return false;
            }
            if (model.GetType().GetProperty("Scenes")?.GetValue(model) is not Scenes scenes)
                return false;

            mainModel = model;
            if (model is INotifyPropertyChanged notify)
                notify.PropertyChanged += MainModel_PropertyChanged;
            SettingsBase<YMMSettings>.Default.PropertyChanged += Settings_PropertyChanged;

            TimelineTracker.ProjectModified += (_, _) => MarkProjectModified();
            started = true;
            OnActiveTimelineChanged();
            TimelineOverlay.Start();
            Log.Write($"タイムラインへの組み込みを開始 (パッチ: {PatchInstaller.Summary}, プロジェクトへの保存: {(ProjectPersistence.IsInstalled ? "有効" : "無効")})");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write($"タイムラインへの組み込みに失敗: {ex}");
            bootTimer?.Stop();
            return true;
        }
    }

    static void MainModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "Timeline" or null or "")
            Application.Current.Dispatcher.BeginInvoke(OnActiveTimelineChanged, DispatcherPriority.Background);
    }

    static void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(YMMSettings.LayerHeight))
            LayoutChanged?.Invoke(null, EventArgs.Empty);
    }

    static void OnActiveTimelineChanged()
    {
        if (mainModel is null)
            return;
        var scenes = (Scenes)mainModel.GetType().GetProperty("Scenes")!.GetValue(mainModel)!;
        var timeline = mainModel.GetType().GetProperty("Timeline")?.GetValue(mainModel) as Timeline ?? scenes.Timelines.FirstOrDefault();
        if (timeline is null)
            return;
        var tracker = LayerPatanService.Attach(scenes, scenes.UndoRedoManager, timeline);
        ActiveTimeline = timeline;
        foreach (var t in LayerPatanService.Trackers)
            Hook(t);
        Refresh(null);
    }

    /// <summary>ツールパネル (旧 UI) からの接続。</summary>
    public static TimelineTracker Attach(TimelineToolInfo info)
    {
        var tracker = LayerPatanService.Attach(info.Scenes, info.UndoRedoManager, info.Timeline);
        foreach (var t in LayerPatanService.Trackers)
            Hook(t);
        return tracker;
    }

    static void Hook(TimelineTracker tracker)
    {
        if (hooked.Contains(tracker))
            return;
        hooked.RemoveAll(t => t.IsDisposed);
        hooked.Add(tracker);
        tracker.Changed += (_, _) => UpdateLayout(tracker);
        UpdateLayout(tracker, raise: false);
    }

    static PropertyInfo? isProjectFileSaved;

    /// <summary>折り畳みなど Undo 履歴を通らない変更でも、閉じるときに保存を促されるようにする。</summary>
    static void MarkProjectModified()
    {
        try
        {
            isProjectFileSaved ??= mainModel?.GetType().GetProperty("IsProjectFileSaved", Flags);
            isProjectFileSaved?.SetValue(mainModel, false);
        }
        catch (Exception ex)
        {
            Log.Write($"未保存状態にできませんでした: {ex.Message}");
        }
    }

    // ───────────────────────── 行配置 ─────────────────────────

    public static LayerLayout LayoutOf(Timeline? timeline)
    {
        timeline ??= ActiveTimeline;
        // パッチが当たっていない (YMM4 の更新で内部が変わった) ときは行を詰めない。帯の表示も実際の行に合わせる
        if (!started || timeline is null || !PatchInstaller.IsInstalled)
            return LayerLayout.Identity;
        return layouts.TryGetValue(timeline, out var box) ? box.Layout : LayerLayout.Identity;
    }

    public static int LayerHeight => SettingsBase<YMMSettings>.Default.LayerHeight;

    static void UpdateLayout(TimelineTracker tracker, bool raise = true)
    {
        var next = LayerLayout.From(tracker.Doc.Folders);
        var box = layouts.GetValue(tracker.Timeline, _ => new LayoutBox());
        var previous = box.Layout;
        var changed = !previous.CollapsedRanges.SequenceEqual(next.CollapsedRanges);
        box.Layout = next;
        if (raise && changed && ReferenceEquals(tracker.Timeline, ActiveTimeline))
            Refresh(previous);
        else
            LayoutChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// YMM4 のタイムライン表示に行配置を再計算させる。
    /// YMM4 の各 ViewModel は「レイヤーの高さ」設定の変更で位置を計算し直すので、その変更通知だけを送る (値は変えない)。
    /// </summary>
    /// <param name="previous">変更前の行配置 (スクロール位置を同じレイヤーに保つため)。</param>
    public static void Refresh(LayerLayout? previous)
    {
        if (!started)
            return;
        var timelineViewModel = TimelineViewModelAccess.Active();
        var viewport = TimelineViewModelAccess.GetViewport(timelineViewModel);
        var anchorLayer = viewport is { } vp && previous is not null ? previous.YToLayer(vp.Y + 1, LayerHeight) : -1;
        PatchInstaller.RegisterExistingRows(timelineViewModel);

        RaiseLayerHeightChanged();

        // 高さ変更時の「同じレイヤーが先頭に来るようにスクロール」が行番号をレイヤー番号として扱うので、元の位置へ戻す
        if (viewport is { } before)
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                var layout = LayoutOf(ActiveTimeline);
                var top = anchorLayer >= 0 ? layout.LayerToY(anchorLayer, LayerHeight) : before.Y;
                TimelineViewModelAccess.SetViewport(timelineViewModel, new Rect(new Point(before.X, top), before.Size));
            }, DispatcherPriority.Background);
        }
        LayoutChanged?.Invoke(null, EventArgs.Empty);
    }

    static MethodInfo? onPropertyChanged;

    static void RaiseLayerHeightChanged()
    {
        var settings = SettingsBase<YMMSettings>.Default;
        onPropertyChanged ??= FindOnPropertyChanged(settings.GetType());
        try
        {
            onPropertyChanged?.Invoke(settings, [nameof(YMMSettings.LayerHeight)]);
        }
        catch (TargetInvocationException ex)
        {
            Log.Write($"タイムラインの再計算中に例外: {ex.InnerException}");
        }
    }

    static MethodInfo? FindOnPropertyChanged(Type? type)
    {
        for (; type is not null; type = type.BaseType)
        {
            var method = type.GetMethod("OnPropertyChanged", Flags | BindingFlags.DeclaredOnly, [typeof(string)]);
            if (method is not null)
                return method;
        }
        return null;
    }
}
