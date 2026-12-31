using PostFree.Core.Http;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// <c>{{$prompt}}</c> values asked at send time: <see cref="AskPromptsAsync"/> is the workspace's one <see cref="PromptHandler"/>
/// (<see cref="Runner"/>: sends, send and download, the collection runner); WebSocket and gRPC sends call <see cref="FillPromptsAsync"/>.
/// </summary>
public sealed partial class WorkspaceViewModel
{

    // NOTE: secret answers are kept in memory for the session to mask them in what is shown or recorded (console, URL, history);
    // a value typed again after a restart is masked again from then on.
    readonly HashSet<string> _secretAnswers = [];

    /// <summary>Shows "Values for &lt;request&gt;" on the UI thread (callable from any thread). Null = cancelled.
    /// Remembers the non-secret <c>remember</c> answers in .postfree/state.json.</summary>
    public Task<IReadOnlyDictionary<string, string>?> AskPromptsAsync(string requestName, IReadOnlyList<PromptField> fields, CancellationToken ct) =>
        AskPromptsAsync(requestName, fields, ct, "Send");

    /// <summary>As the <see cref="PromptHandler"/> overload, with the confirm button's label (Run for a SQL query).</summary>
    public async Task<IReadOnlyDictionary<string, string>?> AskPromptsAsync(string requestName, IReadOnlyList<PromptField> fields, CancellationToken ct, string action)
    {
        ct.ThrowIfCancellationRequested();
        if (fields.Count == 0) return new Dictionary<string, string>();
        Task<IReadOnlyDictionary<string, string>?>? asked = null;
        await Ui.InvokeAsync(() => asked = AskOnUiAsync(requestName, fields, action));
        return await asked!;
    }

    async Task<IReadOnlyDictionary<string, string>?> AskOnUiAsync(string requestName, IReadOnlyList<PromptField> fields, string action)
    {
        var vm = new PromptDialogViewModel(requestName, fields, State.PromptValues, action);
        if (await Ui.ShowDialogAsync(vm) != true) return null;
        ApplyAnswers(vm);
        return vm.Answers;
    }

    /// <summary>Applies an answered dialog: secret values join the mask list, checked <c>remember</c> values are saved, unchecked forgotten.</summary>
    public void ApplyAnswers(PromptDialogViewModel vm)
    {
        var changed = false;
        foreach (var f in vm.Fields)
        {
            if (f.IsSecret)
            {
                if (f.Value.Length > 0) lock (_secretAnswers) if (_secretAnswers.Add(f.Value)) Interlocked.Increment(ref _secretCount);
                continue;
            }
            if (!f.CanRemember) continue;
            if (!f.Remember) changed |= State.PromptValues.TryRemove(f.Label, out _);
            else if (!State.PromptValues.TryGetValue(f.Label, out var old) || old != f.Value)
            {
                State.PromptValues[f.Label] = f.Value;
                changed = true;
            }
        }
        if (changed) SaveState();
    }

    /// <summary>Asks for <paramref name="fields"/> and puts the answers in <paramref name="vars"/>; false when cancelled (abort the send).</summary>
    public async Task<bool> FillPromptsAsync(VariableContext vars, string requestName, IReadOnlyList<PromptField> fields, CancellationToken ct = default)
    {
        if (fields.Count == 0) return true;
        if (await AskPromptsAsync(requestName, fields, ct) is not { } answers) return false;
        foreach (var (label, value) in answers) vars.Prompts[label] = value;
        return true;
    }

    /// <summary>Shorter secrets aren't masked: they match unrelated text.</summary>
    const int MinSecretLength = 4;

    /// <summary>The current values of every environment's secret variables, for masking.</summary>
    internal HashSet<string> SecretValues()
    {
        HashSet<string> values = [];
        foreach (var env in Workspace.Environments)
            foreach (var v in env.Variables.Where(v => v.Secret))
                if (State.CurrentValue(env.Id, v.Key) is { Length: >= MinSecretLength } value && !value.StartsWith("{{", StringComparison.Ordinal)) values.Add(value);
        return values;
    }

    /// <summary>False until a secret prompt was answered: sends without one skip masking entirely.</summary>
    public bool HasSecretAnswers => Volatile.Read(ref _secretCount) > 0;
    int _secretCount;

    /// <summary><paramref name="text"/> with every secret prompt answer of this session masked (thread-safe).</summary>
    public string MaskSecrets(string text)
    {
        if (!HasSecretAnswers) return text;
        lock (_secretAnswers)
            return Prompts.MaskSecrets(text, _secretAnswers)!;
    }
}
