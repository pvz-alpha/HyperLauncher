using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using HyperSDK.Samples;

namespace HyperLauncher.Samples;

internal static class SampleSelfTest
{
    private static int _failures;
    private static readonly List<string> Log = [];

    private const string WebpLossyBase64 = "UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEAAQAcJaQAA3AAAAAA";
    private const string WebpLosslessBase64 = "UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==";
    private const string WebpAlphaBase64 =
        "UklGRkoAAABXRUJQVlA4WAoAAAAQAAAAAAAAAAAAQUxQSAwAAAARBxAR/Q9ERP8DAABWUDggGAAAABQBAJ0BKgEAAQAAAP4AAA3AAP7mtQAAAA==";

    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private const string GifBase64 = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    public static int Run(string logPath)
    {
        Emit($"HyperLauncher self-test  |  {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        Emit($"IsDynamicCodeSupported={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}  IsDynamicCodeCompiled={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled}");
        Emit("");

        Program.BuildAvaloniaApp().SetupWithoutStarting();
        Check("Avalonia platform initialises headlessly", Application.Current is not null);

        Globalization();
        SourceGeneratedJson();
        ReflectionJsonIsOff();
        ExpressionTrees();
        ReactiveStack();
        AvaloniaViewsAndCodecs();

        Emit("");
        Emit(_failures == 0 ? "SELF-TEST PASSED" : $"SELF-TEST FAILED ({_failures})");

        try
        {
            File.WriteAllLines(logPath, Log, new UTF8Encoding(false));
        }
        catch (IOException)
        {

        }

        return _failures == 0 ? 0 : 1;
    }

    private static void Emit(string line)
    {
        Log.Add(line);
        Console.WriteLine(line);
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (!ok) _failures++;
        Emit($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  -> " + detail : "")}");
    }

    private static void Info(string name, string detail) => Emit($"[INFO] {name}  -> {detail}");

    private static void Globalization()
    {
        var zh = new CultureInfo("zh-CN");
        var date = new DateTimeOffset(2026, 8, 14, 13, 5, 0, TimeSpan.FromHours(8));
        Check("CultureInfo(zh-CN) resolves", zh.Name == "zh-CN", zh.EnglishName);
        Check("zh-CN date formatting is localised", date.ToString("D", zh).Contains('年'), date.ToString("D", zh));
        Check("zh-CN currency formatting", 1234.5m.ToString("C", zh).Contains('¥'), 1234.5m.ToString("C", zh));

        var cmp = string.Compare("啊", "波", StringComparison.CurrentCulture);
        Check("Culture-aware collation is active", cmp < 0, $"compare(啊,波)={cmp}");
        Info("GlobalizationMode.Invariant", AppContext.TryGetSwitch("System.Globalization.Invariant", out var inv) ? inv.ToString() : "unset(false)");

        var tz = TimeZoneInfo.Local;
        Check("Local time zone is real", tz.Id != "UTC" || TimeZoneInfo.GetSystemTimeZones().Count > 1, tz.Id);
        Info("TimeZoneInfo count", TimeZoneInfo.GetSystemTimeZones().Count.ToString(CultureInfo.InvariantCulture));
    }

    private static void SourceGeneratedJson()
    {
        var game = new SampleGameInfo
        {
            GameId = "endfield",
            DisplayName = "明日方舟：终末地",
            Channel = SampleChannel.Bilibili,
            PackageSizeBytes = 42_949_672_960,
            UpdatedAt = new DateTimeOffset(2026, 8, 14, 0, 0, 0, TimeSpan.Zero),
        };

        var json = SampleApiClient.SerializeGame(game);
        Check("STJ source-gen: snake_case naming", json.Contains("\"game_id\""), json);
        Check("STJ source-gen: generic enum converter emits a string", json.Contains("\"Bilibili\""), json);
        var back = SampleApiClient.DeserializeGame(json);
        Check("STJ source-gen: round-trip", back is not null && back.DisplayName == game.DisplayName && back.Channel == SampleChannel.Bilibili);

        SamplePackage pkg = new SampleDeltaPackage { Url = "https://cdn/x.zip", FromVersion = "1.4.0" };
        var pjson = SampleApiClient.SerializePackage(pkg);
        Check("STJ source-gen: polymorphic discriminator", pjson.Contains("\"kind\":\"delta\""), pjson);
        var pback = SampleApiClient.DeserializePackage(pjson);
        Check("STJ source-gen: polymorphic round-trip", pback is SampleDeltaPackage { FromVersion: "1.4.0" });
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Deliberately calls the reflection-based overload to prove the JsonSerializerIsReflectionEnabledByDefault feature switch is off.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Deliberately calls the reflection-based overload to prove the JsonSerializerIsReflectionEnabledByDefault feature switch is off.")]
    private static void ReflectionJsonIsOff()
    {
        try
        {
            var s = JsonSerializer.Serialize(new SampleIpResponse { Ip = "1.2.3.4" });
            Check("Reflection-based STJ is disabled", false, $"unexpectedly succeeded: {s}");
        }
        catch (Exception ex)
        {
            Check("Reflection-based STJ is disabled", true, ex.GetType().Name);
        }
    }

    private static void ExpressionTrees()
    {
        try
        {
            Expression<Func<int, int>> e = x => x * 3;
            var f = e.Compile();
            Check("Expression<T>.Compile() works (interpreted under AOT)", f(4) == 12, "4*3=" + f(4));
        }
        catch (Exception ex)
        {
            Check("Expression<T>.Compile() works (interpreted under AOT)", false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void ReactiveStack()
    {
        using var vm = new SampleViewModel();

        var seen = new List<string>();
        using var sub = Observable
            .FromEventPattern<System.ComponentModel.PropertyChangedEventHandler, System.ComponentModel.PropertyChangedEventArgs>(
                h => vm.PropertyChanged += h, h => vm.PropertyChanged -= h)
            .Subscribe(e => seen.Add(e.EventArgs.PropertyName ?? ""));

        vm.Query = "arknights";
        Check("RaiseAndSetIfChanged raises PropertyChanged", seen.Contains(nameof(SampleViewModel.Query)), string.Join(",", seen));

        var canExecuteWhenSet = ((System.Windows.Input.ICommand)vm.Refresh).CanExecute(null);
        vm.Query = "   ";
        var canExecuteWhenBlank = ((System.Windows.Input.ICommand)vm.Refresh).CanExecute(null);
        Check("WhenAnyValue drives ReactiveCommand.CanExecute under AOT",
            canExecuteWhenSet && !canExecuteWhenBlank,
            $"set={canExecuteWhenSet} blank={canExecuteWhenBlank}");

        vm.Query = "endfield";
        var result = vm.Refresh.Execute().Wait();
        Check("ReactiveCommand executes", result.Contains("终末地"), result);
        Check("ObservableAsPropertyHelper receives the command output", vm.Payload == result, vm.Payload);
        Check("ObservableAsPropertyHelper tracks IsExecuting", vm.IsBusy == false);
        Check("Error path is clean", vm.LastError.Length == 0, vm.LastError);
    }

    private static void AvaloniaViewsAndCodecs()
    {
        using var vm = new SampleViewModel();
        var view = new SampleView { DataContext = vm };
        Check("Compiled XAML view instantiates", view.Content is not null);

        var box = view.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault();
        Check("Compiled binding evaluated against the view-model",
            box is not null && box.Text == vm.Query, box?.Text ?? "(no TextBox)");

        vm.Query = "popucom";
        Check("Compiled binding tracks view-model updates", box?.Text == "popucom", box?.Text ?? "(none)");

        TryDecode("PNG", PngBase64);
        TryDecode("GIF", GifBase64);
        TryDecode("WebP (lossy VP8)", WebpLossyBase64);
        TryDecode("WebP (lossless VP8L)", WebpLosslessBase64);
        TryDecode("WebP (VP8X + alpha)", WebpAlphaBase64);
    }

    private static void TryDecode(string label, string base64)
    {
        try
        {
            using var ms = new MemoryStream(Convert.FromBase64String(base64));
            using var bmp = new Bitmap(ms);
            Check($"Skia decodes {label}", bmp.PixelSize.Width > 0, $"{bmp.PixelSize.Width}x{bmp.PixelSize.Height}");
        }
        catch (Exception ex)
        {
            Check($"Skia decodes {label}", false, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
