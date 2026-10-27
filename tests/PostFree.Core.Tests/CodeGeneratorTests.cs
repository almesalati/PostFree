using PostFree.Core.CodeGen;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class CodeGeneratorTests
{
    static RequestItem PostJson() => new()
    {
        Method = "POST",
        Url = "{{base}}/users",
        Headers = [new() { Key = "X-Api-Key", Value = "{{key}}" }, new() { Key = "Off", Value = "x", Enabled = false }],
        Body = new RequestBody { Mode = BodyMode.Json, Raw = "{\n  \"name\": \"Ann\"\n}" },
    };

    static VariableContext Vars()
    {
        var vars = new VariableContext();
        vars.Environment["base"] = "https://api.test";
        vars.Environment["key"] = "k1";
        return vars;
    }

    static string Gen(CodeTarget target) => CodeGenerator.Generate(PostJson(), Vars(), target).Replace("\r\n", "\n");

    [Fact]
    public void Curl_post_json()
    {
        Assert.Equal("""
            curl -X POST 'https://api.test/users' \
              -H 'Content-Type: application/json' \
              -H 'X-Api-Key: k1' \
              --data-raw '{
              "name": "Ann"
            }'
            """.Replace("\r\n", "\n"), Gen(CodeTarget.Curl));
    }

    [Fact]
    public void CSharp_post_json()
    {
        Assert.Equal(""""
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(new HttpMethod("POST"), "https://api.test/users");
            request.Headers.TryAddWithoutValidation("X-Api-Key", "k1");
            request.Content = new StringContent("""
                {
                  "name": "Ann"
                }
                """);
            request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json");
            using var response = await client.SendAsync(request);
            Console.WriteLine((int)response.StatusCode);
            Console.WriteLine(await response.Content.ReadAsStringAsync());

            """".Replace("\r\n", "\n"), Gen(CodeTarget.CSharp));
    }

    [Fact]
    public void JavaScript_post_json()
    {
        Assert.Equal("""
            const response = await fetch("https://api.test/users", {
              method: "POST",
              headers: {
                "Content-Type": "application/json",
                "X-Api-Key": "k1",
              },
              body: JSON.stringify({
                "name": "Ann"
              }),
            });
            console.log(response.status);
            console.log(await response.text());

            """.Replace("\r\n", "\n"), Gen(CodeTarget.JavaScript));
    }

    [Fact]
    public void Python_post_json()
    {
        Assert.Equal("""
            import requests

            url = "https://api.test/users"
            headers = {
                "Content-Type": "application/json",
                "X-Api-Key": "k1",
            }
            data = '''{
              "name": "Ann"
            }'''

            response = requests.request("POST", url, headers=headers, data=data)
            print(response.status_code)
            print(response.text)

            """.Replace("\r\n", "\n"), Gen(CodeTarget.Python));
    }

    [Fact]
    public void Go_post_json()
    {
        var code = Gen(CodeTarget.Go);

        Assert.StartsWith("package main\n\nimport (\n\t\"fmt\"\n\t\"io\"\n\t\"net/http\"\n\t\"strings\"\n)\n", code);
        Assert.Contains("\treq, err := http.NewRequest(\"POST\", \"https://api.test/users\", strings.NewReader(`{\n  \"name\": \"Ann\"\n}`))\n", code);
        Assert.Contains("\treq.Header.Add(\"Content-Type\", \"application/json\")\n\treq.Header.Add(\"X-Api-Key\", \"k1\")\n", code);
        Assert.Contains("res, err := http.DefaultClient.Do(req)", code);
    }

    [Fact]
    public void HttPie_post_json()
    {
        Assert.Equal("""
            http POST 'https://api.test/users' \
              'Content-Type:application/json' \
              'X-Api-Key:k1' \
              --raw '{
              "name": "Ann"
            }'
            """.Replace("\r\n", "\n"), Gen(CodeTarget.HttPie));
    }

    [Fact]
    public void Matches_engine_auth_and_body_rules()
    {
        var request = new RequestItem
        {
            Url = "https://x.test/a",
            Kind = RequestKind.GraphQL,
            Body = new RequestBody { Mode = BodyMode.GraphQL, Raw = "{ me { id } }", GraphQLVariables = "{\"a\":1}" },
            Auth = new AuthConfig { Type = AuthType.ApiKey, Values = { [AuthKeys.Key] = "k", [AuthKeys.Value] = "v", [AuthKeys.In] = "query" } },
        };

        var curl = CodeGenerator.Generate(request, null, CodeTarget.Curl);

        Assert.Contains("-X POST 'https://x.test/a?k=v'", curl);
        Assert.Contains("--data-raw '{\"query\":\"{ me { id } }\",\"variables\":{\"a\":1}}'", curl);
        Assert.Contains("-H 'Content-Type: application/json'", curl);
    }

    [Fact]
    public void Form_bodies_use_native_encoders()
    {
        var request = new RequestItem
        {
            Method = "POST",
            Url = "https://x.test/f",
            Body = new RequestBody
            {
                Mode = BodyMode.FormData,
                Form = [new() { Key = "a", Value = "1" }, new() { Key = "f", Value = "C:/x/y.png", IsFile = true }],
            },
        };

        Assert.Contains("-F 'f=@C:/x/y.png'", CodeGenerator.Generate(request, null, CodeTarget.Curl));
        Assert.Contains("form.Add(new StreamContent(File.OpenRead(\"C:/x/y.png\")), \"f\", \"y.png\");", CodeGenerator.Generate(request, null, CodeTarget.CSharp));
        Assert.Contains("(\"a\", (None, \"1\")),", CodeGenerator.Generate(request, null, CodeTarget.Python));
        Assert.Contains("writer.FormDataContentType()", CodeGenerator.Generate(request, null, CodeTarget.Go));
        Assert.Contains("'f@C:/x/y.png'", CodeGenerator.Generate(request, null, CodeTarget.HttPie));
    }
}
