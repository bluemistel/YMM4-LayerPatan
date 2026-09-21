using System.IO;
using System.Text.Json;
using LayerPatan.Core;
using YukkuriMovieMaker.Commons;

namespace LayerPatan.Services;

/// <summary>
/// フォルダ情報の予備の保存先 (YMM4 の設定フォルダ、タイムラインIDごとの JSON) と JSON 変換。
/// 通常はプロジェクトファイルの中に保存する (ProjectPersistence)。そちらが組み込めなかったときだけ使う。
/// </summary>
internal static class FolderStore
{
    /// <summary>プロジェクトファイルへの保存 (ProjectPersistence) が使えないときだけ有効な予備の保存先。</summary>
    public static bool Enabled { get; set; } = true;

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    static string Directory => Path.Combine(AppDirectories.SettingDirectory, "LayerPatan");

    static string PathOf(Guid timelineId) => Path.Combine(Directory, $"{timelineId}.json");

    public static FolderDocument Load(Guid timelineId)
    {
        if (!Enabled)
            return new FolderDocument { TimelineId = timelineId };
        try
        {
            var path = PathOf(timelineId);
            if (File.Exists(path))
            {
                var doc = JsonSerializer.Deserialize<FolderDocument>(File.ReadAllText(path), Options);
                if (doc is not null)
                {
                    doc.TimelineId = timelineId;
                    return doc;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"フォルダ情報の読み込みに失敗: {ex}");
        }
        return new FolderDocument { TimelineId = timelineId };
    }

    public static void Save(FolderDocument doc)
    {
        LayerPatanService.NotifyDocumentsChanged();
        if (!Enabled)
            return;
        try
        {
            var path = PathOf(doc.TimelineId);
            if (doc.Folders.Count == 0 && doc.Suppressed.Count == 0)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(path, Serialize(doc));
        }
        catch (Exception ex)
        {
            Log.Write($"フォルダ情報の保存に失敗: {ex}");
        }
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception ex)
        {
            Log.Write($"フォルダ情報の読み込みに失敗: {ex}");
            return default;
        }
    }
}

/// <summary>YMM4 の log フォルダの LayerPatan.log に書く (不具合報告用)。</summary>
internal static class Log
{
    static readonly object Gate = new();

    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy/MM/dd HH:mm:ss.ff}] {message}";
        System.Diagnostics.Debug.WriteLine("[LayerPatan] " + line);
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(AppDirectories.LogDirectory);
                File.AppendAllText(Path.Combine(AppDirectories.LogDirectory, "LayerPatan.log"), line + Environment.NewLine);
            }
        }
        catch (Exception)
        {
            // ログが書けなくても動作は続ける
        }
    }
}
