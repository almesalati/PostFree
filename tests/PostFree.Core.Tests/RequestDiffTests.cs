using System.Text.Json;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

public sealed class RequestDiffTests
{
    static string Json<T>(T value) => JsonSerializer.Serialize(value, WorkspaceStore.Json);

    static RequestItem Request() => new()
    {
        Name = "Get user",
        Url = "{{baseUrl}}/users?page=1",
        Headers = [new() { Key = "Accept", Value = "application/json" }, new() { Key = "Authorization", Value = "Bearer abc" }],
        Body = new RequestBody { Mode = BodyMode.Json, Raw = "{}" },
        Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "secret-1" } },
        Scripts = new ScriptSet { Test = "pm.test('ok')" },
        Examples = [new() { Name = "OK", Status = 200, Body = "{}" }],
        Grpc = new GrpcSettings { Service = "a.B" },
    };

    [Fact]
    public void Request_changes_are_listed_by_field_and_secrets_are_masked()
    {
        var a = Request();
        var b = Request();
        b.Method = "POST";
        b.Url = "{{baseUrl}}/users?page=2&size=10";
        b.Headers[0].Value = "text/plain";
        b.Headers[1].Value = "Bearer xyz";
        b.Headers.Add(new() { Key = "X-Trace", Value = "1", Enabled = false });
        b.Body.Raw = "{\"a\": 1}";
        b.Auth.Values[AuthKeys.Token] = "secret-2";
        b.Scripts.Test = "pm.test('changed')";
        b.Examples[0].Status = 201;
        b.Grpc!.UseReflection = false;

        var changes = RequestDiff.Compare("collections/API/Get user.req.json", Json(a), Json(b)).ToDictionary(c => c.Path);
        Assert.Equal(("GET", "POST"), (changes["Method"].Old, changes["Method"].New));
        Assert.Equal(("1", "2"), (changes["Params › page"].Old, changes["Params › page"].New));
        Assert.Equal(FieldChangeKind.Added, changes["Params › size"].Kind);
        Assert.Equal("text/plain", changes["Headers › Accept"].New);
        Assert.Equal("1 (disabled)", changes["Headers › X-Trace"].New);
        Assert.Equal("{\"a\": 1}", changes["Body › Content"].New);
        Assert.Equal("pm.test('changed')", changes["Scripts › Post-response"].New);
        Assert.Equal("201", changes["Examples › OK › Status"].New);
        Assert.Equal(("true", "false"), (changes["gRPC › Use reflection"].Old, changes["gRPC › Use reflection"].New));
        Assert.True(changes["Headers › Authorization"].Masked);
        Assert.True(changes["Auth › token"].Masked);
        var all = string.Join("|", changes.Values.Select(c => c.Old + c.New));
        Assert.DoesNotContain("secret-", all);
        Assert.DoesNotContain("xyz", all);
        Assert.DoesNotContain("Name", changes.Keys);

        Assert.Empty(RequestDiff.Compare("x.req.json", Json(a), Json(Request())));
        Assert.Empty(RequestDiff.Compare("x.req.json", "<<<<<<< ours", Json(b))); // not JSON: the view falls back to text
        Assert.Contains(RequestDiff.Compare("x.req.json", null, Json(a)), c => c is { Path: "URL", Kind: FieldChangeKind.Added });
    }

    [Fact]
    public void Folders_and_environments_compare_variables_with_secret_values_masked()
    {
        var f1 = new Folder { Name = "API", Variables = [new() { Key = "baseUrl", Value = "http://a" }] };
        var f2 = new Folder { Name = "API v2", Variables = [new() { Key = "baseUrl", Value = "http://b" }] };
        var folder = RequestDiff.Compare("collections/API/folder.json", Json(f1), Json(f2));
        Assert.Equal(["Name", "Variables › baseUrl"], folder.Select(c => c.Path));

        var e1 = new EnvironmentModel { Name = "Dev", Variables = [new() { Key = "host", Value = "a" }, new() { Key = "pw", Value = "p1", Secret = true }] };
        var e2 = new EnvironmentModel { Name = "Dev", Variables = [new() { Key = "host", Value = "b" }, new() { Key = "pw", Value = "p2", Secret = true }] };
        var env = RequestDiff.Compare("environments/Dev.env.json", Json(e1), Json(e2));
        Assert.Equal(["Variables › host", "Variables › pw"], env.Select(c => c.Path));
        Assert.Equal((RequestDiff.Hidden, RequestDiff.Hidden, true), (env[1].Old, env[1].New, env[1].Masked));
    }
}
