using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace LayerPatan.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string name = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public enum DropZone { None, Before, Into, After }

/// <summary>一覧の1行 (フォルダまたはレイヤー)。</summary>
public abstract class RowViewModel : ObservableObject
{
    bool isSelected;
    int depth;
    DropZone dropZone;

    public abstract string Key { get; }
    /// <summary>この行が表すレイヤー区間。</summary>
    public abstract int First { get; }
    public abstract int Last { get; }
    public Guid? ParentFolderId { get; set; }

    public int Depth
    {
        get => depth;
        set
        {
            if (Set(ref depth, value))
                OnPropertyChanged(nameof(Indent));
        }
    }

    public Thickness Indent => new(Depth * 14, 0, 0, 0);

    public bool IsSelected { get => isSelected; set => Set(ref isSelected, value); }

    public DropZone DropZone { get => dropZone; set => Set(ref dropZone, value); }
}

/// <summary>グループ制御の範囲を示す縦線 1 本分。</summary>
public sealed record GroupLane(string Glyph, Brush Brush, string ToolTip);

public sealed class LayerRowViewModel(int layer) : RowViewModel
{
    string label = "";
    string? customLabel;
    Brush? colorBrush;
    bool isVisible = true;
    bool isSuppressed;
    bool ownVisible = true;
    int itemCount;
    string currentItem = "";
    IReadOnlyList<GroupLane> lanes = [];
    string groupInfo = "";

    public int Layer { get; } = layer;
    public override string Key => $"L{Layer}";
    public override int First => Layer;
    public override int Last => Layer;

    public string Label { get => label; set => Set(ref label, value); }
    /// <summary>ユーザーが付けた名前 (未設定なら null)。</summary>
    public string? CustomLabel { get => customLabel; set => Set(ref customLabel, value); }
    public Brush? ColorBrush { get => colorBrush; set => Set(ref colorBrush, value); }
    /// <summary>YMM4 上で実際に描画されているか。</summary>
    public bool IsVisible { get => isVisible; set => Set(ref isVisible, value); }
    /// <summary>フォルダの非表示によって隠されているか。</summary>
    public bool IsSuppressed { get => isSuppressed; set => Set(ref isSuppressed, value); }
    /// <summary>レイヤー自身の目の状態 (フォルダで隠れている間は、フォルダを表示に戻したときの状態)。</summary>
    public bool OwnVisible { get => ownVisible; set => Set(ref ownVisible, value); }
    public int ItemCount
    {
        get => itemCount;
        set
        {
            if (Set(ref itemCount, value))
                OnPropertyChanged(nameof(IsEmpty));
        }
    }
    public bool IsEmpty => ItemCount == 0;
    /// <summary>再生位置にあるアイテム。</summary>
    public string CurrentItem { get => currentItem; set => Set(ref currentItem, value); }
    public IReadOnlyList<GroupLane> Lanes { get => lanes; set => Set(ref lanes, value); }
    public string GroupInfo { get => groupInfo; set => Set(ref groupInfo, value); }
}

public sealed class FolderRowViewModel(Guid id) : RowViewModel
{
    string name = "";
    bool isExpanded = true;
    bool isHidden;
    bool isEditing;
    Brush? colorBrush;
    int first;
    int last;
    int itemCount;
    string summary = "";
    string warning = "";

    public Guid Id { get; } = id;
    public override string Key => $"F{Id}";
    public override int First => first;
    public override int Last => last;

    public void SetRange(int start, int end)
    {
        if (Set(ref first, start, nameof(First)) | Set(ref last, end, nameof(Last)))
            OnPropertyChanged(nameof(RangeText));
    }

    public string RangeText => First == Last ? $"L{First:D2}" : $"L{First:D2}–{Last:D2}";

    public string Name { get => name; set => Set(ref name, value); }
    public bool IsExpanded { get => isExpanded; set => Set(ref isExpanded, value); }
    public bool IsHidden { get => isHidden; set => Set(ref isHidden, value); }
    public bool IsEditing { get => isEditing; set => Set(ref isEditing, value); }
    public Brush? ColorBrush { get => colorBrush; set => Set(ref colorBrush, value); }
    public int ItemCount { get => itemCount; set => Set(ref itemCount, value); }
    /// <summary>折り畳み中に中身を要約する文字列 (再生位置で表示中のアイテムなど)。</summary>
    public string Summary { get => summary; set => Set(ref summary, value); }
    public string Warning
    {
        get => warning;
        set
        {
            if (Set(ref warning, value))
                OnPropertyChanged(nameof(HasWarning));
        }
    }
    public bool HasWarning => !string.IsNullOrEmpty(Warning);
}
