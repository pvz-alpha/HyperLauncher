using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HyperLauncher.Composition;
using HyperLauncher.ViewModels;
using HyperLauncher.Views;
using HyperSDK.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace HyperLauncher
{
    public partial class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var services = AppHost.Build(Program.Bootstrap, Program.Guard);

                services.GetRequiredService<ISettingsService>()
                    .LoadAsync()
                    .GetAwaiter()
                    .GetResult();

                desktop.MainWindow = new MainWindow
                {
                    DataContext = new MainViewModel(),
                };

                _ = services.GetRequiredService<IAccountService>().RestoreAsync();

                _ = services.GetRequiredService<IGameRegistry>().RefreshAsync();
                _ = services.GetRequiredService<IGameCatalogService>().RefreshAsync();

                desktop.ShutdownRequested += (_, _) => AppHost.Shutdown();
            }

            base.OnFrameworkInitializationCompleted();
        }
    }
}