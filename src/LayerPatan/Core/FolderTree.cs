namespace LayerPatan.Core;

/// <summary>区間の包含関係からフォルダの木構造を求める。</summary>
public static class FolderTree
{
    /// <summary>親→子の順 (Start 昇順、同じ Start なら大きい区間が先) に並べる。</summary>
    public static List<FolderNode> Ordered(IReadOnlyList<FolderNode> folders) =>
        folders
            .Select((f, i) => (f, i))
            .OrderBy(x => x.f.Start)
            .ThenByDescending(x => x.f.End)
            .ThenBy(x => x.i)
            .Select(x => x.f)
            .ToList();

    /// <summary>各フォルダの親 (null = 最上位) を返す。</summary>
    public static Dictionary<Guid, FolderNode?> Parents(IReadOnlyList<FolderNode> folders)
    {
        var result = new Dictionary<Guid, FolderNode?>();
        var stack = new Stack<FolderNode>();
        foreach (var f in Ordered(folders))
        {
            while (stack.Count > 0 && !stack.Peek().Contains(f))
                stack.Pop();
            result[f.Id] = stack.Count > 0 ? stack.Peek() : null;
            stack.Push(f);
        }
        return result;
    }

    /// <summary>folder 自身とその祖先 (内側→外側)。</summary>
    public static List<FolderNode> SelfAndAncestors(IReadOnlyList<FolderNode> folders, Guid? folderId)
    {
        var list = new List<FolderNode>();
        if (folderId is null)
            return list;
        var parents = Parents(folders);
        var current = folders.FirstOrDefault(f => f.Id == folderId);
        while (current is not null)
        {
            list.Add(current);
            current = parents.GetValueOrDefault(current.Id);
        }
        return list;
    }

    /// <summary>folder 自身とその子孫。</summary>
    public static List<FolderNode> SelfAndDescendants(IReadOnlyList<FolderNode> folders, Guid folderId)
    {
        var parents = Parents(folders);
        var result = new List<FolderNode>();
        foreach (var f in folders)
        {
            for (var current = f; current is not null; current = parents.GetValueOrDefault(current.Id))
            {
                if (current.Id == folderId)
                {
                    result.Add(f);
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>レイヤーを直接含む一番内側のフォルダ。</summary>
    public static FolderNode? InnermostContaining(IReadOnlyList<FolderNode> folders, int layer) =>
        Ordered(folders).LastOrDefault(f => f.Contains(layer));

    /// <summary>区間 [start, end] に完全に含まれるフォルダ。</summary>
    public static List<FolderNode> Within(IReadOnlyList<FolderNode> folders, int start, int end) =>
        folders.Where(f => start <= f.Start && f.End <= end).ToList();

    /// <summary>
    /// 既存フォルダと部分的に重ならず (入れ子として成立し)、どのフォルダとも先頭レイヤーが重ならないか。
    /// フォルダの先頭レイヤーは「フォルダの行」になるので、同じレイヤーから始まるフォルダは作れない。
    /// </summary>
    public static bool CanCreate(IReadOnlyList<FolderNode> folders, int start, int end)
    {
        if (end < start || start < 0)
            return false;
        foreach (var f in folders)
        {
            var overlaps = f.Start <= end && start <= f.End;
            if (!overlaps)
                continue;
            var nested = (f.Start <= start && end <= f.End) || (start <= f.Start && f.End <= end);
            if (!nested || f.Start == start)
                return false;
        }
        return true;
    }

    /// <summary>
    /// サブフォルダの範囲の先頭が、それを含むフォルダの先頭レイヤーと重なるときは一段下から始める。
    /// 例: フォルダ A = L02..L06 の中で L02..L04 を選んだ → L03..L04。作れない場合は null。
    /// </summary>
    public static (int Start, int End)? AdjustForFolderHeads(IReadOnlyList<FolderNode> folders, int start, int end)
    {
        for (var guard = 0; guard < 1000; guard++)
        {
            var head = folders.FirstOrDefault(f => f.Start == start && end <= f.End);
            if (head is null)
                return CanCreate(folders, start, end) ? (start, end) : null;
            start++;
            end = Math.Max(end, start);
            if (start > head.End)
                return null;
        }
        return null;
    }

    public static bool IsLayerInHiddenFolder(IReadOnlyList<FolderNode> folders, int layer) =>
        folders.Any(f => f.IsHidden && f.Contains(layer));

    /// <summary>折り畳まれた祖先があればそのレイヤーは一覧に出ない。</summary>
    public static bool IsLayerCollapsed(IReadOnlyList<FolderNode> folders, int layer) =>
        folders.Any(f => !f.IsExpanded && f.Contains(layer));
}
