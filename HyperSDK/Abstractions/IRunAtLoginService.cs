namespace HyperSDK.Abstractions;

public interface IRunAtLoginService
{
    bool IsEnabled { get; }

    void SetEnabled(bool enabled);
}
