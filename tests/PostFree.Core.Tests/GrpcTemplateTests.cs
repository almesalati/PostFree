using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf.Reflection;
using Grpc.Core;
using PostFree.Core.Grpc;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class GrpcTemplateTests
{
    const string Proto = """
        syntax = "proto3";
        package tpl;

        service Shop {
          rpc Order (OrderRequest) returns (Node);
        }

        enum Size {
          SIZE_SMALL = 0;
          SIZE_LARGE = 1;
        }

        message Item {
          string sku = 1;
          Size size = 2;
        }

        // An order to place.
        message OrderRequest {
          // Customer name.
          string name = 1;
          int64 total = 2;
          Item main = 3;
          repeated Item items = 4;
          repeated string tags = 5;
          map<string, int32> counts = 6;
          oneof pay {
            string card = 7;
            Item voucher = 8;
          }
          bool gift = 9;
          Node tree = 10;
        }

        message Node {
          string id = 1;
          Node next = 2;
          repeated Node children = 3;
        }
        """;

    static readonly MessageDescriptor Order = LoadOrder();

    static MessageDescriptor LoadOrder()
    {
        var dir = Directory.CreateTempSubdirectory("pf-grpc-tpl").FullName;
        var path = Path.Combine(dir, "shop.proto");
        File.WriteAllText(path, Proto);
        return GrpcSchema.FromProtoFiles([path]).FindMethod("tpl.Shop", "Order").InputType;
    }

    static readonly JsonDocumentOptions Comments = new() { CommentHandling = JsonCommentHandling.Skip };

    [Fact]
    public void Skeleton_fills_nested_repeated_enum_oneof_and_caps_recursion()
    {
        var text = GrpcTemplate.Skeleton(Order);
        var json = JsonNode.Parse(text, documentOptions: Comments)!.AsObject();

        Assert.Equal("", json["name"]!.GetValue<string>());
        Assert.Equal("0", json["total"]!.GetValue<string>());
        Assert.Equal("SIZE_SMALL", json["main"]!["size"]!.GetValue<string>());
        Assert.Single(json["items"]!.AsArray());
        Assert.Equal("", json["items"]![0]!["sku"]!.GetValue<string>());
        Assert.Equal("", json["tags"]![0]!.GetValue<string>());
        Assert.Empty(json["counts"]!.AsObject());
        Assert.False(json["gift"]!.GetValue<bool>());
        // oneof: first member, the others named in a comment.
        Assert.True(json.ContainsKey("card"));
        Assert.False(json.ContainsKey("voucher"));
        Assert.Contains("oneof pay: card | voucher", text);
        // Recursion: Node expands once; Node inside Node stops.
        Assert.Equal("", json["tree"]!["id"]!.GetValue<string>());
        Assert.Null(json["tree"]!["next"]);
        Assert.Empty(json["tree"]!["children"]!.AsArray());
        // What the template produces passes its own validation.
        Assert.Empty(GrpcTemplate.Validate(Order, text));
    }

    static (GrpcCompletion Result, string Text) CompleteAt(string marked)
    {
        var caret = marked.IndexOf('|');
        var text = marked.Remove(caret, 1);
        return (GrpcTemplate.Complete(Order, text, caret), text);
    }

    static string[] Labels(GrpcCompletion c) => [.. c.Items.Select(i => i.Label)];

    [Fact]
    public void Completion_follows_the_message_path_at_the_caret()
    {
        // Root keys, minus the ones already present and the rest of a used oneof.
        var (root, _) = CompleteAt("""{"name": "x", "card": "c", |}""");
        Assert.Equal(["total", "main", "items", "tags", "counts", "gift", "tree"], Labels(root));

        // Nested message.
        Assert.Equal(["sku", "size"], Labels(CompleteAt("""{"main": {|}}""").Result));
        // Inside a repeated message's element, partially typed in a string (the insert closes the string).
        var (nested, _) = CompleteAt("""{"items": [{"sku": "a"}, {"s|"}]}""");
        Assert.True(nested.InString);
        Assert.Equal(["sku", "size"], Labels(nested));
        Assert.Equal("size\": \"SIZE_SMALL\"", nested.Items[1].Insert);
        // Recursive types keep resolving.
        Assert.Equal(["id", "next", "children"], Labels(CompleteAt("""{"tree": {"children": [{"next": {|""").Result));

        // Enum values in value position, filtered by what is typed.
        var (sizes, text) = CompleteAt("""{"main": {"size": "SIZE_L|"}}""");
        Assert.Equal("SIZE_LARGE", sizes.Items[0].Label); // prefix matches first, then fuzzy ones
        Assert.Equal("SIZE_L", text[sizes.Start..(sizes.Start + 6)]);
        Assert.Equal(["true", "false"], Labels(CompleteAt("""{"gift": |""").Result));

        // Bare word key gets quotes and a value placeholder with the caret inside the string.
        var (bare, _) = CompleteAt("""{na|""");
        var name = Assert.Single(bare.Items);
        Assert.Equal("\"name\": \"\"", name.Insert);
        Assert.Equal(name.Insert.Length - 1, name.Caret);
        Assert.Equal("string name = 1", name.Signature);

        // Second stream message, comments and variables are skipped; nothing inside comments.
        Assert.Equal(["sku", "size"], Labels(CompleteAt("{\"name\": \"{{n}}\"}\n// next\n{\"main\": {|").Result));
        Assert.Empty(CompleteAt("""{ /* na| */ }""").Result.Items);
    }

    [Fact]
    public void Validation_lists_unknown_fields_and_wrong_types_by_path()
    {
        var errors = GrpcTemplate.Validate(Order, """
            {"name": 5, "bogus": 1, "total": "12", "items": [{"sku": "a"}, {"size": "HUGE"}], "tags": "x",
             "counts": {"a": 1.5}, "gift": "yes", "main": {"sku": "ok"}}
            """);

        Assert.Equal(
        [
            "$.name: expected string, got 5",
            "$.bogus: unknown field in OrderRequest",
            "$.items[1].size: expected one of SIZE_SMALL, SIZE_LARGE, got \"HUGE\"",
            "$.tags: expected an array, got \"x\"",
            "$.counts.a: expected int32, got 1.5",
            "$.gift: expected bool, got \"yes\"",
        ], errors);
        Assert.StartsWith("Invalid JSON", Assert.Single(GrpcTemplate.Validate(Order, "{\"name\": ")));
        Assert.Equal(["$[1].nope: unknown field in OrderRequest"], GrpcTemplate.Validate(Order, "{}\n{\"nope\": 1}"));
    }

    [Fact]
    public void Describe_lists_reachable_types_with_labels_and_comments()
    {
        var docs = GrpcTemplate.Describe(Order);

        Assert.Equal(["tpl.OrderRequest", "tpl.Item", "tpl.Node"], docs.Select(d => d.Name));
        var fields = docs[0].Fields.ToDictionary(f => f.Name);
        Assert.Equal("repeated Item", fields["items"].Type);
        Assert.Equal("map<string, int32>", fields["counts"].Type);
        Assert.Contains("oneof pay", fields["voucher"].Doc);
        Assert.Contains("SIZE_LARGE", docs[1].Fields[1].Doc);
    }

    [Fact]
    public void Status_text_is_the_canonical_name_and_number()
    {
        Assert.Equal("OK 0", GrpcSession.StatusText(StatusCode.OK));
        Assert.Equal("NOT_FOUND 5", GrpcSession.StatusText(StatusCode.NotFound));
        Assert.Equal("DEADLINE_EXCEEDED 4", GrpcSession.StatusText(StatusCode.DeadlineExceeded));
    }

    [Fact]
    public void Grpcurl_command_resolves_variables_metadata_and_flags()
    {
        var vars = new VariableContext();
        vars.Environment["host"] = "localhost:5001";
        var req = new RequestItem
        {
            Kind = RequestKind.Grpc,
            Url = "http://{{host}}",
            Headers = [new() { Key = "x-request-id", Value = "abc" }, new() { Key = "off", Value = "1", Enabled = false }],
            Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "t0k" } },
            Grpc = new() { Service = "tpl.Shop", Method = "Order", Message = """{"name": "it's"}""", TimeoutSeconds = 5 },
        };

        Assert.Equal(
            """grpcurl -plaintext -max-time 5 -H 'x-request-id: abc' -H 'authorization: Bearer t0k' -d '{"name": "it'\''s"}' localhost:5001 tpl.Shop/Order""",
            GrpcSession.Grpcurl(req, vars));

        req.Url = "https://api.example.com";
        req.Headers = [];
        req.Auth = new AuthConfig { Type = AuthType.None };
        req.Grpc = new() { Service = "tpl.Shop", Method = "Order", Message = "", SkipTlsVerify = true, TimeoutSeconds = 0, UseReflection = false, ProtoFiles = ["protos/shop.proto"] };
        var cmd = GrpcSession.Grpcurl(req, vars, "ws");
        Assert.StartsWith("grpcurl -insecure -import-path ", cmd);
        Assert.Contains(Path.GetFullPath(Path.Combine("ws", "protos")), cmd);
        Assert.EndsWith(" -proto shop.proto api.example.com:443 tpl.Shop/Order", cmd);
    }
}
