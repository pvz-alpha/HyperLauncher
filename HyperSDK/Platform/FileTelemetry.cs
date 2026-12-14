using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using HyperSDK.Abstractions;

namespace HyperSDK.Platform;

public static class TelemetryEvents
{

    public const string ExeStart = "launcher_exe_start";
    public const string QWebEngineExit = "launcher_qwebengine_exit";
    public const string ThirdPartySdkInitializationFailed = "launcher_third_party_sdk_initialization_failed";

    public const string LoginPopupExposure = "launcher_loginpopup_exposure";
    public const string LoginResult = "launcher_login_result";
    public const string Logout = "launcher_logout";
    public const string RegisterAccountClick = "launcher_register_account_click";
    public const string ForgetPasswordClick = "launcher_forget_password_click";
    public const string UserCenterClick = "launcher_user_center_click";

    public const string SettingsChange = "launcher_settings_change";
    public const string GameSettingsChange = "launcher_game_settings_change";
    public const string GameRenderModeSet = "launcher_game_render_mode_set";

    public const string GameOpenClick = "launcher_game_open_click";
    public const string GameDownloadClick = "launcher_game_download_click";
    public const string GameDownloadEnd = "launcher_game_download_end";
    public const string GameDownloadCheckStart = "launcher_game_download_check_start";
    public const string GameDownloadCheckEnd = "launcher_game_download_check_end";
    public const string GameDownloadClear = "launcher_game_download_clear";
    public const string GameInstallStart = "launcher_game_install_start";
    public const string GameInstallEnd = "launcher_game_install_end";
    public const string GameUninstallClick = "launcher_game_uninstall_click";
    public const string GamePurchaseClick = "launcher_game_purchase_click";
    public const string GameDiskSpaceInsufficient = "launcher_game_disk_space_insufficient";
    public const string GameInstallPathSureClick = "launcher_game_installpathsure_click";
    public const string GameLaunchInfoCollect = "launcher_game_launch_info_collect";

    public const string AddDesktopShortcutClick = "launcher_game_adddesktopshortcut_click";

    public const string DownloadSdkInit = "launcher_downloadsdk_init";
    public const string DownloadSdkDownload = "launcher_downloadsdk_download";
    public const string DownloadSdkPause = "launcher_downloadsdk_pause";
    public const string DownloadSdkResume = "launcher_downloadsdk_resume";
    public const string DownloadSdkFinish = "launcher_downloadsdk_finish";
    public const string DownloadSdkClearAllTask = "launcher_downloadsdk_clearalltask";
    public const string PatchTaskStart = "launcher_patch_task_start";
    public const string PatchTaskEnd = "launcher_patch_task_end";
    public const string IntegrityCheckStart = "launcher_integrity_check_start";
    public const string IntegrityCheckEnd = "launcher_integrity_check_end";
    public const string IntegrityCheckInterrupt = "launcher_integrity_check_interrupt";
    public const string IntegrityRepairStart = "launcher_integrity_repair_start";
    public const string IntegrityRepairEnd = "launcher_integrity_repair_end";
    public const string IntegrityRepairInterrupt = "launcher_integrity_repair_interrupt";

    public const string MicrocodeVersionDetect = "launcher_microcode_version_detect";
    public const string GpuDriverDetect = "launcher_gpu_driver_detect";
    public const string NvidiaDriverHighVersionWarn = "launcher_nvidia_driver_high_version_warn";
    public const string DriverVersionInsufficient = "launcher_driver_version_insufficient";

    public const string DeviceInfoCollect = "launcher_device_info_collect";
    public const string DiskInfoCollect = "launcher_diskinfo_collect";
    public const string DynamicBgCheckEnd = "launcher_dynamic_bg_check_end";
    public const string GamePerformanceMonitorReport = "game_performance_monitor_report";

    public const string PageExposure = "launcher_page_exposure";
    public const string NoticeShow = "launcher_notice_show";
    public const string PreDownloadBtnShow = "launcher_pre_download_btn_show";
    public const string PreDownloadBtnClick = "launcher_pre_download_btn_click";
    public const string ReserveButtonClick = "launcher_reserve_button_click";

    public const string UpdateTipExposure = "launcher_updatetip_exposure";
    public const string UpdateTipSureClick = "launcher_updatetip_sure_click";
    public const string UpdateTipCancelClick = "launcher_updatetip_cancel_click";
    public const string UpdateProcessStart = "launcher_update_process_start";

    public const string SecondInstanceActivation = "hyper_second_instance_activation";
}

public sealed class FileTelemetry : ITelemetry, IDisposable
{

    private const long MaxFileBytes = 2L * 1024 * 1024;

    private const int ArchiveCount = 4;

    private const int MaxQueuedLines = 8192;

    private const int BatchLines = 256;

    private readonly ConcurrentQueue<string> _queue = new();
    private readonly SemaphoreSlim _pending = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _writer;
    private readonly string _logPath;
    private readonly string _directory;
    private readonly TelemetryLevel _minimum;

    private int _queued;
    private int _dropped;
    private int _disposed;

