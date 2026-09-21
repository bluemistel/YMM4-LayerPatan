namespace LayerPatan.Core;

/// <summary>
/// フォルダ = 連続したレイヤー区間 [Start, End]。
/// YMM4 側のデータ (アイテム・レイヤー) には一切書き込まず、プラグイン側だけで保持する。
/// 入れ子は「区間の包含関係」で表現する (部分的な重なりは作らない)。
/// </summary>
public sealed class FolderNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "フォルダ";
    public int Start { get; set; }
    /// <summary>含む最後のレイヤー。End &lt; Start は一時的な「空フォルダ」を表す。</summary>
    public int End { get; set; }
    /// <summary>折り畳み状態。表示だけの状態で、レンダリングには影響しない。</summary>
    public bool IsExpanded { get; set; } = true;
    /// <summary>フォルダの目のアイコン。true の間、区間内のレイヤーをプラグインが非表示にしている。</summary>
    public bool IsHidden { get; set; }
    public string? Color { get; set; }

    public int Count => End - Start + 1;
    public bool IsEmpty => End < Start;
    public bool Contains(int layer) => Start <= layer && layer <= End;
    public bool Contains(FolderNode other) => Start <= other.Start && other.End <= End;

    public FolderNode Clone() => (FolderNode)MemberwiseClone();

    public override string ToString() => $"{Name}[{Start}..{End}]";
}

/// <summary>1タイムライン(シーン)分のフォルダ情報。</summary>
public sealed class FolderDocument
{
    public Guid TimelineId { get; set; }
    public List<FolderNode> Folders { get; set; } = [];
    /// <summary>
    /// フォルダ非表示によってプラグインが隠したレイヤー → 隠す前のレイヤー可視状態。
    /// フォルダを再表示するときにこの値へ戻す。
    /// </summary>
    public Dictionary<int, bool> Suppressed { get; set; } = [];
    public DateTime UpdatedAt { get; set; }

    public FolderDocument Clone() => new()
    {
        TimelineId = TimelineId,
        Folders = Folders.Select(f => f.Clone()).ToList(),
        Suppressed = new Dictionary<int, bool>(Suppressed),
        UpdatedAt = UpdatedAt,
    };

    public FolderNode? Find(Guid id) => Folders.FirstOrDefault(f => f.Id == id);
}

/// <summary>グループ制御アイテムの影響範囲。(Layer, Layer + Range] のレイヤーを制御する。</summary>
public readonly record struct GroupSpan(int Layer, int Range)
{
    public int LastControlled => Layer + Range;
    public bool Controls(int layer) => Layer < layer && layer <= Layer + Range;
}
