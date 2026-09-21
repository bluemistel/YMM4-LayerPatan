using System.Reflection;
using System.Windows;
using YukkuriMovieMaker.Project;

namespace LayerPatan.Integration;

/// <summary>YMM4 内部の TimelineViewModel (非公開) へのアクセス。</summary>
internal static class TimelineViewModelAccess
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static object? Active()
    {
        try
        {
            var main = Application.Current?.MainWindow?.DataContext;
            return main?.GetType().GetProperty("ActiveTimelineViewModel", Flags)?.GetValue(main);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static Timeline? TimelineOf(object? timelineViewModel) =>
        timelineViewModel?.GetType().GetField("timeline", Flags)?.GetValue(timelineViewModel) as Timeline;

    static object? ViewportProperty(object? timelineViewModel) =>
        timelineViewModel?.GetType().GetProperty("Viewport", Flags)?.GetValue(timelineViewModel);

    public static Rect? GetViewport(object? timelineViewModel) =>
        ViewportProperty(timelineViewModel) is { } property && property.GetType().GetProperty("Value")?.GetValue(property) is Rect rect ? rect : null;

    public static void SetViewport(object? timelineViewModel, Rect rect)
    {
        if (ViewportProperty(timelineViewModel) is { } property)
            property.GetType().GetProperty("Value")?.SetValue(property, rect);
    }
}
