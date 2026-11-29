using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace HyperLauncher.Composition;

/// <summary>
/// 保持应用清单为 asInvoker 以兼容当前用户开机自启，同时在主界面启动前检测并按需通过 UAC 提权重启自身。
/// </summary>
internal static class ProcessElevation
{
    private const string AttemptMarker = "--elevated-attempt";

    public static string[] StripAttemptMarker(string[] args, out bool alreadyAttempted)
    {
        alreadyAttempted = false;
        if (args.Length == 0)
            return args;

        List<string>? filtered = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], AttemptMarker, StringComparison.OrdinalIgnoreCase))
            {
                alreadyAttempted = true;
                if (filtered is null)
                {
                    filtered = new List<string>(args.Length - 1);
                    for (var j = 0; j < i; j++)
                        filtered.Add(args[j]);
                }
            }
            else
            {
                filtered?.Add(args[i]);
            }
        }

        return filtered is null ? args : [.. filtered];
    }

    public static unsafe bool IsElevated()
    {
        HANDLE token = default;
        if (!PInvoke.OpenProcessToken(PInvoke.GetCurrentProcess(), TOKEN_ACCESS_MASK.TOKEN_QUERY, &token))
            return false;

        try
        {
            TOKEN_ELEVATION elevation = default;
            uint returned = 0;
            return PInvoke.GetTokenInformation(
                token,
                TOKEN_INFORMATION_CLASS.TokenElevation,
                &elevation,
                (uint)sizeof(TOKEN_ELEVATION),
                &returned) && elevation.TokenIsElevated != 0;
        }
        finally
        {
            PInvoke.CloseHandle(token);
        }
    }

    public static bool TryRelaunchElevated(string[] args)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            return false;

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = BuildArguments(args),
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = true,
            Verb = "runas",
        };

        try
        {
            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Win32Exception)
        {
            // 用户在 UAC 弹窗点击取消（ERROR_CANCELLED = 1223）或系统策略拒绝提权。
            return false;
        }
    }

    internal static string BuildArguments(string[] args)
    {
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            AppendQuoted(sb, arg);
        }

        if (sb.Length > 0) sb.Append(' ');
        sb.Append(AttemptMarker);
        return sb.ToString();
    }

    private static void AppendQuoted(StringBuilder sb, string value)
    {
        if (value.Length == 0)
        {
            sb.Append("\"\"");
            return;
        }

        var needsQuotes = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }

        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);

        sb.Append('"');
    }
}
