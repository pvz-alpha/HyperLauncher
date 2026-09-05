namespace HyperLauncher.Cli.Execution;

public enum CliExitCode
{
    Success = 0, InvalidArguments = 1, NotFound = 2, Busy = 3, Permission = 4,
    Network = 5, Integrity = 6, Cancelled = 7, Internal = 8,
}
