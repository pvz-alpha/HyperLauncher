using Avalonia.Data.Converters;

using HyperLauncher.Services.Shell;
namespace HyperLauncher.ViewModels.Shell;

public static class ShellConverters
{
    public static FuncValueConverter<AppPage, bool> IsGameHome { get; } =
        new(page => page == AppPage.GameHome);

    public static FuncValueConverter<AppPage, bool> IsNotAvailable { get; } =
        new(page => page == AppPage.NotAvailable);
}
