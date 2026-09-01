using ReactiveUI;

namespace HyperLauncher.ViewModels;

/// <summary>
/// 应用级 ViewModel 的共同基类；激活器将订阅生命周期与视图附着状态绑定，避免后台流持有离开的页面。
/// </summary>
public abstract class ViewModelBase : ReactiveObject, IActivatableViewModel
{
    public ViewModelActivator Activator { get; } = new();
}
