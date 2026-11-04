using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Http;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// "Values for &lt;request&gt;": one field per <c>{{$prompt}}</c>, asked when a request is sent or a SQL query runs
/// (<see cref="WorkspaceViewModel.AskPromptsAsync"/>). Fields start with the remembered answer (non-secret <c>remember</c> prompts),
/// else the prompt's default. <paramref name="action"/> is the confirm button's label (Send, Run).
/// </summary>
public sealed class PromptDialogViewModel(string requestName, IReadOnlyList<PromptField> fields, IReadOnlyDictionary<string, string> remembered, string action = "Send")
{
    public string Title { get; } = $"Values for {requestName}";
    public string Action { get; } = action;

    public IReadOnlyList<PromptFieldViewModel> Fields { get; } =
        [.. fields.Select(f => new PromptFieldViewModel(f, f is { Remember: true, Secret: false } && remembered.TryGetValue(f.Label, out var v) ? v : f.Default ?? ""))];

    public IReadOnlyDictionary<string, string> Answers => Fields.ToDictionary(f => f.Label, f => f.Value);

    /// <summary>Every answer fits its type (the dialog won't close on its action otherwise).</summary>
    public bool IsValid => Fields.All(f => f.Error is null);
}

/// <summary>One prompt's editor: a text box, a number or date-time box with a format check, a date picker, a checkbox or a list.</summary>
public sealed partial class PromptFieldViewModel : ObservableObject
{
    public PromptFieldViewModel(PromptField field, string value)
    {
        Field = field;
        // A list starts on its first choice, a checkbox on false: never on a value the editor can't show.
        Value = field.Type switch
        {
            PromptType.List when field.Choices is [var first, ..] && !field.Choices.Contains(value) => first,
            PromptType.Boolean when value is not ("true" or "false") => "false",
            _ => value,
        };
        Remember = field.Remember;
    }

    public PromptField Field { get; }
    public string Label => Field.Label;
    public bool IsSecret => Field.Secret;
    /// <summary>Secret prompts are never remembered: no checkbox.</summary>
    public bool CanRemember => Field is { Remember: true, Secret: false };

    public bool IsTextBox => Field.Type is PromptType.Text or PromptType.Number or PromptType.Integer or PromptType.DateTime or PromptType.Raw
        || Field.Type == PromptType.List && Field.Choices.Count == 0;
    public bool IsDate => Field.Type == PromptType.Date;
    public bool IsBoolean => Field.Type == PromptType.Boolean;
    public bool IsList => Field.Type == PromptType.List && Field.Choices.Count > 0;
    public IReadOnlyList<string> Choices => Field.Choices;

    /// <summary>The type, and the format to type, under the label.</summary>
    public string Hint => Field.Type switch
    {
        PromptType.Number => "Number (12.5)",
        PromptType.Integer => "Whole number",
        PromptType.Date => "Date",
        PromptType.DateTime => "Date and time (yyyy-MM-dd HH:mm)",
        PromptType.Boolean => "Yes or no",
        PromptType.List => "One of the choices",
        PromptType.Raw => "Inserted as typed (names, SQL)",
        _ => "",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Error), nameof(DateValue), nameof(BoolValue))]
    public partial string Value { get; set; }

    [ObservableProperty] public partial bool Remember { get; set; }

    public string? Error => Prompts.Validate(Field, Value);

    /// <summary>The date picker's side of <see cref="Value"/> (yyyy-MM-dd; none = empty).</summary>
    public DateTime? DateValue
    {
        get => DateTime.TryParseExact(Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        set => Value = value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>The checkbox's side of <see cref="Value"/>.</summary>
    public bool BoolValue
    {
        get => Value == "true";
        set => Value = value ? "true" : "false";
    }
}
