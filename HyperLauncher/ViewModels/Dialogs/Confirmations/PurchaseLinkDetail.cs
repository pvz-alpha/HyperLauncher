namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

public sealed record PurchaseLinkDetail(string Label, Func<Task> OpenAsync);
