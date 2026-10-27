namespace PostFree.Desktop.Shortcuts;

// Bound in Views/GrpcView.axaml (Ctrl+Space: Views/GrpcCompletion.cs).
public static partial class AppShortcuts
{
    const string GrpcArea = "gRPC";

    public static readonly Shortcut GrpcInvoke = new("Ctrl+Enter", "Invoke the method; on an open client / bidi stream, send the composer's message", GrpcArea);
    public static readonly Shortcut GrpcEndStream = new("Ctrl+Shift+Enter", "End the request stream", GrpcArea);
    public static readonly Shortcut GrpcCancel = new("Esc", "Cancel the call", GrpcArea);
    public static readonly Shortcut GrpcCopyAsGrpcurl = new("Ctrl+Shift+G", "Copy the call as grpcurl", GrpcArea);

    public static readonly Shortcut[] Grpc =
    [
        GrpcInvoke,
        GrpcEndStream,
        GrpcCancel,
        // Physical Ctrl on macOS too (Cmd+Space is Spotlight), so it is not a "Ctrl means Cmd" table entry.
        new("Ctrl+Space", "Message fields and enum values at the caret", GrpcArea) { Fixed = true },
        GrpcCopyAsGrpcurl,
    ];
}
