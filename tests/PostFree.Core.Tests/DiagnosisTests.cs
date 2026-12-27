using PostFree.Core.Http;

namespace PostFree.Core.Tests;

public class DiagnosisTests
{
    static ResponseData Response(int status, string? url = "https://api.test/x", (string, string)[]? sent = null, (string, string)[]? headers = null, string? contentType = null, string? body = null) =>
        new(status, "", [.. (headers ?? []).Select(h => KeyValuePair.Create(h.Item1, h.Item2))], [], TimeSpan.Zero, contentType)
        {
            RequestUrl = url,
            SentHeaders = [.. (sent ?? []).Select(h => KeyValuePair.Create(h.Item1, h.Item2))],
            SentBody = body,
        };

    [Theory]
    [InlineData("No connection could be made because the target machine actively refused it. (localhost:5000)", "Nothing is listening")]
    [InlineData("Connection refused (api.test:443)", "Nothing is listening")]
    [InlineData("No such host is known. (nope.test:443)", "doesn't resolve")]
    [InlineData("The SSL connection could not be established: The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot", "isn't trusted")]
    [InlineData("Request timed out after 30 s, body download included (Preferences → Requests → Request timeout).", "in time")]
    [InlineData("Invalid URI: The hostname could not be parsed. {{baseUrl}}/users", "{{variable}}")]
    public void Common_errors_get_a_hint(string error, string expected) => Assert.Contains(expected, Diagnosis.ForError(error));

    [Fact]
    public void Unknown_errors_get_none() => Assert.Null(Diagnosis.ForError("Something odd"));

    [Fact]
    public void Unresolved_variables_are_found_once_each_across_url_headers_and_body()
    {
        var r = Response(404, "{{baseUrl}}/users/{{id}}", sent: [("Authorization", "Bearer {{token}}"), ("X-Id", "{{id}}")], body: "{\"a\":\"{{ missing }}\"}");
        Assert.Equal(["baseUrl", "id", "token", "missing"], Diagnosis.UnresolvedVariables(r));
        // Unresolved variables explain more than the status does.
        Assert.StartsWith("Not resolved: {{baseUrl}}, {{id}}", Diagnosis.ForResponse(r));
    }

    [Fact]
    public void Status_hints_use_the_response_headers()
    {
        Assert.Contains("GET, POST", Diagnosis.ForResponse(Response(405, headers: [("Allow", "GET, POST")])));
        Assert.Contains("retry after 30 s", Diagnosis.ForResponse(Response(429, headers: [("Retry-After", "30")])));
        Assert.Null(Diagnosis.ForResponse(Response(200)));
    }

    [Fact]
    public void Html_when_json_was_asked_for_is_flagged() =>
        Assert.Contains("got HTML", Diagnosis.ForResponse(Response(200, sent: [("Accept", "application/json")], contentType: "text/html; charset=utf-8")));
}
