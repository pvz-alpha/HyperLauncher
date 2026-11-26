namespace HyperLauncher.ViewModels.Dialogs;

public sealed record UninstallSurveyDetail(string Title, IReadOnlyList<UninstallSurveyOption> Options);

public sealed record UninstallSurveyOption(string Key, string Content)
{
    public bool IsSelected { get; set; }
}
