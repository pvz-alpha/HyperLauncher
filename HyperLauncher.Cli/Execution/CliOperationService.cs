using HyperSDK.Abstractions;
using HyperSDK.Install;
using HyperSDK.Models;
using HyperSDK.Orchestration;

namespace HyperLauncher.Cli.Execution;

public sealed class CliOperationService(
    ISettingsService settings,
    IGameRegistry registry,
    IGameCatalogService catalog,
    IGameSelectionService selection,
    IGameProcessLauncher launcher,
    IIntegrityService integrity,
    IChannelSwitchService channels,
    GameActionService actions,
    PreDownloadService predownload)
{
    private readonly ISettingsService _settings = settings;
    private readonly IGameRegistry _registry = registry;
    private readonly IGameCatalogService _catalog = catalog;
    private readonly IGameSelectionService _selection = selection;
    private readonly IGameProcessLauncher _launcher = launcher;
    private readonly IIntegrityService _integrity = integrity;
    private readonly IChannelSwitchService _channels = channels;
    private readonly GameActionService _actions = actions;
    private readonly PreDownloadService _predownload = predownload;

    public async Task InitializeAsync(CancellationToken ct)
    {
        await _settings.LoadAsync(ct).ConfigureAwait(false);
        await _registry.RefreshAsync(ct).ConfigureAwait(false);
        await _catalog.RefreshAsync(ct).ConfigureAwait(false);
    }

    public IReadOnlyList<CliGameResult> List()
    {
        return [.. _catalog.Current.Select(game =>
        {
            var installed = _registry.Find(game.AppCode);
            var all = _registry.FindAll(game.AppCode);
            return new CliGameResult(game.AppCode, game.DisplayName ?? game.GameName, installed?.InstallPath, installed?.Version,
                [.. all.Select(x => new CliInstallationResult(x.InstallPath, x.Version, x.Channel, x.ChannelId))]);
        })];
    }

    public async Task<GameLaunchResult> LaunchAsync(string appCode, string? path, string? channel, bool? noInjection,
        InjectionMethod? method, IReadOnlyList<string> dlls, CancellationToken ct)
    {
        var game = _registry.Find(appCode) ?? throw new KeyNotFoundException($"Game '{appCode}' is not installed.");
        if (!string.IsNullOrWhiteSpace(channel))
        {
            var variant = _registry.FindAll(appCode).FirstOrDefault(x => string.Equals(x.Channel, channel, StringComparison.OrdinalIgnoreCase) || string.Equals(x.ChannelId, channel, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException($"Channel '{channel}' is not installed for '{appCode}'.");
            game = game with { InstallPath = variant.InstallPath, Version = variant.Version, ExecutablePath = variant.ExecutablePath, Channel = variant.Channel, ChannelId = variant.ChannelId, SubChannel = variant.SubChannel };
        }
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("--path must be an absolute path.");
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
            game = game with { InstallPath = Path.GetFullPath(path), ExecutablePath = null };
        }
        if (noInjection == true && (dlls.Count > 0 || method is not null))
            throw new ArgumentException("--no-injection cannot be combined with --dll or --injection.");

        List<string> normalizedDlls = [with(dlls.Count)];
        foreach (var raw in dlls)
        {
            var dll = raw?.Trim();
            if (string.IsNullOrWhiteSpace(dll) || !Path.IsPathFullyQualified(dll))
                throw new ArgumentException($"DLL path must be an existing absolute .dll: {raw}");

            string fullPath;
            try { fullPath = Path.GetFullPath(dll); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException($"DLL path must be an existing absolute .dll: {raw}", ex);
            }

            if ((fullPath.Length >= 2 && fullPath[1] == ':' ? fullPath.AsSpan(2) : fullPath.AsSpan()).IndexOf(':') >= 0 ||
                !string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(fullPath))
                throw new ArgumentException($"DLL path must be an existing absolute .dll: {raw}");

            normalizedDlls.Add(fullPath);
        }

        var current = _settings.GetGame(appCode);
        var currentInjection = current.Injection ?? new GameInjectionSettings();
        var injection = noInjection == true
            ? new GameInjectionSettings()
            : currentInjection with
            {
                Enabled = normalizedDlls.Count > 0 || currentInjection.Enabled,
                Method = method ?? currentInjection.Method,
                DllPaths = normalizedDlls.Count > 0 ? normalizedDlls : currentInjection.DllPaths,
            };
        return await _launcher.LaunchAsync(game, current with { AppCode = appCode, Injection = injection }, ct).ConfigureAwait(false);
    }

    public async Task<IntegrityReport> VerifyAsync(string appCode, IProgress<DownloadState>? progress, CancellationToken ct) => await _integrity.VerifyAsync(appCode, progress, ct).ConfigureAwait(false);
    public async Task RepairAsync(string appCode, IntegrityReport report, IProgress<DownloadState>? progress, CancellationToken ct) => await _integrity.RepairAsync(appCode, report, progress, ct).ConfigureAwait(false);

    public async Task<int> RunActionAsync(string appCode, bool update, CancellationToken ct)
    {
        var installed = _registry.Find(appCode);
        if (!update && installed is not null) throw new InvalidOperationException("The game is already installed; use update.");
        if (update && installed is null) throw new KeyNotFoundException("The game is not installed; use install.");
        await _selection.SelectAsync(appCode, ct).ConfigureAwait(false);
        await _actions.RefreshAsync(appCode, ct).ConfigureAwait(false);
        if (_actions.CurrentState is MainButtonState.GameServiceStopped or MainButtonState.DisableDownload or
            MainButtonState.Unbook or MainButtonState.Booked)
            return (int)CliExitCode.Permission;

        if (update)
        {
            if (_actions.CurrentState == MainButtonState.StartGame)
                return (int)(_actions.CurrentUpdateStatus == GameUpdateStatus.Current
                    ? CliExitCode.Success : CliExitCode.Network);

            if (!await _actions.StartUpdateAsync(appCode, cancellationToken: ct).ConfigureAwait(false))
                return (int)CliExitCode.Busy;
        }
        else
        {
            if (MainButtonStateMachine.ActionFor(_actions.CurrentState) is not
                (MainButtonAction.Install or MainButtonAction.Resume))
                return (int)CliExitCode.Permission;

            await _actions.InvokeAsync(ct).ConfigureAwait(false);
        }
        await _actions.LastOperation.WaitAsync(ct).ConfigureAwait(false);
        return (int)(_actions.CurrentState == MainButtonState.DownloadExcept ? CliExitCode.Internal : CliExitCode.Success);
    }

    public async Task<int> RunPreDownloadAsync(string appCode, CancellationToken ct)
    {
        await _selection.SelectAsync(appCode, ct).ConfigureAwait(false);
        await _predownload.RefreshAsync(appCode, ct).ConfigureAwait(false);
        if (_predownload.CurrentState == PreDownloadState.None) return (int)CliExitCode.NotFound;
        await _predownload.InvokeAsync(ct).ConfigureAwait(false);
        await _predownload.LastOperation.WaitAsync(ct).ConfigureAwait(false);
        return (int)(_predownload.CurrentState == PreDownloadState.DownloadExcept ? CliExitCode.Internal : CliExitCode.Success);
    }

    public async Task<CliChannelResult> ChannelsAsync(string appCode, CancellationToken ct)
    {
        var current = await _channels.GetCurrentAsync(appCode, ct).ConfigureAwait(false)
            ?? GameChannel.Find(_registry.Find(appCode)?.Channel, _registry.Find(appCode)?.SubChannel);
        var available = await _channels.GetAvailableChannelsAsync(appCode, ct).ConfigureAwait(false);
        return new CliChannelResult(appCode, current?.Id, [.. available.Select(x => x.Id)]);
    }

    public async Task SelectChannelAsync(string appCode, string channel, CancellationToken ct)
    {
        var target = GameChannel.Supported.FirstOrDefault(x => string.Equals(x.Id, channel, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Unknown channel '{channel}'.");
        var channelKey = $"{target.Channel}:{target.SubChannel}";
        var variant = _registry.FindAll(appCode).FirstOrDefault(item =>
            string.Equals(item.ChannelId, channelKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.ChannelId, target.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Channel, target.Channel, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException($"Channel '{channel}' is not installed for '{appCode}'.");
        if (!await _registry.SelectInstallationAsync(appCode, variant.ChannelId ?? channelKey, ct).ConfigureAwait(false))
        {
            await _settings.UpdateGameAsync(appCode, current => current with
            {
                AppCode = appCode,
                InstallPath = variant.InstallPath,
                InstalledVersion = variant.Version ?? current.InstalledVersion,
                ServerId = variant.ChannelId ?? channelKey,
            }, ct).ConfigureAwait(false);
            await _registry.RefreshAsync(ct).ConfigureAwait(false);
        }
        await _settings.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<CliChannelResult> PlanChannelAsync(string appCode, string channel, CancellationToken ct)
    {
        var target = GameChannel.Supported.FirstOrDefault(x => string.Equals(x.Id, channel, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Unknown channel '{channel}'.");
        var plan = await _channels.PlanAsync(appCode, target, ct).ConfigureAwait(false);
        return new CliChannelResult(appCode, plan.Current.Id, [plan.Target.Id], [.. plan.Differences.Select(x => new ChannelDifferenceResult(x.Path, x.Action.ToString(), x.Size, x.TransferSize))]);
    }

    public async Task ConvertChannelAsync(string appCode, string channel, bool dryRun, bool yes, CliOutput output, CancellationToken ct)
    {
        if (!yes && !dryRun) throw new ArgumentException("channel convert requires --yes unless --dry-run is used.");
        var target = GameChannel.Supported.FirstOrDefault(x => string.Equals(x.Id, channel, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Unknown channel '{channel}'.");
        var plan = await _channels.PlanAsync(appCode, target, ct).ConfigureAwait(false);
        foreach (var difference in plan.Differences) output.Progress($"{difference.Action}: {difference.Path}");
        if (dryRun) return;
        var result = await _channels.SwitchAsync(plan, cancellationToken: ct).ConfigureAwait(false);
        if (!result.Succeeded) throw new InstallException(result.Error ?? "Channel conversion failed.");
    }
}
