using Avalonia.Data.Converters;

namespace HyperLauncher.Converters;

public static class HomeConverters
{

    public static FuncValueConverter<string?, bool> HasText { get; } =
        new(static value => !string.IsNullOrWhiteSpace(value));

    public static FuncValueConverter<string?, bool> IsLink { get; } =
        new(static value =>
            !string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https");
}
