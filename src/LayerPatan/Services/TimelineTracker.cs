using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using LayerPatan.Core;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Project.Items;
using YukkuriMovieMaker.UndoRedo;

namespace LayerPatan.Services;

/// <summary>
/// 1つのタイムライン(シーン)を監視し、フォルダ情報を YMM4 側の変化に追従させる。
///
/// ・YMM4 のデータ構造 (アイテム・レイヤー) にフォルダを埋め込まない。フォルダは位置区間としてプラグインが持つ。
/// ・YMM4 本体でのレイヤー挿入/削除 (Undo/Redo 含む) は「どのアイテムがどのレイヤーにあったか」の差分から推定して区間をずらす。
/// ・プラグインからの操作は YMM4 の Undo 履歴に「フォルダ情報の変更」も一緒に積むので、Ctrl+Z で両方が戻る。
/// </summary>
internal sealed class TimelineTracker : IDisposable
{
    readonly UndoRedoManager undoRedoManager;
    readonly Dispatcher dispatcher;
    Dictionary<IItem, int> itemLayers = new(ReferenceEqualityComparer.Instance);
    ImmutableList<LayerSetting> settingsSnapshot = [];
    bool checkPending;
    bool skipInference;
    Trigger pendingTrigger;
    /// <summary>YMM4 本体の操作で推定・補正したフォルダ情報の履歴 (Undo/Redo で推定に頼らず正確に戻すため)。</summary>
    readonly Stack<ExternalChange> externalUndo = new();
    readonly Stack<ExternalChange> externalRedo = new();

    enum Trigger { None, Recorded, Undoed, Redoed }

    sealed record ExternalChange(
        FolderDocument Before,
        FolderDocument After,
        Dictionary<IItem, int> LayersBefore,
        Dictionary<IItem, int> LayersAfter);
    bool inOwnOperation;
    bool disposed;

    public Timeline Timeline { get; }
    public bool IsDisposed => disposed;
    public FolderDocument Doc { get; private set; }

    /// <summary>フォルダ情報・レイヤー構成・アイテムのどれかが変わった (一覧の再構築が必要)。</summary>
    public event EventHandler? Changed;
    /// <summary>再生位置が変わった。</summary>
    public event EventHandler? CurrentFrameChanged;

    public TimelineTracker(Timeline timeline, UndoRedoManager undoRedoManager, FolderDocument doc)
    {
        Timeline = timeline;
        this.undoRedoManager = undoRedoManager;
        dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        Doc = doc;
        TakeSnapshot();

        timeline.PropertyChanged += Timeline_PropertyChanged;
        timeline.LayerSettings.PropertyChanged += LayerSettings_PropertyChanged;
        undoRedoManager.Recorded += UndoRedoManager_Recorded;
        undoRedoManager.Undoed += UndoRedoManager_Undoed;
        undoRedoManager.Redoed += UndoRedoManager_Redoed;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Timeline.PropertyChanged -= Timeline_PropertyChanged;
        Timeline.LayerSettings.PropertyChanged -= LayerSettings_PropertyChanged;
        undoRedoManager.Recorded -= UndoRedoManager_Recorded;
        undoRedoManager.Undoed -= UndoRedoManager_Undoed;
        undoRedoManager.Redoed -= UndoRedoManager_Redoed;
    }

