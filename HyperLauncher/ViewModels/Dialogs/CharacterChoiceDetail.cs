namespace HyperLauncher.ViewModels.Dialogs;

public sealed record CharacterChoiceDetail(IReadOnlyList<string> Choices)
{
    public int SelectedIndex { get; set; }
}
