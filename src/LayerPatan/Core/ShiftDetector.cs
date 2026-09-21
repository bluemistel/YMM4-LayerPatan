namespace LayerPatan.Core;

public enum LayerChangeKind { Insert, Delete }

/// <summary>レイヤー番号の構造変更。Position は変更を順に適用していったときの、その時点の番号。</summary>
public readonly record struct LayerChange(LayerChangeKind Kind, int Position, int Count);

/// <summary>
/// YMM4 本体で行われたレイヤー挿入/削除 (右クリックメニュー、Undo/Redo 含む) を、
/// 「どのアイテムがどのレイヤーにあったか」の前後比較から推定する。
///
/// 挿入/削除ではアイテムの並び順が保たれ、ある位置より下のアイテムがまとめて同じ量だけずれる。
/// 並び順が崩れる変化 (レイヤーの入れ替え・アイテムの個別移動) は構造変更とみなさない
/// (フォルダは位置で区間を持っているので、そのままでよい)。
/// </summary>
public static class ShiftDetector
{
    /// <param name="pairs">前後両方に存在するアイテムの (旧レイヤー, 新レイヤー)。</param>
    /// <param name="vanishedLayers">アイテムがあったのに全て消えた旧レイヤー (削除位置の手掛かり)。</param>
    /// <param name="insertedHints">新しく挿入されたと思われるレイヤー番号 (新番号。YMM4 は挿入時に空の LayerSetting を作る)。</param>
    /// <returns>構造変更の列。構造変更と解釈できないときは null。</returns>
    public static List<LayerChange>? Detect(
        IEnumerable<(int Old, int New)> pairs,
        IReadOnlySet<int>? vanishedLayers = null,
        IReadOnlySet<int>? insertedHints = null)
    {
        var deltaByOld = new SortedDictionary<int, int>();
        foreach (var (oldLayer, newLayer) in pairs)
        {
            var delta = newLayer - oldLayer;
            if (deltaByOld.TryGetValue(oldLayer, out var existing))
            {
                if (existing != delta)
                    return null; // 同じレイヤーのアイテムがばらばらに動いた = 個別移動
            }
            else
            {
                deltaByOld[oldLayer] = delta;
            }
        }

        var changes = new List<LayerChange>();
        int prevOld = -1, prevDelta = 0, prevNew = -1;
        foreach (var (oldLayer, delta) in deltaByOld)
        {
            var newLayer = oldLayer + delta;
            if (newLayer <= prevNew)
                return null; // 並び順が崩れた = 入れ替え

            if (delta > prevDelta)
            {
                var k = delta - prevDelta;
                // 挿入位置の候補 (新番号): [prevNew+1, oldLayer+prevDelta]。既定は旧 oldLayer の直前。
                var lo = prevNew + 1;
                var hi = oldLayer + prevDelta;
                var position = hi;
                if (insertedHints is not null)
                {
                    var hinted = insertedHints.Where(h => lo <= h && h <= hi).DefaultIfEmpty(-1).Min();
                    if (hinted >= 0)
                        position = hinted;
                }
                changes.Add(new LayerChange(LayerChangeKind.Insert, position, k));
            }
            else if (delta < prevDelta)
            {
                var k = prevDelta - delta;
                // 削除されたのは旧番号 (prevOld, oldLayer) の中の k 枚
                if (oldLayer - prevOld - 1 < k)
                    return null;
                var candidates = vanishedLayers?
                    .Where(v => prevOld < v && v < oldLayer)
                    .OrderBy(v => v)
                    .ToList() ?? [];
                var deleted = candidates.Count >= k
                    ? candidates.Skip(candidates.Count - k).ToList()
                    : Enumerable.Range(oldLayer - k, k).ToList();
                // 旧番号 → 現時点の番号へ (手前で prevDelta ずれている。削除は上から順に適用)
                var removedSoFar = 0;
                foreach (var d in deleted)
                {
                    changes.Add(new LayerChange(LayerChangeKind.Delete, d + prevDelta - removedSoFar, 1));
                    removedSoFar++;
                }
            }

            prevOld = oldLayer;
            prevDelta = delta;
            prevNew = newLayer;
        }

        return Merge(changes);
    }

    /// <summary>連続する同種の変更をまとめる。</summary>
    static List<LayerChange> Merge(List<LayerChange> changes)
    {
        var merged = new List<LayerChange>();
        foreach (var c in changes)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (last.Kind == c.Kind && c.Kind == LayerChangeKind.Delete && c.Position == last.Position)
                {
                    merged[^1] = last with { Count = last.Count + c.Count };
                    continue;
                }
            }
            merged.Add(c);
        }
        return merged;
    }
}
