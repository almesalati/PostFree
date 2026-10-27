using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Http;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// "Values for &lt;request&gt;": one field per <c>{{$prompt}}</c>, asked when the request is sent (<see cref="WorkspaceViewModel.AskPromptsAsync"/>).
/// Fields start with the remembered answer (non-secret <c>remember</c> prompts), else the prompt's default.
/// </summary>
public sealed class PromptDialogViewModel(string requestName, IReadOnlyList<PromptField> fields, IReadOnlyDictionary<string, string> remembered)
{
    public string Title { get; } = $"Values for {requestName}";

    public IReadOnlyList<PromptFieldViewModel> Fields { get; } =
        [.. fields.Select(f => new PromptFieldViewModel(f, f is { Remember: true, Secret: false } && remembered.TryGetValue(f.Label, out var v) ? v : f.Default ?? ""))];

    public IReadOnlyDictionary<string, string> Answers => Fields.ToDictionary(f => f.Label, f => f.Value);
}

public sealed partial class PromptFieldViewModel(PromptField field, string value) : ObservableObject
{
    public PromptField Field { get; } = field;
    public string Label => Field.Label;
    public bool IsSecret => Field.Secret;
    /// <summary>Secret prompts are never remembered: no checkbox.</summary>
    public bool CanRemember => Field is { Remember: true, Secret: false };

    [ObservableProperty] public partial string Value { get; set; } = value;
    [ObservableProperty] public partial bool Remember { get; set; } = field.Remember;
}
