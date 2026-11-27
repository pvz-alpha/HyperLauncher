using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using HyperSDK.Abstractions;
using HyperSDK.Models;

namespace HyperLauncher.Views.Dialogs.Accounts;

internal static class AccountVerificationWindow
{
    public static async Task<AccountSecurityProof?> VerifyAsync(
        Window owner,
        ILocalizationService strings,
        string dataDirectory,
        AccountSecurityChallenge challenge,
        CancellationToken cancellationToken)
    {
        const string Failed = "hyperlauncher.login.verify_failed";
        cancellationToken.ThrowIfCancellationRequested();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var page = CreatePage(challenge, nonce);
        // WebView2 在导航开始时报告生成的 data URI，完成时的来源是 about:blank。
        var pageUri = "data:text/html;charset=utf-8;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(page));
        var status = new TextBlock
        {
            Text = strings["hyperlauncher.login.verify_loading"],
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var close = new Button { Content = strings["login.mgr.cancel"] };
        var browser = new NativeWebView { Background = Brushes.White };
        var footer = new DockPanel { Margin = new Thickness(16, 10) };
        DockPanel.SetDock(close, Dock.Right);
        footer.Children.Add(close);
        footer.Children.Add(status);
        var content = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        content.Children.Add(browser);

        var window = new Window
        {
            Title = strings["hyperlauncher.login.verify_title"],
            Width = 454,
            Height = 404,
            CanResize = false,
            CanMinimize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content,
        };

        string? failure = null;
        var finishing = false;
        using var loadTimeout = DispatcherTimer.RunOnce(() => Finish(error: Failed), TimeSpan.FromSeconds(20));
        using var challengeTimeout = DispatcherTimer.RunOnce(
            () => Finish(error: "hyperlauncher.login.verify_expired"), TimeSpan.FromMinutes(5));
        using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() => Finish()));

