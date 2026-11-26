namespace HyperLauncher.ViewModels.Dialogs;

public sealed record ProtocolConfirmDetail(IReadOnlyList<ProtocolDocument> Documents);

public sealed record ProtocolDocument(string Label, Uri Link);
