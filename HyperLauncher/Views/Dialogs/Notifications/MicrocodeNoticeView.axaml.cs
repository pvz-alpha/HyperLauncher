using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace HyperLauncher.Views.Dialogs.Notifications;

public partial class MicrocodeNoticeView : UserControl
{
    public MicrocodeNoticeView() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
