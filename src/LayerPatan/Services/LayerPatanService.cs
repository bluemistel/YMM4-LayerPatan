using System.ComponentModel;
using LayerPatan.Core;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.UndoRedo;

namespace LayerPatan.Services;

/// <summary>
/// 開いているプロジェクトの全シーンを監視する。
/// ツールパネルが閉じていても (ViewModel が破棄されていても) 監視を続けるため static にしている。
/// </summary>
internal static class LayerPatanService
{
    static Scenes? scenes;
    static UndoRedoManager? undoRedoManager;
    static readonly Dictionary<Timeline, TimelineTracker> trackers = new(ReferenceEqualityComparer.Instance);
    /// <summary>プロジェクトファイルから読み込んだが、まだ対応するシーン (トラッカー) が無いもの。</summary>
    static readonly Dictionary<Guid, FolderDocument> pendingImports = [];

    public static TimelineTracker Attach(TimelineToolInfo info) => Attach(info.Scenes, info.UndoRedoManager, info.Timeline);

    public static TimelineTracker Attach(Scenes targetScenes, UndoRedoManager targetUndoRedoManager, Timeline timeline)
    {
        if (!ReferenceEquals(scenes, targetScenes) || !ReferenceEquals(undoRedoManager, targetUndoRedoManager))
        {
            Reset();
            scenes = targetScenes;
            undoRedoManager = targetUndoRedoManager;
            scenes.PropertyChanged += Scenes_PropertyChanged;
        }
        SyncTrackers();
        return GetOrCreate(timeline);
    }

    public static IReadOnlyCollection<TimelineTracker> Trackers => trackers.Values;

    public static TimelineTracker? Find(Timeline timeline) => trackers.GetValueOrDefault(timeline);

    /// <summary>トラッカーが増減した (シーンの追加・削除、プロジェクトの切り替え)。</summary>
    public static event EventHandler? TrackersChanged;

    static void Reset()
    {
        if (scenes is not null)
            scenes.PropertyChanged -= Scenes_PropertyChanged;
        foreach (var tracker in trackers.Values)
            tracker.Dispose();
        trackers.Clear();
        scenes = null;
        undoRedoManager = null;
    }

    static void Scenes_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Scenes.Timelines))
            SyncTrackers();
    }

    static void SyncTrackers()
    {
        if (scenes is null)
            return;
        var alive = scenes.Timelines.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var timeline in trackers.Keys.Where(t => !alive.Contains(t)).ToList())
        {
            trackers[timeline].Dispose();
            trackers.Remove(timeline);
        }
        foreach (var timeline in scenes.Timelines)
            GetOrCreate(timeline);
        TrackersChanged?.Invoke(null, EventArgs.Empty);
    }

    static TimelineTracker GetOrCreate(Timeline timeline)
    {
        if (trackers.TryGetValue(timeline, out var tracker))
            return tracker;
        var doc = pendingImports.Remove(timeline.ID, out var imported) ? imported : FolderStore.Load(timeline.ID);
        doc.TimelineId = timeline.ID;
        // 以前の版で作られた「親と同じレイヤーから始まるサブフォルダ」を直す
        LayerOps.NormalizeFolderHeads(doc.Folders);
        tracker = new TimelineTracker(timeline, undoRedoManager ?? throw new InvalidOperationException("UndoRedoManager が未設定です。"), doc);
        trackers[timeline] = tracker;
        return tracker;
    }

    /// <summary>プロジェクトファイルに書き込む内容 (現在のプロジェクトの全シーン分)。</summary>
    public static Dictionary<Guid, FolderDocument> Export() =>
        trackers.Values
            .Where(t => t.Doc.Folders.Count > 0 || t.Doc.Suppressed.Count > 0)
            .GroupBy(t => t.Timeline.ID)
            .ToDictionary(g => g.Key, g => g.First().Doc.Clone());

    /// <summary>フォルダ情報が変わった (プロジェクトへの保存内容を作り直す合図)。</summary>
    public static event EventHandler? DocumentsChanged;

    public static void NotifyDocumentsChanged() => DocumentsChanged?.Invoke(null, EventArgs.Empty);

    /// <summary>開こうとしているプロジェクトに保存されていたフォルダ情報。この後に作られるシーンに使う。</summary>
    public static void LoadFromProject(Dictionary<Guid, FolderDocument> docs)
    {
        pendingImports.Clear();
        foreach (var (id, doc) in docs)
        {
            doc.TimelineId = id;
            pendingImports[id] = doc;
        }
    }
}
