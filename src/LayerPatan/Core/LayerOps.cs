namespace LayerPatan.Core;

/// <summary>構造変更 (挿入・削除・移動) の結果。YMM4 への反映は呼び出し側が行う。</summary>
public sealed class LayerPlan
{
    public required FolderDocument Doc { get; init; }
    /// <summary>旧レイヤー番号 → 新レイヤー番号 (削除されたレイヤーは -1)。</summary>
    public required Func<int, int> Map { get; init; }
    /// <summary>入力 groups と同じ並びの、補正後のグループ制御範囲。</summary>
    public required IReadOnlyList<int> GroupRanges { get; init; }
}

/// <summary>
/// レイヤー構造変更時のフォルダ区間・グループ制御範囲の補正ロジック。
///
/// 方針: 「どのレイヤーがどのフォルダ / どのグループ制御に属しているか」を保つように区間を動かす。
/// YMM4 標準のレイヤー挿入はグループ制御の範囲 (GroupRange) を補正しないため、
/// 範囲の途中に挿入すると末尾のレイヤーが制御から外れてしまう。プラグイン経由の操作ではこれを補正する。
/// </summary>
public static class LayerOps
{
    // ───────────────────────── フォルダ区間の補正 ─────────────────────────

    /// <summary>
    /// p の位置に n 枚挿入したときのフォルダ区間補正。
    /// into = 新レイヤーを入れたいフォルダ。null のときは「区間の内側 (Start &lt; p ≦ End) なら含める」既定ルール。
    /// into が指定されていれば、フォルダ先頭 (p == Start) や末尾の直後 (p == End+1) でも内側として扱う。
    /// </summary>
    public static void ApplyInsertToFolders(List<FolderNode> folders, int p, int n, Guid? into)
    {
        if (n <= 0)
            return;
        var chain = FolderTree.SelfAndAncestors(folders, into).Select(f => f.Id).ToHashSet();
        foreach (var f in folders)
        {
            var inChain = chain.Contains(f.Id);
            if (f.Start < p && p <= f.End)
            {
                f.End += n;
            }
            else if (p <= f.Start)
            {
                if (inChain && p == f.Start)
                {
                    f.End += n;
                }
                else
                {
                    f.Start += n;
                    f.End += n;
                }
            }
            else if (inChain && p == f.End + 1)
            {
                f.End += n;
            }
        }
    }

    /// <summary>[p, p+n-1] を削除したときのフォルダ区間補正。空になったフォルダは End &lt; Start になる。</summary>
    public static void ApplyDeleteToFolders(List<FolderNode> folders, int p, int n)
    {
        if (n <= 0)
            return;
        var q = p + n - 1;
        foreach (var f in folders)
        {
            var before = Math.Max(0, Math.Min(q, f.Start - 1) - p + 1);
            var overlap = f.IsEmpty ? 0 : Math.Max(0, Math.Min(q, f.End) - Math.Max(p, f.Start) + 1);
            f.Start -= before;
            f.End -= before + overlap;
        }
    }

    public static void PruneEmptyFolders(List<FolderNode> folders) => folders.RemoveAll(f => f.IsEmpty);

    /// <summary>
    /// 親と同じレイヤーから始まるサブフォルダを一段下から始まるように直す (先頭レイヤーはフォルダの行なので重ねない)。
    /// 以前の版で作られたデータや、先頭レイヤーの削除で先頭が重なったときに使う。1枚しかないサブフォルダは解除される。
    /// </summary>
    public static void NormalizeFolderHeads(List<FolderNode> folders)
    {
        for (var guard = 0; guard < 1000; guard++)
        {
            var parents = FolderTree.Parents(folders);
            var child = FolderTree.Ordered(folders).FirstOrDefault(f => parents.GetValueOrDefault(f.Id) is { } p && p.Start == f.Start);
            if (child is null)
                break;
            child.Start++;
            if (child.IsEmpty)
                folders.Remove(child);
        }
        PruneEmptyFolders(folders);
    }

    // ───────────────────────── レイヤー番号の対応 ─────────────────────────

    public static Func<int, int> InsertMap(int p, int n) => x => x >= p ? x + n : x;

    public static Func<int, int> DeleteMap(int p, int n) => x => x < p ? x : x < p + n ? -1 : x - n;

    /// <summary>挿入先 t (元の番号基準) を、ブロック [s, s+n-1] を取り除いた後の番号に直す。</summary>
    public static int InsertionPointAfterRemoval(int s, int n, int t) => t > s ? t - n : t;

