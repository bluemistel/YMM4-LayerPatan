using System.Reflection;
using System.Windows;
using HarmonyLib;
using LayerPatan.Core;
using LayerPatan.Services;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Project;

namespace LayerPatan.Integration;

/// <summary>
/// フォルダ情報をプロジェクトファイル (.ymmp) の中に保存する。
/// YMM4 は保存・自動バックアップのたびに Project を作って JSON にするので、その ToolStates に1項目足す。
/// 開くときは同じ項目から読み戻す。これで「保存したプロジェクト」と「フォルダ」が常に一致する
/// (保存せずに閉じればフォルダの変更も破棄される。バックアップからの復元でも戻る)。
/// </summary>
internal static class ProjectPersistence
{
    public const string Key = "LayerPatan.Folders";
    const string HarmonyId = "jp.layerpatan.project";

    static volatile string latestSnapshot = "{}";

    public static bool IsInstalled { get; private set; }

    public static void Install()
    {
        if (IsInstalled)
            return;
        var harmony = new Harmony(HarmonyId);
        try
        {
            var ctor = typeof(Project).GetConstructor([typeof(int), typeof(Scenes), typeof(string), typeof(string), typeof(Dictionary<string, SerializableToolState>)])
                ?? throw new MissingMethodException("Project(int, Scenes, string, string, Dictionary)");
            harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(ProjectPersistence).GetMethod(nameof(ProjectCtorPostfix), BindingFlags.Static | BindingFlags.NonPublic)));

            var mainModel = typeof(Timeline).Assembly.GetType("YukkuriMovieMaker.Project.MainModel") ?? throw new MissingMemberException("MainModel");
            var open = mainModel.GetMethod("OpenProjectAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingMethodException("OpenProjectAsync");
            harmony.Patch(open, prefix: new HarmonyMethod(typeof(ProjectPersistence).GetMethod(nameof(OpenProjectPrefix), BindingFlags.Static | BindingFlags.NonPublic)));

            IsInstalled = true;
            FolderStore.Enabled = false;
            LayerPatanService.DocumentsChanged += (_, _) => latestSnapshot = Serialize();
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll(HarmonyId);
            Log.Write($"プロジェクトへの保存を組み込めませんでした。設定フォルダへの保存に切り替えます: {ex}");
        }
    }

    static string Serialize() => FolderStore.Serialize(LayerPatanService.Export());

    /// <summary>保存・バックアップ用の Project が作られたら、フォルダ情報を書き足す。</summary>
    static void ProjectCtorPostfix(Project __instance)
    {
        try
        {
            // バックアップは別スレッドで作られるので、UI スレッドで最後に作った内容を使う
            var json = Application.Current?.Dispatcher.CheckAccess() == true ? Serialize() : latestSnapshot;
            __instance.ToolStates ??= [];
            __instance.ToolStates[Key] = new SerializableToolState { Title = "LayerPatan", SavedState = json };
        }
        catch (Exception ex)
        {
            Log.Write($"フォルダ情報をプロジェクトに書き込めませんでした: {ex}");
        }
    }

    /// <summary>プロジェクトを開く直前に、その中のフォルダ情報を読み込む (無ければフォルダ無し)。</summary>
    static void OpenProjectPrefix(Project project)
    {
        try
        {
            Dictionary<Guid, FolderDocument>? docs = null;
            if (project.ToolStates?.TryGetValue(Key, out var state) == true && !string.IsNullOrEmpty(state.SavedState))
                docs = FolderStore.Deserialize<Dictionary<Guid, FolderDocument>>(state.SavedState);
            LayerPatanService.LoadFromProject(docs ?? []);
            Log.Write($"プロジェクトからフォルダ情報を読み込み ({docs?.Sum(d => d.Value.Folders.Count) ?? 0} 個)");
        }
        catch (Exception ex)
        {
            Log.Write($"フォルダ情報の読み込みに失敗: {ex}");
        }
    }
}
