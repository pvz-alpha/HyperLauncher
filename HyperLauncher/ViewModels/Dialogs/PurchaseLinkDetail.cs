namespace HyperLauncher.ViewModels.Dialogs;

public sealed record PurchaseLinkDetail(string Label, Func<Task> OpenAsync);
