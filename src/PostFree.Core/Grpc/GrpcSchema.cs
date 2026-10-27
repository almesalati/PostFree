extern alias pbnet;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Reflection.V1Alpha;
using PostFree.Core.Http;
using PostFree.Core.Model;
using ProtoSet = pbnet::Google.Protobuf.Reflection.FileDescriptorSet;

namespace PostFree.Core.Grpc;

/// <summary>Services/messages of a gRPC server, from server reflection or .proto files.</summary>
public sealed class GrpcSchema
{
    GrpcSchema(IReadOnlyList<FileDescriptor> files)
    {
        Files = files;
        Services = [.. files.SelectMany(f => f.Services).Where(s => !s.FullName.StartsWith("grpc.reflection.", StringComparison.Ordinal))];
    }

    public IReadOnlyList<FileDescriptor> Files { get; }
    /// <summary>Each has <c>Methods</c> with <c>IsClientStreaming</c>/<c>IsServerStreaming</c>.</summary>
    public IReadOnlyList<ServiceDescriptor> Services { get; }

    public MethodDescriptor FindMethod(string service, string method) =>
        Services.FirstOrDefault(s => s.FullName == service)?.FindMethodByName(method)
        ?? throw new KeyNotFoundException($"gRPC method {service}/{method} not found.");

    /// <summary>Input message JSON with all fields at their defaults, to pre-fill the editor (<see cref="GrpcTemplate.Skeleton"/>).</summary>
    public string Template(string service, string method) => GrpcTemplate.Skeleton(FindMethod(service, method).InputType);

    /// <summary>Reflection or proto files, per <see cref="GrpcSettings.UseReflection"/>.</summary>
    /// <param name="baseDir">Resolves relative <see cref="GrpcSettings.ProtoFiles"/> and <see cref="GrpcSettings.ImportPaths"/> (the workspace root).</param>
    /// <param name="options">Proxy and certificate defaults for reflection (<see cref="HttpEngine.Options"/>).</param>
    public static async Task<GrpcSchema> LoadAsync(RequestItem req, VariableContext vars, string? baseDir = null, CancellationToken ct = default,
        HttpOptions? options = null)
    {
        var g = req.Grpc ?? throw new ArgumentException("Request has no gRPC settings.", nameof(req));
        return g.UseReflection
            ? await FromReflectionAsync(req, vars, ct, options).ConfigureAwait(false)
            : FromProtoFiles(g.ProtoFiles.Select(p => Path.Combine(baseDir ?? "", vars.Resolve(p))),
                (g.ImportPaths ?? []).Select(p => Path.Combine(baseDir ?? "", vars.Resolve(p))));
    }

    /// <summary>Parses .proto files; imports resolve against <paramref name="importPaths"/>, then each file's directory; google/protobuf/* are built in.</summary>
    public static GrpcSchema FromProtoFiles(IEnumerable<string> paths, IEnumerable<string>? importPaths = null)
    {
        var set = new ProtoSet();
        foreach (var dir in importPaths ?? [])
        {
            var full = Path.GetFullPath(dir);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Proto import path not found: {full}");
            set.AddImportPath(full);
        }
        foreach (var path in paths)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new FileNotFoundException("Proto file not found.", full);
            set.AddImportPath(Path.GetDirectoryName(full)!);
            set.Add(Path.GetFileName(full), true);
        }
        set.Process();
        var errors = set.GetErrors().Where(e => e.IsError).ToList();
        if (errors.Count > 0) throw new FormatException(string.Join(Environment.NewLine, errors));

