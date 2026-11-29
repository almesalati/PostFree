using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>Smart actions on the response, all offline: save a JSON value as a variable that every send keeps up to date, a test
/// for a picked value, and tests generated from the whole response (<see cref="TestGenerator"/>).</summary>
public sealed partial class RequestTabViewModel
{
    /// <summary>JSON tree "Save as variable": a post-response line sets it on every send, and the active environment gets the value now.</summary>
    [RelayCommand]
    async Task SaveAsVariable(JsonTreeNode? node)
    {
        if (node is null) return;
        var env = Owner.ActiveEnvironment;
        var suggested = new string([.. node.Key.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')]);
        var name = await Ui.InputAsync("Save as variable",
            env is null
                ? "A post-response script line saves this value to a collection variable on every send."
                : $"A post-response script line saves this value to the '{env.Name}' environment on every send. It is set now too.",
            "Variable name", suggested.Length > 0 ? suggested : "value", "Save");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        var scope = env is null ? "pf.collectionVariables" : "pf.environment";
        AppendPostResponse($"{scope}.set({JsString(name)}, pf.response.json(){node.Path[1..]});");
        if (env is not null) Owner.SetEnvironmentValue(name, node.ValueText);
        Owner.Notice = $"{{{{{name}}}}} is saved from the response on every send" + (env is null ? "." : $" and set in '{env.Name}' now.");
    }

    /// <summary>JSON tree "Add test for this value".</summary>
    [RelayCommand]
    void AddTestForValue(JsonTreeNode? node)
    {
        if (node is null) return;
        AppendPostResponse(TestGenerator.ForValue(node.Path, node.RawJson).TrimEnd());
        Owner.Notice = "Test added to the post-response script.";
    }

    /// <summary>Response menu "Generate tests": a new post-response step from the shown response.</summary>
    [RelayCommand]
    void GenerateTests()
    {
        if (Response?.Shown.Data is not { } data) return;
        AddScriptStep(ScriptStage.PostResponse, "Generated tests", TestGenerator.FromResponse(data));
        Owner.Notice = "Tests generated in a new post-response step. Review them on the Scripts tab, then send to run them.";
    }

    /// <summary>A new step at the end of <paramref name="stage"/>, selected in the Scripts tab.</summary>
    public void AddScriptStep(ScriptStage stage, string name, string code)
    {
        var steps = stage == ScriptStage.PreRequest ? Scripts.PreRequest : Scripts.PostResponse;
        var step = new ScriptStepViewModel { Name = name, Code = code.EndsWith('\n') ? code : code + "\n" };
        steps.Steps.Add(step);
        steps.SelectedStep = step;
    }

    /// <summary>Appends <paramref name="line"/> to the last post-response step, or to a new one when there is none.</summary>
    void AppendPostResponse(string line)
    {
        var stage = Scripts.PostResponse;
        if (stage.Steps.Count == 0) stage.Steps.Add(new ScriptStepViewModel());
        var step = stage.Steps[^1];
        step.Code = step.Code.Length == 0 ? line + "\n" : step.Code.TrimEnd() + "\n" + line + "\n";
        stage.SelectedStep = step;
    }

    /// <summary>The Scripts tab marks the line of this request's own step where the send's script error happened (until it's edited).</summary>
    void MarkScriptError(RunResult result)
    {
        foreach (var step in Scripts.PreRequest.Steps.Concat(Scripts.PostResponse.Steps)) step.SetRunError(null);
        if (result.ScriptError is not { } at || at.ItemId != _item.Id || result.Error is not { } error) return;
        var steps = (at.Stage == ScriptStage.PreRequest ? Scripts.PreRequest : Scripts.PostResponse).Steps;
        if (at.Step >= steps.Count) return;
        var marker = $"Line {at.Line}: ";
        var i = error.IndexOf(marker, StringComparison.Ordinal);
        steps[at.Step].SetRunError((at.Line, at.Column, i < 0 ? error : error[(i + marker.Length)..]));
    }

    static string JsString(string s) => "'" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
}
