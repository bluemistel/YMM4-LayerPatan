namespace LayerPatan.Core;

/// <summary>
/// タイムライン上の「レイヤー番号 ⇔ 表示行」の対応。
/// 畳まれたフォルダ [s, e] は先頭レイヤー s の1行だけを表示し、s+1..e は高さ 0 (行を詰める)。
/// レイヤー番号そのものは変えないので、描画順・グループ制御の範囲は一切変わらない。
/// </summary>
public sealed class LayerLayout
{
    public static readonly LayerLayout Identity = new([]);

    /// <summary>重ならないように統合した、畳まれている区間 (Start 昇順)。</summary>
    readonly (int Start, int End)[] collapsed;

    LayerLayout((int Start, int End)[] collapsed)
    {
        this.collapsed = collapsed;
        HiddenCount = collapsed.Sum(r => r.End - r.Start);
    }

    public bool IsIdentity => collapsed.Length == 0;

    /// <summary>行が詰められて見えなくなっているレイヤーの数。</summary>
    public int HiddenCount { get; }

    public IReadOnlyList<(int Start, int End)> CollapsedRanges => collapsed;

    public static LayerLayout From(IEnumerable<FolderNode> folders)
    {
        var ranges = folders
            .Where(f => !f.IsExpanded && f.End > f.Start)
            .Select(f => (f.Start, f.End))
            .OrderBy(r => r.Start)
            .ThenByDescending(r => r.End)
            .ToList();
        var merged = new List<(int Start, int End)>();
        foreach (var r in ranges)
        {
            // 外側の畳まれたフォルダに含まれる区間は外側に吸収される
            if (merged.Count > 0 && r.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, r.End));
                continue;
            }
            merged.Add(r);
        }
        return merged.Count == 0 ? Identity : new LayerLayout([.. merged]);
    }

    /// <summary>畳まれたフォルダの2枚目以降 (行が詰められているレイヤー)。</summary>
    public bool IsHidden(int layer)
    {
        foreach (var (start, end) in collapsed)
        {
            if (layer <= start)
                return false;
            if (layer <= end)
                return true;
        }
        return false;
    }

    /// <summary>畳まれたフォルダの先頭 (フォルダ全体を代表する1行) か。</summary>
    public bool IsCollapsedHead(int layer) => collapsed.Any(r => r.Start == layer);

    /// <summary>レイヤーが表示される行。詰められたレイヤーはフォルダ先頭の行を返す。</summary>
    public int RowOf(int layer)
    {
        var hidden = 0;
        foreach (var (start, end) in collapsed)
        {
            if (layer <= start)
                break;
            if (layer <= end)
                return start - hidden;
            hidden += end - start;
        }
        return layer - hidden;
    }

    /// <summary>行に表示されているレイヤー (RowOf の逆)。</summary>
    public int LayerAtRow(int row)
    {
        var layer = row;
        foreach (var (start, end) in collapsed)
        {
            if (layer <= start)
                break;
            layer += end - start;
        }
        return layer;
    }

    public double LayerToY(int layer, double layerHeight) => RowOf(layer) * layerHeight;

    public double HeightOf(int layer, double layerHeight) => IsHidden(layer) ? 0 : layerHeight;

    /// <summary>YMM4 本体と同じく (int)(y / 高さ) で行を求める (負の y も同じ丸め)。</summary>
    public int YToLayer(double y, double layerHeight) =>
        layerHeight <= 0 ? 0 : LayerAtRow((int)(y / layerHeight));

    /// <summary>
    /// 行の上から y の位置に、レイヤー fromLayer の行から dy 動かしたときのレイヤー差。
    /// アイテムのドラッグ移動で、畳まれたフォルダを1行として跨げるようにする。
    /// </summary>
    public int LayerDelta(int fromLayer, double yInRow, double dy, double layerHeight)
    {
        var y = LayerToY(fromLayer, layerHeight) + yInRow + dy;
        return YToLayer(y, layerHeight) - fromLayer;
    }
}
