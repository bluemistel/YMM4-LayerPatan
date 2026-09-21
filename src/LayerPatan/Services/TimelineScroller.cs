using System.Reflection;
using System.Windows;
using YukkuriMovieMaker.Project;

namespace LayerPatan.Services;

/// <summary>
/// YMM4 のタイムライン表示を指定レイヤーまでスクロールする。
/// 公開 API が無いため内部の TimelineViewModel をリフレクションで操作する (失敗しても何もしない)。
/// </summary>
internal static class TimelineScroller
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static bool TryScrollToLayer(Timeline timeline, int layer)
    {
        try
        {
            var mainViewModel = Application.Current?.MainWindow?.DataContext;
            var timelineViewModel = mainViewModel?.GetType().GetProperty("ActiveTimelineViewModel", Flags)?.GetValue(mainViewModel);
            if (timelineViewModel is null)
                return false;
            var owner = timelineViewModel.GetType().GetField("timeline", Flags)?.GetValue(timelineViewModel);
            if (owner is not null && !ReferenceEquals(owner, timeline))
                return false;
            var scroll = timelineViewModel.GetType().GetMethod("ScrollLayer", Flags, [typeof(int)]);
            if (scroll is null)
                return false;
            scroll.Invoke(timelineViewModel, [Math.Max(0, layer)]);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write($"タイムラインのスクロールに失敗: {ex.Message}");
            return false;
        }
    }
}