    /// <summary>ブロック [s, s+n-1] を t の位置 (元の番号基準・t の直前) へ移動したときの対応。</summary>
    public static Func<int, int> MoveMap(int s, int n, int t)
    {
        var p = InsertionPointAfterRemoval(s, n, t);
        return x =>
        {
            if (s <= x && x < s + n)
                return p + (x - s);
            var removed = x >= s + n ? x - n : x;
            return removed >= p ? removed + n : removed;
        };
    }

    public static bool IsValidMoveTarget(int s, int n, int t) => t <= s || t >= s + n;

    // ───────────────────────── グループ制御範囲の補正 ─────────────────────────

    /// <summary>
    /// フォルダ末尾の直後 (p == End+1) にフォルダの一員として追加したとき、
    /// そのフォルダをちょうど末尾まで制御しているグループ制御も範囲を伸ばすべきか。
    /// </summary>
    static bool ExtendsAtFolderEnd(IEnumerable<FolderNode> chain, int g, int range, int p) =>
        p == g + range + 1 && chain.Any(f => f.End == g + range && g >= f.Start - 1);

    /// <param name="wasControlled">挿入するレイヤーが元々このグループ制御の範囲内にあった (移動の場合)。</param>
    static int AdjustRangeForInsert(int g, int range, int p, int n, IReadOnlyList<FolderNode> chain, bool wasControlled = false)
    {
        if (g >= p)
            return range; // グループ制御ごと下にずれるだけ
        if (p <= g + range)
            return range + n;
        if (p == g + range + 1 && (wasControlled || ExtendsAtFolderEnd(chain, g, range, p)))
            return range + n;
        return range;
    }

    static int AdjustRangeForDelete(int g, int range, int p, int n)
    {
        var q = p + n - 1;
        var overlap = Math.Max(0, Math.Min(q, g + range) - Math.Max(p, g + 1) + 1);
        return range - overlap;
    }

    // ───────────────────────── プラン ─────────────────────────

    /// <summary>p の位置に n 枚の新しいレイヤーを挿入する (into = 所属させるフォルダ)。</summary>
    public static LayerPlan PlanInsert(FolderDocument doc, int p, int n, Guid? into, IReadOnlyList<GroupSpan> groups)
    {
        var next = doc.Clone();
        var chain = FolderTree.SelfAndAncestors(next.Folders, into).Select(f => f.Clone()).ToList();
        ApplyInsertToFolders(next.Folders, p, n, into);
        NormalizeFolderHeads(next.Folders);
        var map = InsertMap(p, n);
        next.Suppressed = RemapKeys(next.Suppressed, map);
        var ranges = groups.Select(g => Math.Max(1, AdjustRangeForInsert(g.Layer, g.Range, p, n, chain))).ToList();
        return new LayerPlan { Doc = next, Map = map, GroupRanges = ranges };
    }

    /// <summary>[p, p+n-1] を削除する。削除されるレイヤー上のグループ制御は範囲を変えない (アイテムごと消える)。</summary>
    public static LayerPlan PlanDelete(FolderDocument doc, int p, int n, IReadOnlyList<GroupSpan> groups)
    {
        var next = doc.Clone();
        ApplyDeleteToFolders(next.Folders, p, n);
        NormalizeFolderHeads(next.Folders);
        var map = DeleteMap(p, n);
        next.Suppressed = RemapKeys(next.Suppressed, map);
        var ranges = groups
            .Select(g => map(g.Layer) < 0 ? g.Range : Math.Max(1, AdjustRangeForDelete(g.Layer, g.Range, p, n)))
            .ToList();
        return new LayerPlan { Doc = next, Map = map, GroupRanges = ranges };
    }