    public FileTelemetry(BootstrapContext context, TelemetryLevel minimumLevel = TelemetryLevel.Debug)
    {
        _minimum = minimumLevel;

        var root = string.IsNullOrWhiteSpace(context.DataDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HyperLauncher")
            : context.DataDirectory;

        _directory = Path.Combine(root, "logs");
        _logPath = Path.Combine(_directory, "launcher.log");

        _writer = Task.Factory.StartNew(
            WriteLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default).Unwrap();
    }

    public string LogPath => _logPath;

    public int DroppedLines => Volatile.Read(ref _dropped);

    public void Event(string name, IReadOnlyDictionary<string, string>? properties = null)
    {
        try
        {
            if (string.IsNullOrEmpty(name)) return;

            var builder = new StringBuilder(128);
            AppendPrefix(builder, TelemetryLevel.Info);
            builder.Append("EVENT ").Append(name);

            if (properties is { Count: > 0 })
            {
                foreach (var pair in properties)
                {
                    builder.Append(' ').Append(pair.Key).Append('=').Append(Sanitise(pair.Value));
                }
            }

            Enqueue(builder.ToString());
        }
        catch (Exception)
        {

        }
    }

    public void Log(TelemetryLevel level, string message, Exception? exception = null)
    {
        try
        {
            if (level < _minimum) return;

            var builder = new StringBuilder(160);
            AppendPrefix(builder, level);
            builder.Append(Sanitise(message));

            if (exception is not null)
            {
                builder.Append(" :: ").Append(Sanitise(exception.ToString()));
            }

            Enqueue(builder.ToString());
        }
        catch (Exception)
        {
        }
    }

    public bool Flush(TimeSpan timeout)
    {
        try
        {
            var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (Volatile.Read(ref _queued) > 0 && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(10);
            }

            return Volatile.Read(ref _queued) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            Flush(TimeSpan.FromSeconds(2));
            _shutdown.Cancel();
            _writer.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }
        finally
        {
            _shutdown.Dispose();
            _pending.Dispose();
        }
    }

    private void Enqueue(string line)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        if (Interlocked.Increment(ref _queued) > MaxQueuedLines)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _dropped);
            return;
        }

        _queue.Enqueue(line);

        try
        {
            _pending.Release();
        }
        catch (ObjectDisposedException)
        {

        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task WriteLoopAsync()
    {
        var token = _shutdown.Token;
        var buffer = new StringBuilder(8 * 1024);

        while (true)
        {
            try
            {
                await _pending.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Drain(buffer);
                TryWrite(buffer);
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            Drain(buffer);
            TryWrite(buffer);
        }
    }

    private void Drain(StringBuilder buffer)
    {
        buffer.Clear();

        for (var i = 0; i < BatchLines && _queue.TryDequeue(out var line); i++)
        {
            buffer.Append(line).Append('\n');
            Interlocked.Decrement(ref _queued);
        }

        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            var notice = new StringBuilder(96);
            AppendPrefix(notice, TelemetryLevel.Warning);
            notice.Append("telemetry queue overflow, dropped ").Append(dropped).Append(" line(s)");
            buffer.Append(notice).Append('\n');
        }
    }

    private void TryWrite(StringBuilder buffer)
    {
        if (buffer.Length == 0) return;

        try
        {
            Directory.CreateDirectory(_directory);
            RotateIfNeeded(buffer.Length);

            using var stream = new FileStream(
                _logPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            var bytes = Encoding.UTF8.GetBytes(buffer.ToString());
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch (Exception)
        {

        }
        finally
        {
            buffer.Clear();
        }
    }

    private void RotateIfNeeded(int incoming)
    {
        try
        {
            var info = new FileInfo(_logPath);
            if (!info.Exists || info.Length + incoming <= MaxFileBytes) return;

            var oldest = ArchivePath(ArchiveCount);
            if (File.Exists(oldest)) File.Delete(oldest);

            for (var i = ArchiveCount - 1; i >= 1; i--)
            {
                var from = ArchivePath(i);
                if (File.Exists(from)) File.Move(from, ArchivePath(i + 1), overwrite: true);
            }

            File.Move(_logPath, ArchivePath(1), overwrite: true);
        }
        catch (Exception)
        {

        }
    }

    private string ArchivePath(int index) =>
        Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"launcher.{index}.log"));

    private static void AppendPrefix(StringBuilder builder, TelemetryLevel level)
    {
        builder.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture));
        builder.Append(" [").Append(Abbreviate(level)).Append("] ");
    }

    private static string Abbreviate(TelemetryLevel level) => level switch
    {
        TelemetryLevel.Debug => "DBG",
        TelemetryLevel.Info => "INF",
        TelemetryLevel.Warning => "WRN",
        TelemetryLevel.Error => "ERR",
        _ => "???",
    };

    private static string Sanitise(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.IndexOfAny(['\r', '\n']) < 0
            ? value
            : value.Replace("\r\n", " | ", StringComparison.Ordinal)
                   .Replace('\r', ' ')
                   .Replace('\n', '|');
    }
}
