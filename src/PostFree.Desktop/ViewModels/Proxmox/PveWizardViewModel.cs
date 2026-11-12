using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>A step of a builder in its side list.</summary>
public sealed partial class PveWizardStep(int index, string title, string icon) : ObservableObject
{
    public int Index { get; } = index;
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    [ObservableProperty] public partial bool IsDone { get; set; }
}

/// <summary>
/// A step-by-step builder (New VM, New container): its steps, Next (once the step checks out), Back, a step from the side list
/// (back to any, forward once those before it check out), and Finish (every step checks out; the dialog then closes with true).
/// </summary>
public abstract partial class PveWizardViewModel : ObservableObject
{
    protected PveWizardViewModel(params (string Title, string Icon)[] steps)
    {
        Steps = [.. steps.Select((s, i) => new PveWizardStep(i, s.Title, s.Icon))];
        Steps[0].IsCurrent = true;
    }

    public IReadOnlyList<PveWizardStep> Steps { get; }
    public int LastStep => Steps.Count - 1;

    [ObservableProperty] public partial int Step { get; private set; }
    [ObservableProperty] public partial string? Error { get; protected set; }

    public bool IsFirst => Step == 0;
    public bool IsLast => Step == LastStep;

    /// <summary>What is wrong on a step, or null.</summary>
    public abstract string? Check(int step);

    /// <summary>A step comes on screen (the last one builds its summary).</summary>
    protected virtual void Entered(int step) { }

    partial void OnStepChanged(int value)
    {
        foreach (var s in Steps) (s.IsCurrent, s.IsDone) = (s.Index == value, s.IsDone || s.Index < value);
        OnPropertyChanged(nameof(IsFirst));
        OnPropertyChanged(nameof(IsLast));
        Entered(value);
    }

    [RelayCommand]
    void Next()
    {
        if (Check(Step) is { } error)
        {
            Error = error;
            return;
        }
        Error = null;
        if (Step < LastStep) Step++;
    }

    [RelayCommand]
    void Back()
    {
        Error = null;
        if (Step > 0) Step--;
    }

    [RelayCommand]
    void GoTo(PveWizardStep? step)
    {
        if (step is null || step.Index == Step) return;
        for (var i = 0; i < step.Index; i++)
            if (Check(i) is { } error)
            {
                (Step, Error) = (i, error);
                return;
            }
        (Step, Error) = (step.Index, null);
    }

    /// <summary>Create checked out: keep what was built now, while the dialog is open (closing it detaches its pickers, which can clear their selections).</summary>
    protected abstract void Finish();

    /// <summary>Create: every step checks out (and the result is kept); true closes the dialog.</summary>
    public bool TryFinish()
    {
        for (var i = 0; i < LastStep; i++)
            if (Check(i) is { } error)
            {
                (Step, Error) = (i, error);
                return false;
            }
        Finish();
        return true;
    }
}
