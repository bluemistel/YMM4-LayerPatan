using LayerPatan.Integration;
using LayerPatan.ViewModels;
using LayerPatan.Views;
using YukkuriMovieMaker.Plugin;

namespace LayerPatan;

/// <summary>
/// YMM4 のタイムラインにドローツールのようなレイヤーフォルダを追加するプラグイン。
/// フォルダの作成・開閉はタイムラインのレイヤー名 (右クリック / フォルダの札) から行う。
/// 「ツール」メニューの「レイヤーフォルダ」は一覧表示用の補助パネル。
/// </summary>
[PluginDetails(AuthorName = "あおもや")]
public sealed class LayerPatanPlugin : IToolPlugin
{
    public LayerPatanPlugin()
    {
        // プラグインは起動時に生成されるので、ここでタイムラインへの組み込みを開始する
        TimelineHost.Start();
    }

    public string Name => "レイヤーフォルダ";

    public Type ViewModelType => typeof(LayerPanelViewModel);

    public Type ViewType => typeof(LayerPanelView);
}
