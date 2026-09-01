namespace HyperSDK.Abstractions;

/// <summary>管理当前用户的启动器开机启动注册。</summary>
public interface IRunAtLoginService
{
    /// <summary>获取当前注册表项是否与启动器设置一致。</summary>
    bool IsEnabled { get; }

    /// <summary>启用或禁用当前用户的开机启动。</summary>
    void SetEnabled(bool enabled);
}
