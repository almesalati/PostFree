using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Scripting;

public sealed record TestResult(string Name, bool Passed, string? Error);

public sealed record RunResult(
    RequestItem Request,
    ResponseData? Response,
    IReadOnlyList<TestResult> Tests,
    IReadOnlyList<string> Console,
    string? Error);

/// <summary>Runs one Http/GraphQL request end-to-end: pre-request scripts (collection → folders → request), send, test scripts.</summary>
public sealed class RequestRunner(HttpEngine engine)
{
    // ponytail: stub without scripts; the scripting work replaces the body.
    public async Task<RunResult> RunAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        try
        {
            var response = await engine.SendAsync(request, vars, ct);
            return new RunResult(request, response, [], [], null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException)
        {
            return new RunResult(request, null, [], [], ex.Message);
        }
    }
}