    /// <summary>
    /// ブロック [s, s+n-1] (連続したレイヤー、または1つのフォルダ全体) を t の直前へ移動し、into フォルダの一員にする。
    /// movingFolders に指定したフォルダとその子孫フォルダが一緒に移動する (空 = レイヤーだけの移動)。
    /// ブロック内のグループ制御は相対位置を保ったまま一緒に移動する。
    /// ブロック外のグループ制御は「ブロックを抜いて→挿入」として範囲を補正する。
    /// </summary>
    public static LayerPlan PlanMove(FolderDocument doc, int s, int n, int t, Guid? into, IReadOnlyCollection<Guid> movingFolders, IReadOnlyList<GroupSpan> groups)
    {
        if (!IsValidMoveTarget(s, n, t))
            throw new ArgumentException("移動先がブロックの内側です。", nameof(t));

        var next = doc.Clone();
        var blockEnd = s + n - 1;
        var moving = movingFolders.SelectMany(id => FolderTree.SelfAndDescendants(next.Folders, id)).Distinct().ToList();
        if (moving.Any(f => f.Start < s || f.End > blockEnd))
            throw new ArgumentException("移動するフォルダがブロックに収まっていません。", nameof(movingFolders));
        if (into is { } id && moving.Any(f => f.Id == id))
            throw new ArgumentException("フォルダを自分自身の中へは移動できません。", nameof(into));
        next.Folders.RemoveAll(moving.Contains);

        // 1) ブロックを抜く (空になったフォルダも into の候補になり得るので、ここではまだ消さない)
        ApplyDeleteToFolders(next.Folders, s, n);
        var p = InsertionPointAfterRemoval(s, n, t);
        var chain = FolderTree.SelfAndAncestors(next.Folders, into).Select(f => f.Clone()).ToList();

        // 2) 挿入
        ApplyInsertToFolders(next.Folders, p, n, into);
        PruneEmptyFolders(next.Folders);
        foreach (var f in moving)
        {
            f.Start = p + (f.Start - s);
            f.End = p + (f.End - s);
            next.Folders.Add(f);
        }
        NormalizeFolderHeads(next.Folders);

        var map = MoveMap(s, n, t);
        next.Suppressed = RemapKeys(next.Suppressed, map);

        var ranges = groups.Select(g =>
        {
            if (s <= g.Layer && g.Layer <= blockEnd)
                return g.Range;
            var wasControlled = g.Controls(s);
            var r = AdjustRangeForDelete(g.Layer, g.Range, s, n);
            var gAfterRemoval = g.Layer > blockEnd ? g.Layer - n : g.Layer;
            r = AdjustRangeForInsert(gAfterRemoval, r, p, n, chain, wasControlled);
            return Math.Max(1, r);
        }).ToList();

        return new LayerPlan { Doc = next, Map = map, GroupRanges = ranges };
    }

    public static Dictionary<int, bool> RemapKeys(Dictionary<int, bool> source, Func<int, int> map)
    {
        var result = new Dictionary<int, bool>();
        foreach (var (layer, visible) in source)
        {
            var mapped = map(layer);
            if (mapped >= 0)
                result[mapped] = visible;
        }
        return result;
    }

    // ───────────────────────── YMM4 本体の操作への追従 ─────────────────────────

    /// <summary>
    /// YMM4 本体でフォルダ内にレイヤーが挿入/削除されたとき (YMM4 はグループ制御の範囲を直さない)、
    /// 範囲を補正すべきグループ制御の新しい範囲を返す。groups は変更後の位置。変更不要なら null。
    /// </summary>
    public static int?[] FixGroupsAfterExternalChange(IReadOnlyList<FolderNode> foldersBefore, LayerChange change, IReadOnlyList<GroupSpan> groups)
    {
        var result = new int?[groups.Count];
        var p = change.Position;
        var n = change.Count;
        if (change.Kind == LayerChangeKind.Insert)
        {
            if (!foldersBefore.Any(f => f.Start < p && p <= f.End))
                return result;
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (p <= g.Layer && g.Layer < p + n)
                    continue; // 挿入されたレイヤー上 (無いはずだが念のため)
                var before = g.Layer < p ? g.Layer : g.Layer - n;
                if (before < p && p <= before + g.Range)
                    result[i] = g.Range + n;
            }
        }
        else
        {
            var q = p + n - 1;
            if (!foldersBefore.Any(f => f.Start <= p && q <= f.End))
                return result;
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                var before = g.Layer < p ? g.Layer : g.Layer + n;
                var range = AdjustRangeForDelete(before, g.Range, p, n);
                if (range != g.Range)
                    result[i] = Math.Max(1, range);
            }
        }
        return result;
    }

    // ───────────────────────── 診断 ─────────────────────────

    public enum GroupIssueKind
    {
        /// <summary>フォルダ内のグループ制御が、フォルダの外まで効いている。</summary>
        LeaksOutOfFolder,
        /// <summary>フォルダより上のグループ制御が、フォルダの途中までしか効いていない。</summary>
        CoversFolderPartially,
    }

    public readonly record struct GroupIssue(int GroupIndex, GroupIssueKind Kind, int SuggestedRange);

    /// <summary>フォルダ境界とグループ制御範囲の食い違いを調べる。</summary>
    public static List<GroupIssue> FindGroupIssues(FolderNode folder, IReadOnlyList<GroupSpan> groups)
    {
        var issues = new List<GroupIssue>();
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (folder.Contains(g.Layer))
            {
                if (g.LastControlled > folder.End && g.Layer < folder.End)
                    issues.Add(new GroupIssue(i, GroupIssueKind.LeaksOutOfFolder, folder.End - g.Layer));
            }
            else if (g.Layer < folder.Start)
            {
                var last = g.LastControlled;
                if (last >= folder.Start && last < folder.End)
                    issues.Add(new GroupIssue(i, GroupIssueKind.CoversFolderPartially, folder.End - g.Layer));
            }
        }
        return issues;
    }
}
