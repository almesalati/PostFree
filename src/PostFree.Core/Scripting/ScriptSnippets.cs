using PostFree.Core.Model;

namespace PostFree.Core.Scripting;

/// <summary>
/// One ready-made script fragment. <paramref name="Body"/> marks the caret with <c>$0</c>; <paramref name="PostOnly"/> snippets need
/// the response, <paramref name="PreOnly"/> ones act before the send; <paramref name="PreBoost"/> ranks it first in pre-request completion.
/// </summary>
public sealed record ScriptSnippet(string Category, string Label, string Body, string Doc, bool PostOnly = false, bool PreBoost = false,
    bool PreOnly = false);

/// <summary>
/// The script snippets, by category: offered by completion (<see cref="ScriptCompletions"/>) and the Scripts tab's Snippets menu.
/// Every body uses only the documented <c>pf</c> API, so it runs as inserted (the Core tests run each one).
/// </summary>
public static class ScriptSnippets
{
    public const string Tests = "Tests", Variables = "Variables", Request = "Request", Flow = "Flow", Other = "Requests and output";

    public static IReadOnlyList<ScriptSnippet> All { get; } =
    [
        // ---- Tests (post-response) ----
        new(Tests, "test status is 200", """
            pf.test("Status code is 200", () => {
                pf.response.to.have.status(200);
            });$0
            """, "A test asserting a 200 status.", PostOnly: true),
        new(Tests, "test status is 2xx", """
            pf.test("Request succeeded", () => {
                pf.response.to.be.success;
            });$0
            """, "A test asserting any 2xx status.", PostOnly: true),
        new(Tests, "test status is one of", """
            pf.test("Status is 200 or 201", () => {
                pf.expect(pf.response.code).to.be.oneOf([200, 201]);
            });$0
            """, "A test asserting the status is one of a list.", PostOnly: true),
        new(Tests, "test response time", """
            pf.test("Responds within 500 ms", () => {
                pf.expect(pf.response.responseTime).to.be.below(500);
            });$0
            """, "A test asserting a response-time budget.", PostOnly: true),
        new(Tests, "test body is JSON", """
            pf.test("Body is JSON", () => {
                pf.response.to.be.json;
            });$0
            """, "A test asserting the body parses as JSON.", PostOnly: true),
        new(Tests, "test content type", """
            pf.test("Content-Type is JSON", () => {
                pf.expect(pf.response.headers.get("Content-Type")).to.include("application/json");
            });$0
            """, "A test asserting the Content-Type header.", PostOnly: true),
        new(Tests, "test header value", """
            pf.test("Has header", () => {
                pf.response.to.have.header("$0");
            });
            """, "A test asserting a response header (pass a second argument to check its value).", PostOnly: true),
        new(Tests, "test body has property", """
            pf.test("Body has property", () => {
                pf.expect(pf.response.json()).to.have.property("$0");
            });
            """, "A test asserting a property of the JSON body.", PostOnly: true),
        new(Tests, "test JSON value", """
            pf.test("Value is correct", () => {
                pf.response.to.have.jsonBody("$0", "expected");
            });
            """, "A test asserting the value at a path of the JSON body, such as data.items[0].id.", PostOnly: true),
        new(Tests, "test body contains text", """
            pf.test("Body contains text", () => {
                pf.expect(pf.response.text()).to.include("$0");
            });
            """, "A test asserting the body contains a string.", PostOnly: true),
        new(Tests, "test JSON schema", """
            const schema = {
                type: "object",
                required: ["id"],
                properties: {
                    id: { type: "integer" },
                    name: { type: "string" },
                },
            };
            pf.test("Body matches the schema", () => {
                pf.response.to.have.jsonSchema(schema);
            });$0
            """, "A test validating the JSON body against a JSON Schema; a failure names the paths.", PostOnly: true),
        new(Tests, "test every item in a list", """
            pf.test("Every item has an id", () => {
                const items = pf.response.json()$0;
                pf.expect(items).to.be.an("array").that.is.not.empty;
                items.forEach(item => pf.expect(item).to.have.property("id"));
            });
            """, "A test checking each element of a JSON array.", PostOnly: true),
        new(Tests, "test object keys", """
            pf.test("Has the expected keys", () => {
                pf.expect(pf.response.json()).to.include.keys($0);
            });
            """, "A test asserting the JSON body has these keys.", PostOnly: true),
        new(Tests, "test error response", """
            pf.test("Rejects the request", () => {
                pf.response.to.be.clientError;
                pf.response.to.have.jsonBody("$0");
            });
            """, "A test for a negative case: a 4xx status with an error body.", PostOnly: true),

        // ---- Variables ----
        new(Variables, "get variable", """const value = pf.variables.get("$0");""", "Reads a variable from the narrowest scope that has it."),
        new(Variables, "set environment variable", """pf.environment.set("$0", "value");""", "Sets a variable of the active environment."),
        new(Variables, "set collection variable", """pf.collectionVariables.set("$0", "value");""", "Sets a collection variable for this send or run."),
        new(Variables, "set global variable", """pf.globals.set("$0", "value");""", "Sets a global variable for this send or run."),
        new(Variables, "unset variable", """pf.environment.unset("$0");""", "Removes a variable from the active environment."),
        new(Variables, "save token to environment", """pf.environment.set("token", pf.response.json()$0);""",
            "Stores a value of the JSON body in the active environment.", PostOnly: true),
        new(Variables, "save response header", """pf.environment.set("$0", pf.response.headers.get("Location"));""",
            "Stores a response header in the active environment.", PostOnly: true),
        new(Variables, "resolve variables in text", """const text = pf.variables.replaceIn("{{baseUrl}}/$0");""",
            "Resolves {{variables}} and dynamic variables in a string."),

        // ---- Request (pre-request) ----
        new(Request, "set header", """pf.request.headers.upsert({ key: "$0", value: "" });""", "Adds or replaces a request header.", PreBoost: true),
        new(Request, "remove header", """pf.request.headers.remove("$0");""", "Removes a request header.", PreBoost: true),
        new(Request, "set query parameter", """pf.request.url.query.upsert({ key: "$0", value: "" });""", "Adds or replaces a query parameter.", PreBoost: true),
        new(Request, "bearer token from environment", """pf.request.auth.use("bearer", { token: pf.environment.get("token")$0 });""",
            "Sends the environment's token as a Bearer token.", PreBoost: true),
        new(Request, "basic auth header", """
            const credentials = btoa(pf.environment.get("username") + ":" + pf.environment.get("password"));
            pf.request.headers.upsert({ key: "Authorization", value: "Basic " + credentials });$0
            """, "Builds a Basic Authorization header from environment variables.", PreBoost: true),
        new(Request, "timestamp and request id headers", """
            pf.request.headers.upsert({ key: "X-Timestamp", value: String(Date.now()) });
            pf.request.headers.upsert({ key: "X-Request-Id", value: pf.crypto.uuid() });$0
            """, "Adds a millisecond timestamp and a random request id.", PreBoost: true),
        new(Request, "HMAC signature header", """
            const timestamp = String(Math.floor(Date.now() / 1000));
            const payload = timestamp + "." + (pf.request.body.raw || "");
            const signature = pf.crypto.hmac("sha256", pf.environment.get("apiSecret"), payload, "hex");
            pf.request.headers.upsert({ key: "X-Timestamp", value: timestamp });
            pf.request.headers.upsert({ key: "X-Signature", value: signature });$0
            """, "Signs the body with HMAC-SHA256 and a timestamp, a common webhook and API signing scheme.", PreBoost: true),
        new(Request, "set JSON body", """
            pf.request.body.update(JSON.stringify({ $0 }));
            pf.request.headers.upsert({ key: "Content-Type", value: "application/json" });
            """, "Replaces the body with JSON built in the script.", PreBoost: true),
        new(Request, "fetch token when missing", """
            if (!pf.environment.get("token")) {
                pf.sendRequest({
                    url: pf.variables.replaceIn("{{baseUrl}}/auth/token"),
                    method: "POST",
                    header: { "Content-Type": "application/json" },
                    body: { mode: "raw", raw: JSON.stringify({ clientId: pf.environment.get("clientId"), clientSecret: pf.environment.get("clientSecret") }) },
                }, (err, res) => {
                    if (err) { console.error(err.message); return; }
                    pf.environment.set("token", res.json().access_token);
                });
            }$0
            """, "Gets an access token before the send when the environment has none.", PreBoost: true),

        // ---- Flow ----
        new(Flow, "wait", """pf.sleep(1000);$0""", "Waits a second (counts toward the script timeout)."),
        new(Flow, "poll until ready", """
            for (let i = 0; i < 5; i++) {
                const res = await pf.sendRequest(pf.variables.replaceIn("{{baseUrl}}/$0"));
                if (res.code === 200) break;
                pf.sleep(1000);
            }
            """, "Asks another endpoint until it answers 200, five times at most."),
        new(Flow, "skip request when not configured", """
            if (!pf.environment.get("$0")) {
                console.warn("Skipped: the variable isn't set.");
                pf.execution.skipRequest();
            }
            """, "Doesn't send the request when a variable is missing.", PreBoost: true, PreOnly: true),
        new(Flow, "run a request next", """pf.execution.setNextRequest("$0");""", "Collection runs: runs the named request next."),
        new(Flow, "stop the collection run", """pf.execution.setNextRequest(null);$0""", "Collection runs: stops after this request."),
        new(Flow, "only on the first iteration", """
            if (pf.info.iteration === 0) {
                $0
            }
            """, "Collection runs: runs code once, on the first iteration."),

        // ---- Requests and output ----
        new(Other, "sendRequest", """
            pf.sendRequest({
                url: "$0",
                method: "GET",
                header: { Accept: "application/json" },
            }, (err, res) => {
                if (err) { console.error(err.message); return; }
                console.log(res.code, res.text());
            });
            """, "Sends another request and handles its response."),
        new(Other, "sendRequest POST JSON", """
            pf.sendRequest({
                url: "$0",
                method: "POST",
                header: { "Content-Type": "application/json" },
                body: { mode: "raw", raw: JSON.stringify({}) },
            })
                .then(res => console.log(res.code, res.text()))
                .catch(err => console.error(err.message));
            """, "Posts JSON to another endpoint and reads the reply through the returned promise."),
        new(Other, "await a request", """
            const res = await pf.sendRequest(pf.variables.replaceIn("{{baseUrl}}/$0"));
            console.log(res.code, res.text());
            """, "Sends another request and waits for its response."),
        new(Other, "log the cookies", """console.log(pf.cookies.toObject());$0""", "Writes the cookies of the request's URL to the Console tab."),
        new(Other, "log the response", """console.log(pf.response.code, pf.response.json());$0""", "Writes the status and JSON body to the Console tab.", PostOnly: true),
        new(Other, "visualize as a table", """
            const rows = pf.response.json()$0;
            pf.visualizer.set(`
                <table>
                    <tr><th>Id</th><th>Name</th></tr>
                    {{#each rows}}<tr><td>{{id}}</td><td>{{name}}</td></tr>{{/each}}
                </table>`, { rows });
            """, "Shows a JSON array as a table in the response's Visualize view.", PostOnly: true),
    ];

    /// <summary>The snippets <paramref name="stage"/> can run.</summary>
    public static IEnumerable<ScriptSnippet> For(ScriptStage stage) => All.Where(s => stage == ScriptStage.PostResponse ? !s.PreOnly : !s.PostOnly);

    /// <summary>The text to insert at a line indented with <paramref name="indent"/>, and where the caret goes in it.</summary>
    public static (string Text, int Caret) Expand(ScriptSnippet s, string indent)
    {
        var body = s.Body.ReplaceLineEndings("\n").Replace("\n", "\n" + indent, StringComparison.Ordinal);
        var caret = body.IndexOf("$0", StringComparison.Ordinal);
        return caret < 0 ? (body, body.Length) : (body.Remove(caret, 2), caret);
    }
}
