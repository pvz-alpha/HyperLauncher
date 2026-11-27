using System.Globalization;
using HyperSDK.Abstractions;
using HyperSDK.Games;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

public sealed class InstallConfirmDetail(
    Game game, string installPath, bool createDesktopShortcut,
    ILocalizationService localization, GameActionService actions, GameChannel channel) : ReactiveObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private long _revision;

    public StateSignal<bool> CanConfirm { get; } = new(false);
    public string PathLabel => localization["gamepath.game_installation_path"];
    public string BrowseLabel => localization["gamepath.select_installation_path"];
    public string DisplayPath => InstallPath.Replace('\\', '/');
    public string ShortcutLabel => localization["mainBtn.adddShortcut"];
    public string SolidStateRecommendation => localization["gamepath.ssd_recommended_more_gaming_experience"];
    public string LinkedInstallText => localization["gamepath.link_existing_installation"];
    public bool ShowLinkedInstall => LinkedInstall is not null;
    internal DetectedInstall? LinkedInstall { get; private set; }

    public string InstallPath
    {
        get => field;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = installPath;

    public string Space
    {
        get => field;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    public string? Problem
    {
        get => field;
        private set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasProblem));
        }
    }

    public bool HasProblem => Problem is not null;

    public bool ShowSolidStateRecommendation
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool CreateDesktopShortcut
    {
        get => field;
        set => this.RaiseAndSetIfChanged(ref field, value);
    } = createDesktopShortcut;

    public Task ChooseFolderAsync(string picked) => RefreshDestinationAsync(picked, fromPicker: true);

    public Task RefreshSpaceAsync() => RefreshDestinationAsync(InstallPath, fromPicker: false);

    private async Task RefreshDestinationAsync(string picked, bool fromPicker)
    {
        if (_lifetime.IsCancellationRequested) return;
        var revision = ++_revision;
        var cancellation = _lifetime.Token;
        CanConfirm.OnNext(false);
        Problem = null;
        ShowSolidStateRecommendation = false;
        LinkedInstall = null;
        this.RaisePropertyChanged(nameof(ShowLinkedInstall));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        DetectedInstall? existing = null;
        try
        {
            if (KnownGames.ByAppCode(game.AppCode) is { } known)
                existing = await GameProbe.FindInstallForRelinkAsync(path, known, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        if (cancellation.IsCancellationRequested || revision != _revision) return;

        path = existing?.InstallPath ?? (fromPicker ? NewInstallPath(path) : path);

        InstallPath = path;
        this.RaisePropertyChanged(nameof(DisplayPath));
        Space = FormatSpace(-1, DiskSpace.AvailableFor(path));
        var issue = existing is null ? InstallLocations.CheckNewInstallPath(path, game.AppCode)
            : InstallLocations.CheckInstallLocation(path, game.AppCode);
        Problem = issue switch
        {
            InstallPathIssue.LauncherDirectory => localization["gamepath.current_directory_startup_directory_select_another_direc"],
            InstallPathIssue.TooLong => localization["gamepath.installation_path_too_long_reselect"],
            InstallPathIssue.ContainsOtherFiles => localization["gamepath.there_already_other_game_resources_selected_directory"],
            InstallPathIssue.NotWritable => localization["gamepath.path_not_writable"],
            _ => null,
        };
        if (HasProblem) return;
        if (existing is { Config: { } config })
        {
            var appCode = KnownGames.PublisherAppCode(game.AppCode, channel.Region);
            if (existing.AppCode != game.AppCode)
                Problem = localization["gamepath.there_already_other_game_resources_selected_directory"];
            else if (!string.Equals(config.AppCode, appCode, StringComparison.OrdinalIgnoreCase) ||
                     config.Channel != channel.Channel || config.SubChannel != channel.SubChannel)
                Problem = localization["gamepath.game_resources_selected_folder_don_t_match"];
            if (HasProblem) return;

            LinkedInstall = existing;
            this.RaisePropertyChanged(nameof(ShowLinkedInstall));
            CanConfirm.OnNext(true);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        DiskSpacePlan? estimate = null;
        try
        {
            estimate = await actions.EstimateInstallAsync(game.AppCode, path, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or InstallException) { }
        if (cancellation.IsCancellationRequested || revision != _revision) return;
        if (estimate?.Volumes is [var volume, ..])
            Space = FormatSpace(volume.Required, volume.Available);
        if (estimate?.IsSufficient == false)
            Problem = localization["gamepath.disk_space_insufficient_clear_download"];
        ShowSolidStateRecommendation = estimate?.IsSufficient == true &&
            KnownGames.ByAppCode(game.AppCode) is { ProductName: "Endfield" } && !StorageMedia.IsSolidState(path);
        CanConfirm.OnNext(!HasProblem);
    }

    private string NewInstallPath(string path)
    {
        var folder = InstallLocations.FolderNameFor(game);
        var name = Path.GetFileName(path);
        return string.Equals(path, InstallPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, folder, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, KnownGames.ByAppCode(game.AppCode)?.OfficialFolderName, StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(Path.Combine(path, InstallPaths.LauncherTemporaryDirectoryName))
                ? path : Path.Combine(path, folder);
    }

    private string FormatSpace(long required, long available) =>
        localization["gamepath.required_space_free_space"]
            .Replace("%1", required < 0 ? "--" : ByteScale.Format(required, CultureInfo.InvariantCulture, scaledFormat: "0.00"), StringComparison.Ordinal)
            .Replace("%2", available < 0 ? "--" : ByteScale.Format(available, CultureInfo.InvariantCulture, scaledFormat: "0.00"), StringComparison.Ordinal);

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        CanConfirm.Dispose();
    }
}
