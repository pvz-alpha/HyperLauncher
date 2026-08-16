using Avalonia.Data.Converters;
using HyperLauncher.Services;

namespace HyperLauncher.ViewModels;

public static class ShellConverters
{
    public static FuncValueConverter<AppPage, bool> IsGameHome { get; } =
        new(page => page == AppPage.GameHome);

    public static FuncValueConverter<AppPage, bool> IsAllGames { get; } =
        new(page => page == AppPage.AllGames);

    public static FuncValueConverter<AppPage, bool> IsNotAvailable { get; } =
        new(page => page == AppPage.NotAvailable);
}
