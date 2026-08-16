using System.Reactive;
using HyperLauncher.Composition;
using HyperLauncher.Services;
using HyperSDK.Abstractions;
using ReactiveUI;

namespace HyperLauncher.ViewModels.Dialogs;

public sealed record LicenceEntry(string Component, string Licence, string Url);

public sealed class AboutViewModel : DialogViewModelBase
{
    private readonly BootstrapContext _bootstrap;
    private readonly IDialogPlatform _platform;
    private bool _copied;

    public AboutViewModel(
        IDialogService dialogs,
        ILocalizationService localization,
        BootstrapContext bootstrap,
        IDialogPlatform platform)
        : base(dialogs, localization)
    {
        _bootstrap = bootstrap;
        _platform = platform;

        CopyDeviceInfo = ReactiveCommand.CreateFromTask(CopyDeviceInfoAsync);
        OpenPrivacyPolicy = ReactiveCommand.Create(() => _platform.OpenUrl(PrivacyPolicyUri));
        OpenTermsOfService = ReactiveCommand.Create(() => _platform.OpenUrl(TermsOfServiceUri));
        OpenLicence = ReactiveCommand.Create<string>(url => _platform.OpenUrl(new Uri(url)));
        OpenLogFolder = ReactiveCommand.Create(() => _platform.OpenFolder(LogDirectory));
    }

    public AboutViewModel()
        : this(
            AppHost.GetForDesign<IDialogService>(),
            AppHost.GetForDesign<ILocalizationService>(),
            AppHost.GetForDesign<BootstrapContext>(),
            NullDialogPlatform.Instance)
    {
    }

    public override string Title => S["settings.launcher_info"];

    public string VersionLabel => S["about.launcher_version"];

    public string VersionValue => Fill("about.current_version", _bootstrap.LauncherVersion);

    public string UpToDateText => S["about.latest_version"];

    public string AgreementHeader => S["about.agreement"];

    public string PrivacyPolicyText => S["about.msg_claunche_2"];

    public string TermsOfServiceText => S["about.msg_claunche_4"];

    public string LauncherInfoHeader => S["about.devinfo.launcher_information"];

    public string LauncherVersionLabel => S["about.devinfo.launcher_version"];

    public string ChannelLabel => S["about.devinfo.channel"];

    public string SubChannelLabel => S["about.devinfo.sub_channel"];

    public string DeviceIdLabel => S["about.devinfo.device_id"];

    public string LogHeader => S["about.launcher_log"];

    public string ViewLogText => S["about.view_launcher_log"];

    public string LicencesHeader => S["about.third_party_licences"];

    public string ViewLicenceText => S["about.view_launcher_log"];

    public string CopyInfoText => _copied ? S["about.devinfo.copy_info_successful"] : S["about.devinfo.copy_info"];

    public string LauncherVersionValue => _bootstrap.LauncherVersion;

    public string ChannelValue => _bootstrap.Channel.ToString();

    public string SubChannelValue => string.IsNullOrEmpty(_bootstrap.SubChannel) ? "—" : _bootstrap.SubChannel;

    public string DeviceIdValue => string.IsNullOrEmpty(_bootstrap.DeviceId) ? "—" : _bootstrap.DeviceId;

    public string LogDirectory =>
        string.IsNullOrEmpty(_bootstrap.DataDirectory)
            ? AppContext.BaseDirectory
            : Path.Combine(_bootstrap.DataDirectory, "Logs");

    public IReadOnlyList<LicenceEntry> Licences { get; } =
    [
        new("Avalonia UI", "MIT", "https://github.com/AvaloniaUI/Avalonia/blob/master/licence.md"),
        new("ReactiveUI", "MIT", "https://github.com/reactiveui/ReactiveUI/blob/main/LICENSE"),
        new(".NET Runtime", "MIT", "https://github.com/dotnet/runtime/blob/main/LICENSE.TXT"),
        new("SkiaSharp", "MIT", "https://github.com/mono/SkiaSharp/blob/main/LICENSE.md"),
        new("Inter", "SIL Open Font License 1.1", "https://github.com/rsms/inter/blob/master/LICENSE.txt"),
        new("HDiffPatch", "MIT", "https://github.com/sisong/HDiffPatch/blob/master/LICENSE"),
    ];

    public Uri PrivacyPolicyUri { get; } = new("https://user.hypergryph.com/privacy");

    public Uri TermsOfServiceUri { get; } = new("https://user.hypergryph.com/protocol");

    public ReactiveCommand<Unit, Unit> CopyDeviceInfo { get; }

    public ReactiveCommand<Unit, Unit> OpenPrivacyPolicy { get; }

    public ReactiveCommand<Unit, Unit> OpenTermsOfService { get; }

    public ReactiveCommand<string, Unit> OpenLicence { get; }

    public ReactiveCommand<Unit, Unit> OpenLogFolder { get; }

    private async Task CopyDeviceInfoAsync()
    {
        var text = string.Join(
            Environment.NewLine,
            $"{LauncherVersionLabel} {LauncherVersionValue}",
            $"{ChannelLabel} {ChannelValue}",
            $"{SubChannelLabel} {SubChannelValue}",
            $"{DeviceIdLabel} {DeviceIdValue}");

        await _platform.CopyToClipboardAsync(text).ConfigureAwait(true);

        _copied = true;
        this.RaisePropertyChanged(nameof(CopyInfoText));
    }
}
