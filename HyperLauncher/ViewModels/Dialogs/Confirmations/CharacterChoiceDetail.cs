namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

public sealed record CharacterChoiceDetail(IReadOnlyList<string> Choices)
{
    public int SelectedIndex { get; set; }
}
