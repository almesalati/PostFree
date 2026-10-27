namespace PostFree.Desktop.Shortcuts;

// Bound in Views/GrpcView.axaml (Ctrl+Space: Views/GrpcCompletion.cs).
public static partial class AppShortcuts
{
    const string GrpcArea = "gRPC";

    public static readonly Shortcut[] Grpc =
    [
        new("Ctrl+Enter", "Invoke the method; on an open client / bidi stream, send the composer's message", GrpcArea),
        new("Ctrl+Shift+Enter", "End the request stream", GrpcArea),
        new("Esc", "Cancel the call", GrpcArea),
        new("Ctrl+Space", "Message fields and enum values at the caret", GrpcArea),
        new("Ctrl+Shift+G", "Copy the call as grpcurl", GrpcArea),
    ];
}
