using HyperSDK.Abstractions;
using Microsoft.Win32;

namespace HyperSDK.Platform;

internal interface IRunAtLoginRegistrationStore
{
    string? Read(string valueName);

    void Write(string valueName, string commandLine);

    void Delete(string valueName);
}

public sealed class WindowsRunAtLoginService : IRunAtLoginService
{
    internal const string RegistrationName = "HyperLauncher";

    private readonly string _commandLine;
    private readonly IRunAtLoginRegistrationStore _store;
    private readonly ITelemetry? _telemetry;

    public WindowsRunAtLoginService(ITelemetry? telemetry = null)
        : this(ResolveCurrentExecutablePath(), new CurrentUserRunRegistrationStore(), telemetry)
    {
    }

    internal WindowsRunAtLoginService(
        string executablePath,
        IRunAtLoginRegistrationStore store,
        ITelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        _commandLine = BuildCommandLine(executablePath);
        _store = store;
        _telemetry = telemetry;
    }

    public bool IsEnabled => Execute(
        "Failed to read the run-at-login registration.",
        () => CommandMatches(_store.Read(RegistrationName)));

    public void SetEnabled(bool enabled)
    {
        Execute(
            enabled
                ? "Failed to enable run at login."
                : "Failed to disable run at login.",
            () =>
            {
                var previous = _store.Read(RegistrationName);
                if (enabled ? CommandMatches(previous) : previous is null)
                {
                    return;
                }

                try
                {
                    if (enabled) _store.Write(RegistrationName, _commandLine);
                    else _store.Delete(RegistrationName);

                    var registered = _store.Read(RegistrationName);
                    if (enabled ? !CommandMatches(registered) : registered is not null)
                    {
                        throw new IOException("The run-at-login registration could not be verified.");
                    }
                }
                catch (Exception operationError)
                {
                    try
                    {
                        Restore(previous);
                    }
                    catch (Exception rollbackError)
                    {
                        throw new AggregateException(
                            "The run-at-login registration failed and its previous value could not be restored.",
                            operationError,
                            rollbackError);
                    }

                    throw;
                }
            });
    }

    private void Restore(string? previous)
    {
        if (previous is null) _store.Delete(RegistrationName);
        else _store.Write(RegistrationName, previous);

        var restored = _store.Read(RegistrationName);
        if (!string.Equals(restored, previous, StringComparison.Ordinal))
        {
            throw new IOException("The previous run-at-login registration could not be restored.");
        }
    }

    private bool CommandMatches(string? registered) =>
        string.Equals(registered, _commandLine, StringComparison.OrdinalIgnoreCase);

    private T Execute<T>(string message, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            _telemetry?.Log(TelemetryLevel.Error, message, ex);
            throw;
        }
    }

    private void Execute(string message, Action action) =>
        Execute(
            message,
            () =>
            {
                action();
                return true;
            });

    private static string ResolveCurrentExecutablePath() =>
        Environment.ProcessPath
        ?? throw new InvalidOperationException("The current executable path is unavailable.");

    private static string BuildCommandLine(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (executablePath.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("The executable path contains an invalid quote.", nameof(executablePath));
        }

        return $"\"{Path.GetFullPath(executablePath)}\"";
    }

    private sealed class CurrentUserRunRegistrationStore : IRunAtLoginRegistrationStore
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public string? Read(string valueName)
        {
            using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            using var run = currentUser.OpenSubKey(RunKey, writable: false);
            return run?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }

        public void Write(string valueName, string commandLine)
        {
            using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            using var run = currentUser.CreateSubKey(RunKey, writable: true)
                ?? throw new IOException("The current-user Run registry key could not be opened.");
            run.SetValue(valueName, commandLine, RegistryValueKind.String);
        }

        public void Delete(string valueName)
        {
            using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            using var run = currentUser.OpenSubKey(RunKey, writable: true);
            run?.DeleteValue(valueName, throwOnMissingValue: false);
        }
    }
}