        close.Click += (_, _) => Finish();
        window.AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Finish();
        }, RoutingStrategies.Tunnel);
        window.Closed += (_, _) => finishing = true;
        browser.EnvironmentRequested += (_, args) =>
        {
            args.EnableDevTools = false;
            if (args is WindowsWebView2EnvironmentRequestedEventArgs webView2)
            {
                webView2.UserDataFolder = Path.Combine(dataDirectory, "WebView2");
                webView2.IsInPrivateModeEnabled = true;
            }
        };
        browser.AdapterCreated += (_, args) =>
        {
            if (args.TryGetPlatformHandle() is not IWindowsWebView2PlatformHandle)
            {
                Finish(error: "hyperlauncher.login.verify_runtime");
                return;
            }

            browser.NavigateToString(page);
        };
        browser.NavigationStarted += (_, args) => args.Cancel = !IsLocalPage(args.Request);
        browser.NewWindowRequested += (_, args) => args.Handled = true;
        browser.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess && IsLocalPage(args.Request))
                Finish(error: Failed);
        };
        browser.ProcessTerminated += (_, _) => Finish(error: Failed);
        browser.WebMessageReceived += (_, args) =>
        {
            if (finishing || args.Body is not { Length: > 0 and < 4096 } message) return;
            try
            {
                using var document = JsonDocument.Parse(message);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || GetString(root, "nonce") != nonce) return;

                switch (GetString(root, "event"))
                {
                    case "ready":
                        loadTimeout.Dispose();
                        status.Text = strings["hyperlauncher.login.verify_prompt"];
                        break;
                    case "complete":
                        var proof = challenge.UsesGeetest4
                            ? new AccountSecurityProof(challenge.Challenge, "", "")
                            {
                                Geetest4 = new AccountSecurityProofV4(challenge.Challenge,
                                    GetString(root, "lot_number"), GetString(root, "pass_token"),
                                    GetString(root, "gen_time"), GetString(root, "captcha_output")),
                            }
                            : new AccountSecurityProof(
                            GetString(root, "geetest_challenge"),
                            GetString(root, "geetest_validate"),
                            GetString(root, "geetest_seccode"));
                        if (proof.IsComplete) Finish(proof);
                        else Finish(error: Failed);
                        break;
                    case "closed":
                        Finish();
                        break;
                    case "error":
                        Finish(error: Failed);
                        break;
                }
            }
            catch (JsonException)
            {
                Finish(error: Failed);
            }
        };

        var result = await window.ShowDialog<AccountSecurityProof?>(owner).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        return failure is null ? result : throw new AccountAuthenticationException(strings[failure]);

        bool IsLocalPage(Uri? uri) => uri?.AbsoluteUri is "about:blank" || uri?.AbsoluteUri == pageUri;

        void Finish(AccountSecurityProof? proof = null, string? error = null)
        {
            if (finishing) return;
            finishing = true;
            failure = error;
            // WebView2 回调返回后再销毁宿主窗口，避免 COM 重入。
            Dispatcher.UIThread.Post(() =>
            {
                if (window.IsVisible) window.Close(proof);
            });
        }
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? ""
            : "";

    private static string CreatePage(AccountSecurityChallenge challenge, string nonce) => $$"""
        <!doctype html>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta http-equiv="Content-Security-Policy"
              content="default-src 'none'; script-src 'nonce-{{nonce}}' https://*.geetest.com https://dn-staticdown.qbox.me; style-src 'unsafe-inline' https://*.geetest.com https://dn-staticdown.qbox.me; img-src data: blob: https://*.geetest.com https://dn-staticdown.qbox.me; connect-src https://*.geetest.com https://dn-staticdown.qbox.me; font-src data: https://*.geetest.com https://dn-staticdown.qbox.me; frame-src https://*.geetest.com; base-uri 'none'; form-action 'none'">
        <script src="{{(challenge.UsesGeetest4 ? "https://static.geetest.com/v4/gt4.js" : "https://static.geetest.com/static/tools/gt.js")}}"></script>
        <body>
        <script nonce="{{nonce}}">
            (() => {
                const send = (event, data = {}) =>
                    window.chrome.webview.postMessage(JSON.stringify({ ...data, event, nonce: "{{nonce}}" }));

                if ({{(challenge.UsesGeetest4 ? "true" : "false")}}) {
                    if (!window.initGeetest4) {
                        send("error");
                        return;
                    }
                    window.initGeetest4({
                        captchaId: {{JsonSerializer.Serialize(challenge.SiteKey, VerificationPageJsonContext.Default.String)}},
                        riskType: {{JsonSerializer.Serialize(challenge.RiskType, VerificationPageJsonContext.Default.String)}},
                        protocol: "https://",
                        product: "bind",
                        mask: { outside: false },
                        timeout: 10000,
                        onError: () => send("error")
                    }, captcha => {
                        captcha.onReady(() => { send("ready"); captcha.showCaptcha(); });
                        captcha.onSuccess(() => {
                            const result = captcha.getValidate();
                            if (result) send("complete", result);
                        });
                        captcha.onClose(() => send("closed"));
                        captcha.onError(error => {
                            if (error?.error_code !== "error_01") send("error");
                        });
                    });
                    return;
                }

                if (!window.initGeetest) {
                    send("error");
                    return;
                }

                window.initGeetest({
                    gt: {{JsonSerializer.Serialize(challenge.SiteKey, VerificationPageJsonContext.Default.String)}},
                    challenge: {{JsonSerializer.Serialize(challenge.Challenge, VerificationPageJsonContext.Default.String)}},
                    offline: {{(challenge.Offline ? "true" : "false")}},
                    new_captcha: {{(challenge.NewCaptcha ? "true" : "false")}},
                    https: true,
                    product: "bind",
                    timeout: 10000
                }, captcha => {
                    captcha.onReady(() => { send("ready"); captcha.verify(); });
                    captcha.onSuccess(() => {
                        const result = captcha.getValidate();
                        if (result) send("complete", result);
                    });
                    captcha.onClose(() => send("closed"));
                    captcha.onError(error => {
                        if (error?.error_code !== "error_01") send("error");
                    });
                });
            })();
        </script>
        </body>
        """;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class VerificationPageJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
