using System.Collections;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

public enum BrokerFieldKind { Text, Password, Multiline, Choice, Check }

/// <summary>One field of a <see cref="BrokerFormViewModel"/>: a label, an input of its kind, and help under it.</summary>
public sealed partial class BrokerField : ObservableObject
{
    BrokerField(string label, BrokerFieldKind kind, string? placeholder, string? help, bool mono)
    {
        Label = label;
        Kind = kind;
        Placeholder = placeholder;
        Help = help;
        IsMono = mono;
    }

    public string Label { get; }
    public BrokerFieldKind Kind { get; }
    public string? Placeholder { get; }
    public bool IsMono { get; }
    public IReadOnlyList<string> Choices { get; private init; } = [];

    [ObservableProperty] public partial string Value { get; set; } = "";
    [ObservableProperty] public partial bool IsChecked { get; set; }
    [ObservableProperty] public partial string? Help { get; set; }

    public bool IsText => Kind is BrokerFieldKind.Text;
    public bool IsPassword => Kind is BrokerFieldKind.Password;
    public bool IsMultiline => Kind is BrokerFieldKind.Multiline;
    public bool IsChoice => Kind is BrokerFieldKind.Choice;
    public bool IsCheck => Kind is BrokerFieldKind.Check;
    public bool HasHelp => !string.IsNullOrEmpty(Help);
    public bool ShowsLabel => !IsCheck;

    partial void OnHelpChanged(string? value) => OnPropertyChanged(nameof(HasHelp));

    public static BrokerField Text(string label, string value, string? placeholder = null, string? help = null, bool mono = false) =>
        new(label, BrokerFieldKind.Text, placeholder, help, mono) { Value = value };

    public static BrokerField Password(string label, string value, string? help = null) => new(label, BrokerFieldKind.Password, null, help, false) { Value = value };

    public static BrokerField Multiline(string label, string value, string? placeholder = null, string? help = null) =>
        new(label, BrokerFieldKind.Multiline, placeholder, help, true) { Value = value };

    public static BrokerField Choice(string label, IReadOnlyList<string> choices, string? value = null, string? help = null) =>
        new(label, BrokerFieldKind.Choice, null, help, false) { Choices = choices, Value = value ?? choices.FirstOrDefault() ?? "" };

    public static BrokerField Check(string label, bool value, string? help = null) => new(label, BrokerFieldKind.Check, null, help, false) { IsChecked = value };
}

/// <summary>
/// The message brokers' dialogs as one form: add a queue, exchange, user, policy, limit, shovel…, edit a broker, publish, close a
/// connection. Fields in order; <see cref="Validate"/> checks before it closes with true; <see cref="Test"/> adds a test button
/// (its result shows under it); <see cref="Changed"/> lets one field update another's help (a queue type's arguments).
/// </summary>
public sealed partial class BrokerFormViewModel(string title, string primary, string? intro = null) : ObservableObject, IEnumerable<BrokerField>
{
    public string Title { get; } = title;
    public string Primary { get; } = primary;
    public string? Intro { get; } = intro;
    public bool HasIntro => !string.IsNullOrEmpty(Intro);
    public ObservableCollection<BrokerField> Fields { get; } = [];

    /// <summary>Null when the values are fine; otherwise what to fix (shown, the dialog stays open).</summary>
    public Func<BrokerFormViewModel, string?>? Validate { get; set; }
    public Func<BrokerFormViewModel, Task<string>>? Test { get; set; }
    public Action<BrokerFormViewModel>? Changed { get; set; }
    public bool CanTest => Test is not null;

    [ObservableProperty] public partial string? Error { get; set; }
    [ObservableProperty] public partial string? TestResult { get; private set; }
    [ObservableProperty] public partial bool TestFailed { get; private set; }
    [ObservableProperty] public partial bool IsTesting { get; private set; }

    public void Add(BrokerField field)
    {
        Fields.Add(field);
        field.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(BrokerField.Value) or nameof(BrokerField.IsChecked)) Changed?.Invoke(this);
        };
    }

    public BrokerField this[string label] => Fields.First(f => f.Label == label);
    public string Value(string label) => this[label].Value;
    public bool Checked(string label) => this[label].IsChecked;

    /// <summary>The Save / OK button: true when the dialog may close.</summary>
    public bool TryAccept()
    {
        Error = Validate?.Invoke(this);
        return Error is null;
    }

    [RelayCommand]
    async Task RunTest()
    {
        if (Test is null) return;
        IsTesting = true;
        TestResult = null;
        try
        {
            TestResult = await Test(this);
            TestFailed = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            (TestResult, TestFailed) = (ex.Message, true);
        }
        finally { IsTesting = false; }
    }

    public IEnumerator<BrokerField> GetEnumerator() => Fields.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
