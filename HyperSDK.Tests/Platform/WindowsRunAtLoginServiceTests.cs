using HyperSDK.Platform;
using Xunit;

namespace HyperSDK.Tests.Platform;

public sealed class WindowsRunAtLoginServiceTests
{
    private const string ExecutablePath = @"C:\Program Files\HyperLauncher\HyperLauncher.exe";
    private const string ExpectedCommand = "\"C:\\Program Files\\HyperLauncher\\HyperLauncher.exe\"";

    [Fact]
    public void ConstructionDoesNotCreateRegistration()
    {
        var store = new RegistrationStoreProbe();

        _ = new WindowsRunAtLoginService(ExecutablePath, store);

        Assert.Equal(0, store.WriteCount);
        Assert.Equal(0, store.DeleteCount);
        Assert.Null(store.Value);
    }

    [Theory]
    [InlineData(ExpectedCommand, true)]
    [InlineData("\"c:\\program files\\hyperlauncher\\hyperlauncher.exe\"", true)]
    [InlineData(@"C:\Program Files\HyperLauncher\HyperLauncher.exe", false)]
    [InlineData("\"C:\\Elsewhere\\HyperLauncher.exe\"", false)]
    [InlineData(ExpectedCommand + " --background", false)]
    [InlineData(null, false)]
    public void IsEnabledReflectsMatchingRegistryCommand(string? registered, bool expected)
    {
        var store = new RegistrationStoreProbe { Value = registered };
        var service = new WindowsRunAtLoginService(ExecutablePath, store);

        Assert.Equal(expected, service.IsEnabled);
    }

    [Fact]
    public void EnableWritesQuotedCurrentExecutableAndVerifiesIt()
    {
        var store = new RegistrationStoreProbe();
        var service = new WindowsRunAtLoginService(ExecutablePath, store);

        service.SetEnabled(true);

        Assert.Equal(WindowsRunAtLoginService.RegistrationName, store.LastValueName);
        Assert.Equal(ExpectedCommand, store.Value);
        Assert.Equal(1, store.WriteCount);
        Assert.True(service.IsEnabled);
    }

    [Fact]
    public void DisableDeletesRegistrationAndVerifiesIt()
    {
        var store = new RegistrationStoreProbe { Value = ExpectedCommand };
        var service = new WindowsRunAtLoginService(ExecutablePath, store);

        service.SetEnabled(false);

        Assert.Equal(WindowsRunAtLoginService.RegistrationName, store.LastValueName);
        Assert.Equal(1, store.DeleteCount);
        Assert.Null(store.Value);
        Assert.False(service.IsEnabled);
    }

    [Fact]
    public void RegistryFailuresArePropagated()
    {
        var expected = new UnauthorizedAccessException("denied");
        var store = new RegistrationStoreProbe { Failure = expected };
        var service = new WindowsRunAtLoginService(ExecutablePath, store);

        Assert.Same(expected, Assert.Throws<UnauthorizedAccessException>(() => service.SetEnabled(true)));
        Assert.Same(expected, Assert.Throws<UnauthorizedAccessException>(() => service.IsEnabled));
    }

    [Fact]
    public void FailedWriteVerificationIsReported()
    {
        var store = new RegistrationStoreProbe { IgnoreWrites = true };
        var service = new WindowsRunAtLoginService(ExecutablePath, store);

        Assert.Throws<IOException>(() => service.SetEnabled(true));
        Assert.False(service.IsEnabled);
        Assert.Equal(1, store.DeleteCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerificationReadFailureRestoresPreviousRegistration(bool enable)
    {
        var previous = enable ? "\"C:\\Elsewhere\\HyperLauncher.exe\"" : ExpectedCommand;
        var store = new RegistrationStoreProbe
        {
            Value = previous,
            VerificationReadFailure = new IOException("verification failed"),
        };
        var service = new WindowsRunAtLoginService(ExecutablePath, store);

        Assert.Throws<IOException>(() => service.SetEnabled(enable));

        Assert.Equal(previous, store.Value);
        Assert.Equal(enable ? 2 : 1, store.WriteCount);
        Assert.Equal(enable ? 0 : 1, store.DeleteCount);
    }

    private sealed class RegistrationStoreProbe : IRunAtLoginRegistrationStore
    {
        public string? Value { get; set; }

        public Exception? Failure { get; init; }

        public bool IgnoreWrites { get; init; }

        public Exception? VerificationReadFailure { get; init; }

        public int WriteCount { get; private set; }

        public int DeleteCount { get; private set; }

        public string? LastValueName { get; private set; }

        public string? Read(string valueName)
        {
            ThrowIfConfigured();
            LastValueName = valueName;

            if (!_verificationReadFailed
                && VerificationReadFailure is not null
                && WriteCount + DeleteCount > 0)
            {
                _verificationReadFailed = true;
                throw VerificationReadFailure;
            }

            return Value;
        }

        public void Write(string valueName, string commandLine)
        {
            ThrowIfConfigured();
            LastValueName = valueName;
            WriteCount++;
            if (!IgnoreWrites) Value = commandLine;
        }

        public void Delete(string valueName)
        {
            ThrowIfConfigured();
            LastValueName = valueName;
            DeleteCount++;
            Value = null;
        }

        private void ThrowIfConfigured()
        {
            if (Failure is not null) throw Failure;
        }

        private bool _verificationReadFailed;
    }
}
