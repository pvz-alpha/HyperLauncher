namespace HyperLauncher.ViewModels.Dialogs.Confirmations;

public sealed class ChoiceConfirmDetail(string label)
{
    public string Label { get; } = label;
    public bool Selected { get; set; }
}

public sealed class CloseBehaviourDetail(string minimizeLabel, string exitLabel) : ReactiveObject
{
    public string MinimizeLabel { get; } = minimizeLabel;
    public string ExitLabel { get; } = exitLabel;

    public bool Minimize
    {
        get;
        set
        {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(Exit));
        }
    }

    public bool Exit
    {
        get => !Minimize;
        set { if (value) Minimize = false; }
    }
}
