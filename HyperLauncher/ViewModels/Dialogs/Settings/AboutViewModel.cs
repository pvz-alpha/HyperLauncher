using HyperLauncher.Services.Dialogs;
using HyperLauncher.Composition;
using HyperSDK.Abstractions;

namespace HyperLauncher.ViewModels.Dialogs.Settings;

public sealed record LicenceEntry(string Component, string Licence, string Url);

/// <summary>关于页的版本、许可证和诊断信息展示状态。</summary>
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
        OpenPrivacyPolicy = ReactiveCommand.Create(() =>
            _platform.OpenUrl(new Uri("https://user.hypergryph.com/protocol/plain/launcher/privacy")));
        OpenTermsOfService = ReactiveCommand.Create(() =>
            _platform.OpenUrl(new Uri("https://user.hypergryph.com/protocol/plain/launcher/service")));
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

    public string AgreementHeader => S["about.agreement"];

    public string PrivacyPolicyText => S["about.msg_claunche"];

    public string TermsOfServiceText => S["about.msg_claunche_3"];

    public string LauncherInfoHeader => S["about.devinfo.launcher_information"];

    public string LauncherVersionLabel => S["about.devinfo.launcher_version"];

    public string ChannelLabel => S["about.devinfo.channel"];

    public string SubChannelLabel => S["about.devinfo.sub_channel"];

    public string DeviceIdLabel => S["about.devinfo.device_id"];

    public string LogHeader => S["about.launcher_log"];

    public string ViewLogText => S["about.view_launcher_log"];

    public string LicencesHeader => S["about.third_party_licences"];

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
        new("FFmpeg", "LGPL-3.0-or-later", "https://ffmpeg.org/legal.html"),
        new("FFmpeg.AutoGen", "MIT", "https://github.com/Ruslan-B/FFmpeg.AutoGen/blob/master/LICENSE.txt"),
        new("HDiffPatch", "MIT", "https://github.com/sisong/HDiffPatch/blob/master/LICENSE"),
        new("ModelContextProtocol", "Apache-2.0", "https://github.com/modelcontextprotocol/csharp-sdk/blob/main/LICENSE"),
        new("Iced", "MIT", "https://github.com/icedland/iced/blob/master/LICENSE.txt"),
        new("QRCoder", "MIT", "https://github.com/Shane32/QRCoder/blob/master/LICENSE.txt"),
        new("Inter", "SIL Open Font License 1.1", "https://github.com/rsms/inter/blob/master/LICENSE.txt"),
    ];

    public ReactiveCommand<RxVoid, RxVoid> CopyDeviceInfo { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenPrivacyPolicy { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenTermsOfService { get; }

    public ReactiveCommand<string, RxVoid> OpenLicence { get; }

    public ReactiveCommand<RxVoid, RxVoid> OpenLogFolder { get; }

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