    /// <summary>プロジェクトファイル側の情報の方が新しいときなどに丸ごと差し替える。</summary>
    public void ReplaceDocument(FolderDocument doc)
    {
        Doc = doc;
        Doc.TimelineId = Timeline.ID;
        FolderStore.Save(Doc);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ───────────────────────── 監視 ─────────────────────────

    void Timeline_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Timeline.CurrentFrame):
                CurrentFrameChanged?.Invoke(this, EventArgs.Empty);
                break;
            case nameof(Timeline.Items):
            case nameof(Timeline.MaxLayer):
            case nameof(Timeline.Length):
                ScheduleCheck();
                break;
        }
    }

    void LayerSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e) => ScheduleCheck();

    void UndoRedoManager_Recorded(object? sender, EventArgs e) => Schedule(Trigger.Recorded);

    void UndoRedoManager_Undoed(object? sender, EventArgs e) => Schedule(Trigger.Undoed);

    void UndoRedoManager_Redoed(object? sender, EventArgs e) => Schedule(Trigger.Redoed);

    void Schedule(Trigger trigger)
    {
        pendingTrigger = trigger;
        ScheduleCheck();
    }

    void ScheduleCheck()
    {
        if (checkPending || disposed)
            return;
        checkPending = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, Check);
    }

    void Check()
    {
        checkPending = false;
        if (disposed || inOwnOperation)
            return;
        var trigger = pendingTrigger;
        pendingTrigger = Trigger.None;

        var docChanged = false;
        if (skipInference)
        {
            // Undo/Redo でフォルダ情報もまとめて戻したので推定は不要
            skipInference = false;
        }
        else if (trigger == Trigger.Undoed && externalUndo.TryPeek(out var undone) && LayersMatch(undone.LayersBefore))
        {
            // YMM4 本体の操作の Undo: 記録しておいた変更前の状態へ正確に戻す
            externalRedo.Push(externalUndo.Pop());
            Doc = undone.Before.Clone();
            docChanged = true;
        }
        else if (trigger == Trigger.Redoed && externalRedo.TryPeek(out var redone) && LayersMatch(redone.LayersAfter))
        {
            externalUndo.Push(externalRedo.Pop());
            Doc = redone.After.Clone();
            docChanged = true;
        }
        else if (!ReferenceEquals(settingsSnapshot, Timeline.LayerSettings.Items))
        {
            // YMM4 のレイヤー挿入/削除は必ず LayerSettings を書き換える。
            // アイテムの個別移動では LayerSettings は変わらないので、ここを入口にして誤検出を防ぐ。
            var changes = InferStructuralChanges();
            if (changes is { Count: > 0 })
            {
                var before = Doc.Clone();
                foreach (var change in changes)
                    ApplyExternalChange(change);
                docChanged = true;
                if (trigger == Trigger.Recorded)
                {
                    externalUndo.Push(new ExternalChange(before, Doc.Clone(), itemLayers, CurrentLayers()));
                    externalRedo.Clear();
                    if (changes.Count == 1)
                        FixGroupRanges(before, changes[0]);
                }
            }
        }

        // フォルダで隠しているレイヤーをユーザーが YMM4 側で表示に戻した → そのレイヤーは管理対象から外す
        foreach (var layer in Doc.Suppressed.Keys.ToList())
        {
            if (Timeline.LayerSettings.IsVisibles[layer])
            {
                Doc.Suppressed.Remove(layer);
                docChanged = true;
            }
        }

        TakeSnapshot();
        if (docChanged)
        {
            Doc.UpdatedAt = DateTime.UtcNow;
            FolderStore.Save(Doc);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// YMM4 本体でフォルダ内にレイヤーを挿入/削除したとき、グループ制御の範囲を補正する。
    /// 挿入の直後に「範囲の補正」として別の Undo 操作に積む (Ctrl+Z 1回目で補正、2回目で挿入が戻る)。
    /// </summary>
    void FixGroupRanges(FolderDocument before, LayerChange change)
    {
        var groups = GetGroups();
        var fixes = LayerOps.FixGroupsAfterExternalChange(before.Folders, change, groups.Select(g => g.Span).ToList());
        var changed = false;
        for (var i = 0; i < groups.Count; i++)
        {
            if (fixes[i] is { } range && groups[i].Item.GroupRange != range)
            {
                groups[i].Item.GroupRange = range;
                changed = true;
            }
        }
        if (changed)
            undoRedoManager.Record();
    }

    List<LayerChange>? InferStructuralChanges()
    {
        var pairs = new List<(int Old, int New)>();
        var survivingOldLayers = new HashSet<int>();
        foreach (var item in Timeline.Items)
        {
            if (itemLayers.TryGetValue(item, out var oldLayer))
            {
                pairs.Add((oldLayer, item.Layer));
                survivingOldLayers.Add(oldLayer);
            }
        }
        var vanished = itemLayers.Values.Where(l => !survivingOldLayers.Contains(l)).ToHashSet();

        // アイテムの無いレイヤーでも、ラベルや色が付いていれば LayerSetting の移動から追える
        pairs.AddRange(MatchSettings(settingsSnapshot, Timeline.LayerSettings.Items));

        var oldEmpty = settingsSnapshot.Where(s => s.IsEmpty()).Select(s => s.Layer).ToHashSet();
        var hints = Timeline.LayerSettings.Items.Where(s => s.IsEmpty()).Select(s => s.Layer).Where(l => !oldEmpty.Contains(l)).ToHashSet();

        return ShiftDetector.Detect(pairs, vanished, hints);
    }

    static IEnumerable<(int Old, int New)> MatchSettings(ImmutableList<LayerSetting> before, ImmutableList<LayerSetting> after)
    {
        static (string?, System.Windows.Media.Color, bool, double) Key(LayerSetting s) => (s.Label, s.Color, s.IsHidden, s.Volume);
        var oldUnique = before.Where(s => !s.IsEmpty()).GroupBy(Key).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().Layer);
        foreach (var group in after.Where(s => !s.IsEmpty()).GroupBy(Key).Where(g => g.Count() == 1))
        {
            if (oldUnique.TryGetValue(group.Key, out var oldLayer))
                yield return (oldLayer, group.First().Layer);
        }
    }

    void ApplyExternalChange(LayerChange change)
    {
        if (change.Kind == LayerChangeKind.Insert)
        {
            LayerOps.ApplyInsertToFolders(Doc.Folders, change.Position, change.Count, null);
            Doc.Suppressed = LayerOps.RemapKeys(Doc.Suppressed, LayerOps.InsertMap(change.Position, change.Count));
        }
        else
        {
            LayerOps.ApplyDeleteToFolders(Doc.Folders, change.Position, change.Count);
            LayerOps.NormalizeFolderHeads(Doc.Folders);
            Doc.Suppressed = LayerOps.RemapKeys(Doc.Suppressed, LayerOps.DeleteMap(change.Position, change.Count));
        }
    }

    Dictionary<IItem, int> CurrentLayers()
    {
        var map = new Dictionary<IItem, int>(ReferenceEqualityComparer.Instance);
        foreach (var item in Timeline.Items)
            map[item] = item.Layer;
        return map;
    }

    /// <summary>現在のアイテム配置が、記録した配置と一致するか。</summary>
    bool LayersMatch(Dictionary<IItem, int> expected) =>
        Timeline.Items.Count == expected.Count && Timeline.Items.All(i => expected.TryGetValue(i, out var layer) && layer == i.Layer);

    void TakeSnapshot()
    {
        itemLayers = CurrentLayers();
        settingsSnapshot = Timeline.LayerSettings.Items;
    }

    // ───────────────────────── 操作の共通処理 ─────────────────────────

    /// <summary>
    /// プラグインからの操作を実行する。
    /// record = true のとき、YMM4 の Undo 履歴に「タイムラインの変更 + フォルダ情報の変更」を1つの操作として積む。
    /// </summary>
    public void Execute(Action body, bool record = true)
    {
        var before = Doc.Clone();
        inOwnOperation = true;
        try
        {
            body();
        }
        finally
        {
            inOwnOperation = false;
        }
        Doc.UpdatedAt = DateTime.UtcNow;

        if (record)
        {
            var after = Doc.Clone();
            undoRedoManager.AddCommand(new UndoRedoActionCommand(() => RestoreFromHistory(before), () => RestoreFromHistory(after)));
            undoRedoManager.Record();
        }

        TakeSnapshot();
        FolderStore.Save(Doc);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    void RestoreFromHistory(FolderDocument doc)
    {
        if (disposed)
            return;
        Doc = doc.Clone();
        skipInference = true;
        FolderStore.Save(Doc);
        ScheduleCheck();
    }

    /// <summary>表示だけの変更 (折り畳み・名前・色)。Undo 履歴には積まないが、プロジェクトは「未保存」にする。</summary>
    public void ExecuteUiOnly(Action<FolderDocument> body)
    {
        body(Doc);
        Doc.UpdatedAt = DateTime.UtcNow;
        FolderStore.Save(Doc);
        ProjectModified?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Undo 履歴を通らない変更でプロジェクトが変わった。</summary>
    public static event EventHandler? ProjectModified;

    public List<(GroupItem Item, GroupSpan Span)> GetGroups() =>
        Timeline.Items.OfType<GroupItem>().Select(g => (g, new GroupSpan(g.Layer, g.GroupRange))).ToList();

    /// <summary>レイヤー番号の対応とグループ制御範囲の補正を YMM4 側へ反映する。</summary>
    void ApplyPlan(LayerPlan plan, List<(GroupItem Item, GroupSpan Span)> groups)
    {
        var removed = Timeline.Items.Where(i => plan.Map(i.Layer) < 0).ToList();
        if (removed.Count > 0)
            Timeline.DeleteItems(removed);

        for (var i = 0; i < groups.Count; i++)
        {
            var item = groups[i].Item;
            if (plan.Map(groups[i].Span.Layer) >= 0 && item.GroupRange != plan.GroupRanges[i])
                item.GroupRange = plan.GroupRanges[i];
        }

        foreach (var item in Timeline.Items)
        {
            var layer = plan.Map(item.Layer);
            if (layer >= 0 && layer != item.Layer)
                item.Layer = layer;
        }

        var settings = Timeline.LayerSettings.Items
            .Select(s => s with { Layer = plan.Map(s.Layer) })
            .Where(s => s.Layer >= 0)
            .ToImmutableList();
        if (!settings.SequenceEqual(Timeline.LayerSettings.Items))
            Timeline.LayerSettings.Items = settings;

        Timeline.LayerSelection.Clear();
        Doc = plan.Doc;
        ReconcileVisibility();
        Timeline.RefreshTimelineLengthAndMaxLayer();
    }

    /// <summary>非表示フォルダの中にあるレイヤーを隠し、外に出たレイヤーは元の可視状態へ戻す。</summary>
    void ReconcileVisibility()
    {
        var visibles = Timeline.LayerSettings.IsVisibles;
        foreach (var folder in Doc.Folders.Where(f => f.IsHidden))
        {
            for (var layer = folder.Start; layer <= folder.End; layer++)
            {
                if (Doc.Suppressed.ContainsKey(layer))
                    continue;
                var visible = visibles[layer];
                Doc.Suppressed[layer] = visible;
                if (visible)
                    visibles[layer] = false;
            }
        }
        foreach (var (layer, visible) in Doc.Suppressed.ToList())
        {
            if (FolderTree.IsLayerInHiddenFolder(Doc.Folders, layer))
                continue;
            if (visibles[layer] != visible)
                visibles[layer] = visible;
            Doc.Suppressed.Remove(layer);
        }
    }

    // ───────────────────────── レイヤー構造の操作 ─────────────────────────

    /// <summary>p の位置に n 枚の空レイヤーを挿入し、into フォルダの一員にする。</summary>
    public void InsertLayers(int p, int n, Guid? into) => Execute(() =>
    {
        var groups = GetGroups();
        var plan = LayerOps.PlanInsert(Doc, p, n, into, groups.Select(g => g.Span).ToList());
        ApplyPlan(plan, groups);
    });

    /// <summary>[p, p+n-1] のレイヤーをアイテムごと削除する。</summary>
    public void DeleteLayers(int p, int n) => Execute(() =>
    {
        var groups = GetGroups();
        var plan = LayerOps.PlanDelete(Doc, p, n, groups.Select(g => g.Span).ToList());
        ApplyPlan(plan, groups);
    });

    /// <summary>ブロック [s, s+n-1] を t の直前へ移動する。</summary>
    public void MoveBlock(int s, int n, int t, Guid? into, IReadOnlyCollection<Guid> movingFolders) => Execute(() =>
    {
        var groups = GetGroups();
        var plan = LayerOps.PlanMove(Doc, s, n, t, into, movingFolders, groups.Select(g => g.Span).ToList());
        ApplyPlan(plan, groups);
    });

    // ───────────────────────── フォルダの操作 ─────────────────────────

    /// <summary>フォルダは最低この枚数で作る (先頭レイヤーはフォルダの行になるので、1枚だと中身を入れる場所が無い)。</summary>
    public const int MinimumFolderLayers = 2;

    /// <summary>
    /// フォルダを作る。範囲が 1 枚だけのときは、すぐ下にフォルダの一員として空のレイヤーを追加して 2 枚にする
    /// (フォルダ作成とレイヤー追加は 1 回の Undo で戻る)。戻り値はフォルダの ID。
    /// </summary>
    public Guid CreateFolder(int start, int end, string name, string? color)
    {
        var folder = new FolderNode { Name = name, Start = start, End = end, Color = color };
        Execute(() =>
        {
            Doc.Folders.Add(folder);
            var missing = MinimumFolderLayers - folder.Count;
            if (missing > 0)
            {
                var groups = GetGroups();
                var plan = LayerOps.PlanInsert(Doc, folder.End + 1, missing, folder.Id, groups.Select(g => g.Span).ToList());
                ApplyPlan(plan, groups);
            }
            // 非表示の親フォルダの中に作った場合は親の状態に合わせる
            ReconcileVisibility();
        });
        return folder.Id;
    }

    /// <summary>フォルダを解除する (レイヤーはそのまま残す)。</summary>
    public void Ungroup(Guid folderId) => Execute(() =>
    {
        Doc.Folders.RemoveAll(f => f.Id == folderId);
        ReconcileVisibility();
    });

    public void SetFolderHidden(Guid folderId, bool hidden) => Execute(() =>
    {
        if (Doc.Find(folderId) is not { } folder)
            return;
        folder.IsHidden = hidden;
        ReconcileVisibility();
    });

    /// <summary>レイヤーの目のアイコン。フォルダで隠れている間は「フォルダを開いた後の状態」を切り替える。</summary>
    public void ToggleLayerVisibility(int layer) => Execute(() =>
    {
        if (Doc.Suppressed.TryGetValue(layer, out var visible))
            Doc.Suppressed[layer] = !visible;
        else
            Timeline.LayerSettings.IsVisibles[layer] = !Timeline.LayerSettings.IsVisibles[layer];
    });

    /// <summary>フォルダ境界とずれているグループ制御の範囲をフォルダ末尾に合わせる。</summary>
    public int FitGroupsToFolder(Guid folderId)
    {
        if (Doc.Find(folderId) is not { } folder)
            return 0;
        var groups = GetGroups();
        var issues = LayerOps.FindGroupIssues(folder, groups.Select(g => g.Span).ToList());
        if (issues.Count == 0)
            return 0;
        Execute(() =>
        {
            foreach (var issue in issues)
                groups[issue.GroupIndex].Item.GroupRange = Math.Max(1, issue.SuggestedRange);
        });
        return issues.Count;
    }

    /// <summary>フォルダの先頭に新しいレイヤーを作り、フォルダ全体を制御するグループ制御を置く。</summary>
    public bool AddGroupControlToFolder(Guid folderId)
    {
        if (Doc.Find(folderId) is not { } folder)
            return false;
        var added = false;
        Execute(() =>
        {
            var groups = GetGroups();
            var plan = LayerOps.PlanInsert(Doc, folder.Start, 1, folder.Id, groups.Select(g => g.Span).ToList());
            ApplyPlan(plan, groups);
            var updated = Doc.Find(folderId)!;
            var item = new GroupItem
            {
                Frame = 0,
                Length = Math.Max(1, Timeline.Length),
                Layer = updated.Start,
                GroupRange = Math.Max(1, updated.End - updated.Start),
            };
            added = Timeline.TryAddItems([item], 0, updated.Start, isItemSelectionEnabled: false);
            Timeline.RefreshTimelineLengthAndMaxLayer();
        });
        return added;
    }

    // ───────────────────────── 選択 ─────────────────────────

    public void SelectItemsInLayers(int start, int end) =>
        Timeline.SelectItems(Timeline.Items.Where(i => start <= i.Layer && i.Layer <= end));
}
