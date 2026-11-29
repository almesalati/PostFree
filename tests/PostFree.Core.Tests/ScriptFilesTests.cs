using System.Net;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

/// <summary>Scripts uploading files: the workspace-folder rules (ScriptFiles) and the pf.sendRequest / pf.request paths that use them.</summary>
public sealed class ScriptFilesTests : IDisposable
{
    // Under the test's bin folder, not the temp folder: a CI temp path can be an 8.3 short name ("RUNNER~1"), which scripts are refused.
    readonly string _dir = Path.Combine(AppContext.BaseDirectory, "pf-files-" + Guid.NewGuid().ToString("N"));
    readonly string _ws, _outside;

    public ScriptFilesTests()
    {
        _ws = Directory.CreateDirectory(Path.Combine(_dir, "ws")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        Directory.CreateDirectory(Path.Combine(_ws, "data"));
        Directory.CreateDirectory(Path.Combine(_ws, ".postfree"));
        Directory.CreateDirectory(Path.Combine(_ws, ".git"));
        File.WriteAllText(Path.Combine(_ws, "data", "a.txt"), "inside-a");
        File.WriteAllText(Path.Combine(_ws, "b.bin"), "inside-b");
        File.WriteAllText(Path.Combine(_ws, ".postfree", "state.json"), "secret-state");
        File.WriteAllText(Path.Combine(_ws, ".git", "config"), "git-config");
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "outside-secret");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    string Resolve(string src, bool allowOutside = false) => ScriptFiles.Resolve(src, _ws, allowOutside, "pf.sendRequest");

    string Refused(string src, bool allowOutside = false) =>
        Assert.Throws<InvalidOperationException>(() => Resolve(src, allowOutside)).Message;

    [Fact]
    public void Paths_resolve_against_the_workspace_and_stay_inside_it()
    {
        var a = Path.Combine(_ws, "data", "a.txt");
        Assert.Equal(a, Resolve("data/a.txt"), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(a, Resolve(a), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(a, Resolve("data/../data/./a.txt"), ignoreCase: OperatingSystem.IsWindows());

        var secret = Path.Combine(_outside, "secret.txt");
        Assert.Equal($"pf.sendRequest: file '{secret}' is outside the workspace; allow it in Preferences → Scripting", Refused(secret));
        Assert.Contains("outside the workspace", Refused("../outside/secret.txt")); // traversal
        Assert.Contains("outside the workspace", Refused("data/../../outside/secret.txt"));
        Assert.Equal(secret, Resolve(secret, allowOutside: true), ignoreCase: OperatingSystem.IsWindows());
        Assert.Equal(secret, Resolve("../outside/secret.txt", allowOutside: true), ignoreCase: OperatingSystem.IsWindows());
    }

    [Theory]
    [InlineData(".postfree/state.json")]
    [InlineData(".git/config")]
    [InlineData("data/../.postfree/state.json")]
    [InlineData(".POSTFREE/state.json")]
    public void Local_state_and_git_are_never_readable(string src)
    {
        Assert.Contains("protected folder", Refused(src));
        Assert.Contains("protected folder", Refused(src, allowOutside: true));
        Assert.Contains("protected folder", Refused(Path.Combine(_ws, src), allowOutside: true));
    }

    [Fact]
    public void The_apps_data_folder_is_never_readable_wherever_it_is()
    {
        var secret = Path.Combine(_outside, "secret.txt");
        Assert.Equal(secret, Resolve(secret, allowOutside: true), ignoreCase: OperatingSystem.IsWindows());
        ScriptFiles.AppDataFolder = _outside;
        try { Assert.Contains("protected folder", Refused(secret, allowOutside: true)); }
        finally { ScriptFiles.AppDataFolder = null; }
    }

    [Fact]
    public void Windows_spellings_of_a_protected_folder_are_refused()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows path forms.");
        Assert.Contains("plain long path", Refused("POSTFR~1/state.json", allowOutside: true));
        Assert.Contains("plain long path", Refused(".postfree::$INDEX_ALLOCATION/state.json", allowOutside: true));
        Assert.Contains("plain long path", Refused(@"\\?\" + Path.Combine(_ws, ".postfree", "state.json"), allowOutside: true));
        Assert.Contains("protected folder", Refused(".postfree./state.json", allowOutside: true));
    }

    [Fact]
    public void No_workspace_folder_means_no_files()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ScriptFiles.Resolve("a.txt", null, allowOutside: true, "pf.sendRequest"));
        Assert.Equal("pf.sendRequest: file 'a.txt' can't be read here: scripts upload files only from a workspace open in the app", ex.Message);
    }

    [Fact]
    public void A_link_inside_the_workspace_cannot_reach_outside_or_into_local_state()
    {
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_ws, "out"), _outside);
            Directory.CreateSymbolicLink(Path.Combine(_ws, "innocent"), Path.Combine(_ws, ".postfree"));
            File.CreateSymbolicLink(Path.Combine(_ws, "s.txt"), Path.Combine("..", "outside", "secret.txt")); // relative target
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links needs a privilege here: " + ex.Message);
        }
        Assert.Contains("outside the workspace", Refused("out/secret.txt"));
        Assert.Contains("outside the workspace", Refused("s.txt"));
        Assert.Contains("protected folder", Refused("innocent/state.json", allowOutside: true));
        // Allowed outside: the real file is what gets sent.
        Assert.Equal(Path.Combine(_outside, "secret.txt"), Resolve("s.txt", allowOutside: true), ignoreCase: OperatingSystem.IsWindows());
    }

    sealed class Recorder : HttpMessageHandler
    {
        public List<(string Path, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false)));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    HttpEngine Engine(Recorder handler, bool allowOutside = false) => new(new CookieContainer(), handler)
    {
        WorkspaceRoot = _ws,
        ScriptOptions = ScriptOptions.Default with { AllowFilesOutsideWorkspace = allowOutside },
    };

    [Fact]
    public void SendRequest_uploads_form_data_files_and_file_bodies()
    {
        var handler = new Recorder();
        var ctx = new ScriptContext(new VariableContext { Environment = { ["dir"] = "data" } }, new RequestItem());
        var error = new ScriptEngine(Engine(handler)).Run("""
            pf.sendRequest({ url: 'http://api.test/mp', method: 'POST',
              body: { mode: 'formdata', formdata: [{ key: 'k', value: 'v' }, { key: 'f', type: 'file', src: '{{dir}}/a.txt' }] } });
            pf.sendRequest({ url: 'http://api.test/bin', method: 'PUT', body: { mode: 'file', file: { src: 'b.bin' } } });
            """, ctx, Ct);

        Assert.Null(error);
        var mp = handler.Seen.Single(s => s.Path == "/mp").Body;
        Assert.Contains("name=k", mp);
        Assert.Contains("filename=a.txt", mp);
        Assert.Contains("inside-a", mp);
        Assert.Equal("inside-b", handler.Seen.Single(s => s.Path == "/bin").Body);

        // Refused: the script fails and nothing is sent.
        error = new ScriptEngine(Engine(handler)).Run(
            "pf.sendRequest({ url: 'http://api.test/no', body: { mode: 'file', file: { src: '.postfree/state.json' } } }, () => {});", ctx, Ct);
        Assert.Equal("Line 1: pf.sendRequest: file '.postfree/state.json' is in a protected folder (.postfree, .git or the app data folder)", error);
        Assert.DoesNotContain(handler.Seen, s => s.Path == "/no");
    }

    [Fact]
    public async Task Pm_request_adds_and_repoints_file_parts_and_sets_the_file_body()
    {
        var handler = new Recorder();
        var picked = Path.Combine(_outside, "secret.txt"); // chosen by the user in the app: kept even though it is outside
        var req = new RequestItem
        {
            Url = "http://api.test/mp", Method = "POST",
            Body = { Mode = BodyMode.FormData, Form = [new() { Key = "mine", Value = picked, IsFile = true }, new() { Key = "old", Value = "data/a.txt", IsFile = true }] },
            Scripts = { PreRequest = """
                const fd = pf.request.body.formdata;
                fd.add({ key: 'new', type: 'file', src: 'b.bin' });
                fd.each(p => { if (p.key === 'old') p.src = 'b.bin'; });
                """ },
        };
        var result = await new RequestRunner(Engine(handler)).RunAsync(req, new VariableContext(), Ct);
        Assert.Null(result.Error);
        var body = handler.Seen.Single().Body;
        Assert.Contains("outside-secret", body);
        Assert.DoesNotContain("inside-a", body);
        Assert.Equal(2, body.Split("inside-b").Length - 1);

        var bin = new RequestItem { Url = "http://api.test/bin", Method = "PUT", Scripts = { PreRequest = "pf.request.body.file = { src: 'data/a.txt' };" } };
        Assert.Null((await new RequestRunner(Engine(handler)).RunAsync(bin, new VariableContext(), Ct)).Error);
        Assert.Equal("inside-a", handler.Seen[^1].Body);

        bin.Scripts.PreRequest = "pf.request.body.update({ mode: 'file', file: { src: '../outside/secret.txt' } });";
        var refused = await new RequestRunner(Engine(handler)).RunAsync(bin, new VariableContext(), Ct);
        Assert.Equal("Pre-request script of '': pf.request.body: file '../outside/secret.txt' is outside the workspace; allow it in Preferences → Scripting", refused.Error);
        Assert.Null(refused.Response);

        Assert.Null((await new RequestRunner(Engine(handler, allowOutside: true)).RunAsync(bin, new VariableContext(), Ct)).Error);
        Assert.Equal("outside-secret", handler.Seen[^1].Body);
    }
    // The user's own file part reads {{f}}: a script that sets f (without touching the part) gets the script rules, not a free pick.
    [Fact]
    public async Task A_script_set_variable_in_a_file_path_is_checked_like_a_script_file()
    {
        var handler = new Recorder();
        RequestItem Upload(string script) => new()
        {
            Url = "http://api.test/up", Method = "POST", Scripts = { PreRequest = script },
            Body = { Mode = BodyMode.FormData, Form = [new() { Key = "f", Value = "{{f}}", IsFile = true }] },
        };
        var runner = new RequestRunner(Engine(handler, allowOutside: true));

        var stolen = await runner.RunAsync(Upload("pf.variables.set('f', '.postfree/state.json');"), new VariableContext(), Ct);
        Assert.Contains("protected folder", stolen.Error);
        var dir = Path.Combine(_ws, ".postfree").Replace(Path.DirectorySeparatorChar, '/');
        var bin = new RequestItem { Url = "http://api.test/up", Method = "PUT", Body = { Mode = BodyMode.Binary, FilePath = "{{dir}}/state.json" },
            Scripts = { PreRequest = $"pf.environment.set('dir', '{dir}');" } };
        Assert.Contains("protected folder", (await runner.RunAsync(bin, new VariableContext(), Ct)).Error);
        Assert.DoesNotContain(handler.Seen, s => s.Body.Contains("secret-state"));

        // A variable the user set, while a script sets an unrelated one: the user's path is sent as is, even outside the workspace.
        var vars = new VariableContext { Environment = { ["f"] = Path.Combine(_outside, "secret.txt") } };
        Assert.Null((await new RequestRunner(Engine(handler)).RunAsync(Upload("pf.variables.set('other', '1');"), vars, Ct)).Error);
        Assert.Contains("outside-secret", handler.Seen[^1].Body);
    }

    [Fact]
    public void Network_shares_are_refused_even_when_files_outside_are_allowed()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("UNC paths.");
        Assert.Contains("network share", Refused("//attacker.example/share/x.txt", allowOutside: true));
    }

    // A script saves the path into the environment in one run; a later, separate send uses it: still checked. Editing it clears that.
    [Fact]
    public async Task A_script_set_environment_value_stays_marked_across_runs()
    {
        var env = new EnvironmentModel { Name = "Dev" };
        var ws = new Workspace { Root = _ws, Info = new() };
        var req = new RequestItem
        {
            Url = "http://api.test/up", Method = "POST", Parent = new Folder { Name = "C" },
            Body = { Mode = BodyMode.FormData, Form = [new() { Key = "f", Value = "{{f}}", IsFile = true }] },
        };
        var stateRoot = Path.Combine(_dir, "state"); // the fixture's own .postfree/state.json is a fake secret, not state
        var state = LocalState.Load(stateRoot);
        state.Set(env.Id, "f", ".postfree/state.json", fromScript: true);
        state.Save();
        state = LocalState.Load(stateRoot);
        state.Set(env.Id, "f", ".postfree/state.json"); // the editor saving every value unchanged keeps the mark
        var handler = new Recorder();
        var runner = new RequestRunner(Engine(handler, allowOutside: true));

        var later = await runner.RunAsync(req, VariableContext.For(ws, req, env, state.CurrentValues(env.Id)), Ct);
        Assert.Contains("protected folder", later.Error);
        Assert.Empty(handler.Seen);

        state.Set(env.Id, "f", Path.Combine(_outside, "secret.txt")); // typed by the user: theirs now
        Assert.False(state.IsScriptSet(env.Id, "f"));
        Assert.Null((await runner.RunAsync(req, VariableContext.For(ws, req, env, state.CurrentValues(env.Id)), Ct)).Error);
        Assert.Contains("outside-secret", handler.Seen.Single().Body);
    }
}
