using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>A row of the comparison: the variable, both sides as shown (secrets masked), and how they differ.</summary>
public sealed record EnvCompareRow(string Key, string A, string B, string State, bool IsSame, bool IsDifferent);

/// <summary>
/// Two environments side by side (Compare with… on an environment): each variable as requests resolve it, its folders' shared
/// variables and this computer's current values included; secrets masked. Differences only by default.
/// </summary>
public sealed partial class EnvironmentCompareViewModel : ObservableObject
{
    readonly WorkspaceViewModel _ws;

    public EnvironmentCompareViewModel(WorkspaceViewModel ws, EnvironmentModel left)
    {
        _ws = ws;
        Environments = [.. ws.Workspace.Environments];
        Left = left;
        Right = Environments.FirstOrDefault(e => e != left);
        Compare();
    }

    public static void Open(WorkspaceViewModel ws, EnvironmentModel env) => Ui.Show(new EnvironmentCompareViewModel(ws, env));

    public string Title => "Compare environments";
    public IReadOnlyList<EnvironmentModel> Environments { get; }
    [ObservableProperty] public partial EnvironmentModel? Left { get; set; }
    [ObservableProperty] public partial EnvironmentModel? Right { get; set; }
    [ObservableProperty] public partial bool DifferencesOnly { get; set; } = true;
    [ObservableProperty] public partial IReadOnlyList<EnvCompareRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    partial void OnLeftChanged(EnvironmentModel? value) => Compare();
    partial void OnRightChanged(EnvironmentModel? value) => Compare();
    partial void OnDifferencesOnlyChanged(bool value) => Compare();

    const string Masked = "••••••";

    void Compare()
    {
        if (Left is not { } a || Right is not { } b)
        {
            (Rows, Summary) = ([], "Pick two environments.");
            return;
        }
        var all = EnvironmentDiff.Compare(a, _ws.State.CurrentValues(a.Id), b, _ws.State.CurrentValues(b.Id));
        string Show(string? v, bool secret) => v is null ? "—" : secret && v.Length > 0 ? Masked : v;
        Rows = [.. all.Where(r => !DifferencesOnly || r.Kind != EnvDiffKind.Same).Select(r => new EnvCompareRow(r.Key, Show(r.A, r.Secret), Show(r.B, r.Secret),
            r.Kind switch
            {
                EnvDiffKind.Same => "same",
                EnvDiffKind.Different => r.Secret ? "differs (secret)" : "differs",
                EnvDiffKind.OnlyInA => $"only in {a.Name}",
                _ => $"only in {b.Name}",
            }, r.Kind == EnvDiffKind.Same, r.Kind == EnvDiffKind.Different))];
        int Count(EnvDiffKind k) => all.Count(r => r.Kind == k);
        Summary = all.Count == 0 ? "Neither has variables."
            : $"{Count(EnvDiffKind.Different)} differ, {Count(EnvDiffKind.OnlyInA)} only in {a.Name}, {Count(EnvDiffKind.OnlyInB)} only in {b.Name}, {Count(EnvDiffKind.Same)} the same";
    }
}