        using var ms = new MemoryStream();
        set.Serialize(ProtoSet.Serializer, ms, true);
        return Build(FileDescriptorSet.Parser.ParseFrom(ms.ToArray()).File);
    }

    public static async Task<GrpcSchema> FromReflectionAsync(RequestItem req, VariableContext vars, CancellationToken ct = default,
        HttpOptions? options = null)
    {
        using var channel = GrpcSession.CreateChannel(req, vars, options);
        var opts = new CallOptions(GrpcSession.CreateMetadata(req, vars), cancellationToken: ct);
        try { return Build(await ReflectAsync(channel.CreateCallInvoker(), opts, "grpc.reflection.v1.ServerReflection").ConfigureAwait(false)); }
        catch (RpcException e) when (e.StatusCode == StatusCode.Unimplemented)
        {
            return Build(await ReflectAsync(channel.CreateCallInvoker(), opts, "grpc.reflection.v1alpha.ServerReflection").ConfigureAwait(false));
        }
    }

    // v1 and v1alpha are wire-identical, so the v1alpha messages serve both.
    static async Task<List<FileDescriptorProto>> ReflectAsync(CallInvoker invoker, CallOptions opts, string service)
    {
        var method = new Method<ServerReflectionRequest, ServerReflectionResponse>(MethodType.DuplexStreaming, service, "ServerReflectionInfo",
            Marshallers.Create((ServerReflectionRequest r) => r.ToByteArray(), ServerReflectionRequest.Parser.ParseFrom),
            Marshallers.Create((ServerReflectionResponse r) => r.ToByteArray(), ServerReflectionResponse.Parser.ParseFrom));
        using var call = invoker.AsyncDuplexStreamingCall(method, null, opts);

        async Task<ServerReflectionResponse> Ask(ServerReflectionRequest request)
        {
            await call.RequestStream.WriteAsync(request, opts.CancellationToken).ConfigureAwait(false);
            if (!await call.ResponseStream.MoveNext(opts.CancellationToken).ConfigureAwait(false)) throw new RpcException(call.GetStatus());
            var res = call.ResponseStream.Current;
            return res.ErrorResponse is { } err ? throw new InvalidOperationException($"Server reflection: {err.ErrorMessage}") : res;
        }

        var files = new Dictionary<string, FileDescriptorProto>();
        void Add(ServerReflectionResponse res)
        {
            foreach (var bytes in res.FileDescriptorResponse.FileDescriptorProto)
                if (FileDescriptorProto.Parser.ParseFrom(bytes) is var p) files.TryAdd(p.Name, p);
        }

        var services = (await Ask(new() { ListServices = "" }).ConfigureAwait(false)).ListServicesResponse.Service
            .Select(s => s.Name).Where(n => !n.StartsWith("grpc.reflection.", StringComparison.Ordinal)).ToList();
        foreach (var s in services) Add(await Ask(new() { FileContainingSymbol = s }).ConfigureAwait(false));
        while (files.Values.SelectMany(f => f.Dependency).FirstOrDefault(d => !files.ContainsKey(d)) is { } missing)
        {
            Add(await Ask(new() { FileByFilename = missing }).ConfigureAwait(false));
            if (!files.ContainsKey(missing)) throw new InvalidOperationException($"Server reflection did not return '{missing}'.");
        }
        await call.RequestStream.CompleteAsync().ConfigureAwait(false);
        return [.. files.Values];
    }

    /// <summary>Both sources converge here: dependency-ordered FileDescriptorProtos → Google.Protobuf descriptors.</summary>
    static GrpcSchema Build(IEnumerable<FileDescriptorProto> protos)
    {
        var byName = new Dictionary<string, FileDescriptorProto>();
        foreach (var p in protos) byName.TryAdd(p.Name, p);
        var ordered = new List<ByteString>();
        var seen = new HashSet<string>();
        void Visit(string name)
        {
            if (!seen.Add(name)) return;
            var p = byName.GetValueOrDefault(name) ?? throw new InvalidOperationException($"Missing proto dependency '{name}'.");
            foreach (var d in p.Dependency) Visit(d);
            ordered.Add(p.ToByteString());
        }
        foreach (var name in byName.Keys) Visit(name);
        return new(FileDescriptor.BuildFromByteStrings(ordered));
    }
}
