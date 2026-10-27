using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class CurlConverterTests
{
    [Fact]
    public void Parse_bash_command_with_headers_json_body_and_continuations()
    {
        var r = CurlConverter.Parse("""
            curl -X PUT 'https://api.example.com/users/1' \
              -H 'Content-Type: application/json' \
              -H "X-Trace: a b" \
              --data-raw '{"name":"Ann","note":"it'\''s"}' --compressed -k
            """);

        Assert.Equal("PUT", r.Method);
        Assert.Equal("https://api.example.com/users/1", r.Url);
        Assert.Equal([("Content-Type", "application/json"), ("X-Trace", "a b")], r.Headers.Select(h => (h.Key, h.Value)));
        Assert.Equal(BodyMode.Json, r.Body.Mode);
        Assert.Equal("""{"name":"Ann","note":"it's"}""", r.Body.Raw);
    }

    [Fact]
    public void Parse_defaults_to_post_with_data_and_urlencoded_form()
    {
        var r = CurlConverter.Parse("curl https://x.test/login -d 'user=ann' --data-urlencode 'q=a b&c' -u admin:s3cret");

        Assert.Equal("POST", r.Method);
        Assert.Equal(BodyMode.FormUrlEncoded, r.Body.Mode);
        Assert.Equal([("user", "ann"), ("q", "a b&c")], r.Body.Form.Select(f => (f.Key, f.Value)));
        Assert.Equal(AuthType.Basic, r.Auth.Type);
        Assert.Equal("admin", r.Auth.Get(AuthKeys.Username));
        Assert.Equal("s3cret", r.Auth.Get(AuthKeys.Password));
    }

    [Fact]
    public void Parse_get_flag_moves_data_to_the_query_and_bearer_header_becomes_auth()
    {
        var r = CurlConverter.Parse("curl -G --url https://x.test/search -d q=cats -d page=2 -H 'Authorization: Bearer abc.def'");

        Assert.Equal("GET", r.Method);
        Assert.Equal("https://x.test/search?q=cats&page=2", r.Url);
        Assert.Equal(BodyMode.None, r.Body.Mode);
        Assert.Equal(AuthType.Bearer, r.Auth.Type);
        Assert.Equal("abc.def", r.Auth.Get(AuthKeys.Token));
        Assert.Empty(r.Headers);
    }

    [Fact]
    public void Parse_multipart_form_with_file()
    {
        var r = CurlConverter.Parse("curl -F 'name=Ann' -F 'avatar=@/tmp/me.png;type=image/png' https://x.test/upload");

        Assert.Equal("POST", r.Method);
        Assert.Equal(BodyMode.FormData, r.Body.Mode);
        Assert.Equal([("name", "Ann", false), ("avatar", "/tmp/me.png", true)], r.Body.Form.Select(f => (f.Key, f.Value, f.IsFile)));
    }

    [Fact]
    public void Parse_cmd_caret_escapes_and_continuations()
    {
        var r = CurlConverter.Parse("curl ^\"https://x.test/a^\" ^\r\n  -H ^\"accept: application/json^\" ^\r\n  --data-raw ^\"^{^\\^\"a^\\^\":1^}^\"");

        Assert.Equal("https://x.test/a", r.Url);
        Assert.Equal("accept", r.Headers.Single().Key);
        Assert.Equal("""{"a":1}""", r.Body.Raw);
        Assert.Equal(BodyMode.Json, r.Body.Mode);
    }

    [Fact]
    public void Parse_powershell_backtick_continuations_and_attached_short_values()
    {
        var r = CurlConverter.Parse("curl.exe -XDELETE `\n  \"https://x.test/items/7\" `\n  -H \"X-Id: 7\"");

        Assert.Equal("DELETE", r.Method);
        Assert.Equal("https://x.test/items/7", r.Url);
        Assert.Equal("7", r.Headers.Single().Value);
    }

    [Fact]
    public void Parse_skips_values_of_ignored_flags_and_adds_a_scheme()
    {
        var r = CurlConverter.Parse("curl -s -o out.json --max-time 5 localhost:8080/health");

        Assert.Equal("http://localhost:8080/health", r.Url);
        Assert.Equal("GET", r.Method);
    }

    [Fact]
    public void Parse_rejects_non_curl_text()
    {
        Assert.False(CurlConverter.LooksLikeCurl("https://x.test"));
        Assert.True(CurlConverter.LooksLikeCurl("  curl https://x.test"));
        Assert.Throws<FormatException>(() => CurlConverter.Parse("curl -H 'A: b'"));
    }

    [Fact]
    public void ToCurl_resolves_variables_and_round_trips_through_Parse()
    {
        var request = new RequestItem
        {
            Method = "POST",
            Url = "{{base}}/users?x=1",
            Headers = [new() { Key = "X-Api", Value = "{{key}}" }, new() { Key = "Off", Value = "1", Enabled = false }],
            Body = new RequestBody { Mode = BodyMode.Json, Raw = """{"n":"it's"}""" },
            Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "t0k" } },
        };
        var vars = new VariableContext();
        vars.Environment["base"] = "https://api.test";
        vars.Environment["key"] = "k1";

        var curl = CurlConverter.ToCurl(request, vars);

        Assert.Equal("""
            curl -X POST 'https://api.test/users?x=1' \
              -H 'Content-Type: application/json' \
              -H 'X-Api: k1' \
              -H 'Authorization: Bearer t0k' \
              --data-raw '{"n":"it'\''s"}'
            """.Replace("\r\n", "\n"), curl);

        var back = CurlConverter.Parse(curl);
        Assert.Equal("POST", back.Method);
        Assert.Equal("https://api.test/users?x=1", back.Url);
        Assert.Equal(AuthType.Bearer, back.Auth.Type);
        Assert.Equal("""{"n":"it's"}""", back.Body.Raw);
        Assert.Equal(["Content-Type", "X-Api"], back.Headers.Select(h => h.Key));
    }

    [Fact]
    public void ToCurl_keeps_variables_without_a_context_and_uses_u_for_basic()
    {
        var request = new RequestItem
        {
            Url = "{{base}}/me",
            Auth = new AuthConfig { Type = AuthType.Basic, Values = { [AuthKeys.Username] = "{{user}}", [AuthKeys.Password] = "pw" } },
        };

        Assert.Equal("curl '{{base}}/me' \\\n  -u '{{user}}:pw'", CurlConverter.ToCurl(request));
    }
}
