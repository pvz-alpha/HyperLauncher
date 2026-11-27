namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

public sealed record ProtocolConfirmDetail(IReadOnlyList<ProtocolDocument> Documents);

public sealed record ProtocolDocument(string Label, Uri Link);
