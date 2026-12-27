using System.Net;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PostFree.Core.Grpc;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Tests.GrpcProto;

namespace PostFree.Core.Tests;

public sealed class GrpcServerFixture : IAsyncLifetime
{
    WebApplication? _app;
    public string Address { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddGrpcReflection();
        _app = builder.Build();
        _app.MapGrpcService<TesterService>();
        _app.MapGrpcReflectionService();
        await _app.StartAsync();
        Address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    sealed class TesterService : Tester.TesterBase
    {
        public override Task<Sample> Echo(Sample request, ServerCallContext context)
        {
            if (request.Text == "boom") throw new RpcException(new Status(StatusCode.InvalidArgument, "boom requested"));
            context.ResponseTrailers.Add("seen-auth", context.RequestHeaders.GetValue("authorization") ?? "");
            context.ResponseTrailers.Add("seen-custom", context.RequestHeaders.GetValue("x-custom") ?? "");
            return Task.FromResult(request);
        }

        public override async Task Count(CountRequest request, IServerStreamWriter<CountReply> responseStream, ServerCallContext context)
        {
            for (var i = 1; i <= request.N; i++) await responseStream.WriteAsync(new CountReply { Value = i });
        }

        public override async Task<CountReply> Sum(IAsyncStreamReader<CountRequest> requestStream, ServerCallContext context)
        {
            var sum = 0;
            await foreach (var r in requestStream.ReadAllAsync()) sum += r.N;
            return new CountReply { Value = sum };
        }

        public override async Task Chat(IAsyncStreamReader<ChatMessage> requestStream, IServerStreamWriter<ChatMessage> responseStream, ServerCallContext context)
        {
            await foreach (var m in requestStream.ReadAllAsync()) await responseStream.WriteAsync(new ChatMessage { Text = "echo:" + m.Text });
        }
    }
}

public sealed class GrpcTests(GrpcServerFixture server) : IClassFixture<GrpcServerFixture>
{
    static readonly string ProtoPath = Path.Combine(AppContext.BaseDirectory, "GrpcTests.proto");
    static readonly GrpcSchema ProtoSchema = GrpcSchema.FromProtoFiles([ProtoPath]);
    readonly VariableContext _vars = new();

    RequestItem Req(string method, string message = "{}") => new()
    {
        Kind = RequestKind.Grpc,
        Url = server.Address,
        Grpc = new GrpcSettings { Service = "pftest.Tester", Method = method, Message = message, Plaintext = true },
    };

    static Sample FullSample() => new()
    {
        Text = "hi", Num = -7, BigNum = 9007199254740993, Data = ByteString.CopyFromUtf8("bytes!"), Color = Color.Green,
        Inner = new Inner { Name = "in", Big = -5 }, Values = { 1, 2, 3 }, Items = { new Inner { Name = "a" }, new Inner { Name = "b", Big = 2 } },
        Counts = { ["x"] = 1, ["y"] = 2 }, ChoiceInner = new Inner { Name = "chosen" },
        When = Timestamp.FromDateTime(new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc)), Ratio = 0.25, Flag = true,
        Tags = { "t1", "t2" }, ById = { [42] = new Inner { Name = "forty-two" } },
    };

    [Fact]
    public async Task Reflection_discovers_services_methods_and_streaming_flags()
    {
        var schema = await GrpcSchema.FromReflectionAsync(Req("Echo"), _vars, TestContext.Current.CancellationToken);

        var svc = Assert.Single(schema.Services);
        Assert.Equal("pftest.Tester", svc.FullName);
        var methods = svc.Methods.ToDictionary(m => m.Name, m => (m.IsClientStreaming, m.IsServerStreaming));
        Assert.Equal((false, false), methods["Echo"]);
        Assert.Equal((false, true), methods["Count"]);
        Assert.Equal((true, false), methods["Sum"]);
        Assert.Equal((true, true), methods["Chat"]);
    }

    [Fact]
    public async Task Collect_ends_a_stream_at_enough_messages_and_completes_a_client_stream()
    {
        var ct = TestContext.Current.CancellationToken;
        var (all, allStopped) = await GrpcSession.CollectAsync(ProtoSchema, Req("Count", """{"n":3}"""), _vars, TimeSpan.FromSeconds(20), 10, ct: ct);
        Assert.Equal((StatusCode.OK, 3, false), (all.Status, all.Messages.Count, allStopped));

        var (some, someStopped) = await GrpcSession.CollectAsync(ProtoSchema, Req("Count", """{"n":100000}"""), _vars, TimeSpan.FromSeconds(20), 5, ct: ct);
        Assert.Equal((5, true), (some.Messages.Count, someStopped));

        var (sum, sumStopped) = await GrpcSession.CollectAsync(ProtoSchema, Req("Sum", """{"n":3} {"n":4}"""), _vars, TimeSpan.FromSeconds(20), 1, ct: ct);
        Assert.Equal((StatusCode.OK, false), (sum.Status, sumStopped));
        Assert.Contains("7", Assert.Single(sum.Messages).Json);
    }

