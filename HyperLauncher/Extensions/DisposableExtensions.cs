using System;
using ReactiveUI.Primitives.Disposables;

namespace HyperLauncher.Extensions;

internal static class DisposableExtensions
{
    public static T DisposeWith<T>(this T item, MultipleDisposable disposables)
        where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(disposables);

        disposables.Add(item);
        return item;
    }
}
