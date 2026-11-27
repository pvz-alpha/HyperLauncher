using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Controls.Games;

/// <summary>
/// 主下载和预下载共用的只读悬停进度浮窗；不接收输入，避免覆盖操作按钮的点击区域。
/// </summary>
public partial class DownloadProgressCard : UserControl
{
    public DownloadProgressCard() => AvaloniaXamlLoader.Load(this);
}
