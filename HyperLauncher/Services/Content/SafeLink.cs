using System.Diagnostics;

namespace HyperLauncher.Services.Content;

public static class SafeLink
{
    public static bool IsAllowed(string? url) => TryParse(url, out _);

    public static bool TryParse(string? url, out Uri uri)
    {
        uri = null!;

        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool Open(string? url)
    {
        if (!TryParse(url, out var uri))
        {
            if (!string.IsNullOrWhiteSpace(url)) Trace.WriteLine("[link] rejected non-http(s) target.");
            return false;
        }

        return Open(uri);
    }

    public static bool Open(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https")) return false;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.WriteLine($"[link] could not open external link ({ex.GetType().Name}).");
            return false;
        }
    }
}
