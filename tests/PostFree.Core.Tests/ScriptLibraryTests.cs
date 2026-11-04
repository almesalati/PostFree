using System.Net;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class ScriptLibraryTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-scriptlib-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public void Library_files_and_folders_are_written_listed_moved_and_deleted_inside_scripts()
    {
        var store = new WorkspaceStore(Directory.CreateDirectory(_root).FullName);
        List<(StoreMutation, string)> mutations = [];
        store.Mutated += (kind, path, _) => mutations.Add((kind, store.ScriptRelativePath(path)));

        store.SaveScript("auth/login.js", "module.exports = 1;\r\n");
        store.SaveScript("auth/login.js", "module.exports = 1;\n"); // same bytes: skipped
        store.SaveScript("reports/daily.sql", "SELECT 1;");
        store.CreateScriptFolder("empty");
        File.WriteAllText(Path.Combine(store.ScriptsPath, "notes.txt"), "not a script");

        Assert.Equal("module.exports = 1;\n", File.ReadAllText(Path.Combine(store.ScriptsPath, "auth", "login.js"))); // LF
        Assert.Equal(["auth", "auth/login.js", "empty", "reports", "reports/daily.sql"], store.LoadScripts().Select(e => e.Path));
        Assert.True(store.LoadScripts().Single(e => e.Path == "reports/daily.sql").IsSql);

        store.MoveScript("auth", "security");
        Assert.Equal("module.exports = 1;\n", store.ReadScript("security/login.js"));
        Assert.Throws<IOException>(() => store.MoveScript("security/login.js", "reports/daily.sql")); // never overwrites
        store.DeleteScript("reports");
        Assert.Equal(["empty", "security", "security/login.js"], store.LoadScripts().Select(e => e.Path));
        Assert.Equal([(StoreMutation.Written, "auth/login.js"), (StoreMutation.Written, "reports/daily.sql"), (StoreMutation.Moved, "security"), (StoreMutation.Deleted, "reports")],
            mutations);

        Assert.Throws<ArgumentException>(() => store.SaveScript("../escape.js", "x"));
        Assert.Throws<ArgumentException>(() => store.SaveScript("note.txt", "x"));
    }

    [Fact]
    public void Request_scripts_require_library_modules_with_relative_requires_and_one_load_per_run()
    {
        var store = new WorkspaceStore(Directory.CreateDirectory(_root).FullName);
        store.SaveScript("lib/format.js", "globalThis.loads = (globalThis.loads || 0) + 1;\nexports.money = n => n.toFixed(2) + ' EUR';\n");
        store.SaveScript("lib/auth.js", """
            const { money } = require('./format');
            module.exports = { header: user => 'Bearer ' + user, price: n => money(n), env: () => pm.environment.get('name') };
            """);
        store.SaveScript("outside.sql", "SELECT 1;");
        var vars = new VariableContext { Environment = { ["name"] = "dev" } };
        var ctx = new ScriptContext(vars, new RequestItem());
        var engine = new ScriptEngine(new HttpEngine(new CookieContainer()) { WorkspaceRoot = _root });

        var error = engine.Run("""
            const auth = require('scripts/lib/auth');
            const again = require('scripts/lib/auth.js');
            require('scripts/lib/format');
            pm.environment.set('out', [auth.header('ann'), auth.price(3), auth.env(), auth === again, globalThis.loads].join('|'));
            """, ctx, TestContext.Current.CancellationToken);
        Assert.Null(error);
        Assert.Equal("Bearer ann|3.00 EUR|dev|true|1", vars.Environment["out"]);

        Assert.Contains("not found", engine.Run("require('scripts/missing');", new ScriptContext(new VariableContext(), new RequestItem()), TestContext.Current.CancellationToken));
        Assert.Contains("leaves the script library", engine.Run("require('scripts/../secrets');", new ScriptContext(new VariableContext(), new RequestItem()), TestContext.Current.CancellationToken));
        Assert.Contains("SQL script", engine.Run("require('scripts/outside.sql');", new ScriptContext(new VariableContext(), new RequestItem()), TestContext.Current.CancellationToken));
        var noWorkspace = new ScriptEngine(new HttpEngine(new CookieContainer()));
        Assert.Contains("workspace open in the app", noWorkspace.Run("require('scripts/lib/auth');", new ScriptContext(new VariableContext(), new RequestItem()), TestContext.Current.CancellationToken));
    }
}