    [Fact]
    public async Task Proto_file_schema_matches_reflection_schema()
    {
        var reflected = await GrpcSchema.FromReflectionAsync(Req("Echo"), _vars, TestContext.Current.CancellationToken);

        var template = ProtoSchema.Template("pftest.Tester", "Echo");

        Assert.Equal(reflected.Template("pftest.Tester", "Echo"), template);
        var json = JsonNode.Parse(template, documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!.AsObject();
        Assert.Equal("0", json["bigNum"]!.GetValue<string>());
        Assert.Equal("COLOR_UNSPECIFIED", json["color"]!.GetValue<string>());
        Assert.Equal("1970-01-01T00:00:00Z", json["when"]!.GetValue<string>());
        Assert.True(json.ContainsKey("choiceText"));
        Assert.False(json.ContainsKey("choiceInner")); // only first oneof member
    }

    [Fact]
    public void Codec_round_trips_against_generated_protobuf_types()
    {
        var md = ProtoSchema.FindMethod("pftest.Tester", "Echo").InputType;
        var sample = FullSample();

        var json = GrpcCodec.Decode(md, sample.ToByteArray());
        var back = Sample.Parser.ParseFrom(GrpcCodec.Encode(md, json));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(JsonFormatter.Default.Format(sample)), JsonNode.Parse(json)), json);
        Assert.Equal(sample, back);
    }

    [Fact]
    public void Codec_accepts_original_names_enum_numbers_and_int64_numbers()
    {
        var md = ProtoSchema.FindMethod("pftest.Tester", "Echo").InputType;

        var s = Sample.Parser.ParseFrom(GrpcCodec.Encode(md,
            """{"big_num": 5, "color": 1, "choice_text": "x", "by_id": {"7": {"name": "n"}}, "values": [], "data": "AQI", "ratio": "NaN"}"""));

        Assert.Equal(5, s.BigNum);
        Assert.Equal(Color.Red, s.Color);
        Assert.Equal("x", s.ChoiceText);
        Assert.Equal("n", s.ById[7].Name);
        Assert.Equal([1, 2], s.Data.ToByteArray());
        Assert.True(double.IsNaN(s.Ratio));
        Assert.Throws<FormatException>(() => GrpcCodec.Encode(md, """{"nope": 1}"""));
    }

    [Fact]
    public async Task Unary_call_sends_message_metadata_and_auth()
    {
        _vars.Environment["who"] = "world";
        var req = Req("Echo", """{"text": "hello {{who}}", "bigNum": "12", "counts": {"a": 3}}""");
        req.Headers.Add(new KeyValue { Key = "X-Custom", Value = "{{who}}" });
        req.Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "tok" } };

        var result = await GrpcSession.InvokeAsync(ProtoSchema, req, _vars, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(StatusCode.OK, result.Status);
        var reply = JsonNode.Parse(Assert.Single(result.Messages).Json)!;
        Assert.Equal("hello world", reply["text"]!.GetValue<string>());
        Assert.Equal("12", reply["bigNum"]!.GetValue<string>());
        Assert.Equal(3, reply["counts"]!["a"]!.GetValue<int>());
        Assert.Contains(KeyValuePair.Create("seen-auth", "Bearer tok"), result.Trailers);
        Assert.Contains(KeyValuePair.Create("seen-custom", "world"), result.Trailers);
    }

    [Fact]
    public async Task Server_streaming_returns_every_message()
    {
        var result = await GrpcSession.InvokeAsync(ProtoSchema, Req("Count", """{"n": 3}"""), _vars, ct: TestContext.Current.CancellationToken);

        Assert.Equal(StatusCode.OK, result.Status);
        Assert.Equal([1, 2, 3], result.Messages.Select(m => JsonNode.Parse(m.Json)!["value"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Client_streaming_sends_each_json_value()
    {
        var result = await GrpcSession.InvokeAsync(ProtoSchema, Req("Sum", "{\"n\": 1}\n{\"n\": 2}\n{\"n\": 4}"), _vars, ct: TestContext.Current.CancellationToken);

        Assert.Equal(7, JsonNode.Parse(Assert.Single(result.Messages).Json)!["value"]!.GetValue<int>());
    }

    [Fact]
    public async Task Bidi_exchanges_messages_interactively()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = await GrpcSession.StartAsync(ProtoSchema, Req("Chat", ""), _vars, ct: ct);
        await using var reader = session.ReadAllAsync(ct).GetAsyncEnumerator(ct);

        await session.SendAsync("""{"text": "a"}""", ct);
        Assert.True(await reader.MoveNextAsync());
        var first = reader.Current.Json;
        await session.SendAsync("""{"text": "b"}""", ct);
        Assert.True(await reader.MoveNextAsync());
        await session.CompleteAsync();
        var result = await session.ResultAsync(ct);

        Assert.Contains("echo:a", first);
        Assert.Contains("echo:b", reader.Current.Json);
        Assert.Equal(StatusCode.OK, result.Status);
        Assert.Equal(2, result.Messages.Count);
    }

    [Fact]
    public async Task Error_status_is_surfaced()
    {
        var result = await GrpcSession.InvokeAsync(ProtoSchema, Req("Echo", """{"text": "boom"}"""), _vars, ct: TestContext.Current.CancellationToken);

        Assert.Equal(StatusCode.InvalidArgument, result.Status);
        Assert.Equal("boom requested", result.Detail);
        Assert.Empty(result.Messages);
    }
}
