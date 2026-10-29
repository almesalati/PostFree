using System.Globalization;

namespace PostFree.Core.Tools;

/// <summary>An HTTP status code. <see cref="Official"/> false marks a vendor code (nginx, Cloudflare, IIS) outside the IANA registry.</summary>
public sealed record HttpStatusInfo(int Code, string Name, string Meaning, string Spec, string Use, bool Official = true);

/// <summary>An HTTP header: who sends it (Request, Response or Both), what it does, an example, its spec and any security note.</summary>
public sealed record HttpHeaderInfo(string Name, string Direction, string Description, string Example, string Spec, string Security = "");

/// <summary>Offline HTTP reference data: status codes, headers and MIME types, plus search helpers.</summary>
public static class HttpReference
{
    const string S = "RFC 9110 §15.";

    public static IReadOnlyList<HttpStatusInfo> Statuses { get; } =
    [
        new(100, "Continue", "The headers were received; the client may send the body.", S + "2.1", "Answer Expect: 100-continue before a large upload."),
        new(101, "Switching Protocols", "The server switches to the protocol named in Upgrade.", S + "2.2", "Upgrading to WebSocket or h2c."),
        new(102, "Processing", "WebDAV: still working on the request (deprecated).", "RFC 2518", "Avoid; use 202 with a status URL."),
        new(103, "Early Hints", "Preliminary headers (Link preload/preconnect) before the final response.", "RFC 8297", "Let the browser preload assets while the page renders."),
        new(200, "OK", "Success; the body is the result.", S + "3.1", "Default success for GET, and for POST/PUT returning a body."),
        new(201, "Created", "A new resource was created.", S + "3.2", "POST/PUT that creates; send Location with its URL."),
        new(202, "Accepted", "Accepted for processing, not done yet.", S + "3.3", "Queued or async work; return a URL to poll."),
        new(203, "Non-Authoritative Information", "A transforming proxy changed the origin's 200 response.", S + "3.4", "Rare; proxies only."),
        new(204, "No Content", "Success with no body.", S + "3.5", "DELETE, PUT/PATCH without a returned body, CORS preflights."),
        new(205, "Reset Content", "Success; the client should reset the view that sent the request.", S + "3.6", "Clearing a submitted form."),
        new(206, "Partial Content", "The body is the requested byte range(s).", S + "3.7", "Answering Range requests (resumable downloads, video seeking)."),
        new(207, "Multi-Status", "WebDAV: an XML body with a status per resource.", "RFC 4918", "Batch operations with mixed results."),
        new(208, "Already Reported", "WebDAV: members already listed earlier in this 207.", "RFC 5842", "WebDAV bindings only."),
        new(226, "IM Used", "A delta encoding (instance manipulation) was applied.", "RFC 3229", "Delta encoding; rare."),
        new(300, "Multiple Choices", "Several representations; the client picks one.", S + "4.1", "Rare; content negotiation by the client."),
        new(301, "Moved Permanently", "Moved for good; clients may turn POST into GET.", S + "4.2", "Permanent URL change for GET; use 308 to keep the method."),
        new(302, "Found", "Temporarily elsewhere; clients may turn POST into GET.", S + "4.3", "Legacy temporary redirect; prefer 303 or 307."),
        new(303, "See Other", "Fetch the result from Location with GET.", S + "4.4", "After a POST, redirect to the result page (POST/redirect/GET)."),
        new(304, "Not Modified", "The cached copy is still valid; no body.", S + "4.5", "Answering If-None-Match / If-Modified-Since."),
        new(305, "Use Proxy", "Deprecated: access via the proxy in Location.", S + "4.6", "Never; browsers ignore it."),
        new(306, "(Unused)", "Reserved; no longer used.", S + "4.7", "Never."),
        new(307, "Temporary Redirect", "Temporarily elsewhere; repeat with the same method and body.", S + "4.8", "Temporary redirect that must keep POST/PUT."),
        new(308, "Permanent Redirect", "Moved for good; repeat with the same method and body.", S + "4.9", "Permanent redirect that must keep the method."),
        new(400, "Bad Request", "Malformed syntax or invalid input.", S + "5.1", "Unparseable body, bad parameters; the client must change the request."),
        new(401, "Unauthorized", "Missing or invalid authentication.", S + "5.2", "No or bad credentials; send WWW-Authenticate."),
        new(402, "Payment Required", "Reserved for future use.", S + "5.3", "Some APIs use it for exhausted quota or billing."),
        new(403, "Forbidden", "Understood, but refused; authenticating won't help.", S + "5.4", "Authenticated but lacking permission."),
        new(404, "Not Found", "No resource at this URL (or it is hidden).", S + "5.5", "Unknown resource, or to hide a forbidden one."),
        new(405, "Method Not Allowed", "The resource doesn't support this method.", S + "5.6", "Wrong verb; send Allow with the supported ones."),
        new(406, "Not Acceptable", "No representation matches the Accept headers.", S + "5.7", "Strict content negotiation failure."),
        new(407, "Proxy Authentication Required", "The proxy needs authentication.", S + "5.8", "Proxies; send Proxy-Authenticate."),
        new(408, "Request Timeout", "The client took too long to send the request.", S + "5.9", "Idle connections; send Connection: close."),
        new(409, "Conflict", "Conflicts with the resource's current state.", S + "5.10", "Edit conflicts, duplicates, invalid state transitions."),
        new(410, "Gone", "Removed on purpose, permanently.", S + "5.11", "Retired endpoints or deleted content."),
        new(411, "Length Required", "Content-Length is required.", S + "5.12", "Server refuses chunked bodies."),
        new(412, "Precondition Failed", "An If-* precondition failed.", S + "5.13", "Optimistic concurrency: If-Match didn't match."),
        new(413, "Content Too Large", "The body is larger than the server accepts.", S + "5.14", "Upload limits; may send Retry-After."),
        new(414, "URI Too Long", "The URL is longer than the server accepts.", S + "5.15", "Huge query strings; move data to a POST body."),
        new(415, "Unsupported Media Type", "The body's Content-Type or encoding isn't supported.", S + "5.16", "Wrong Content-Type; send Accept / Accept-Post."),
        new(416, "Range Not Satisfiable", "The requested range is outside the resource.", S + "5.17", "Bad Range; send Content-Range: bytes */length."),
        new(417, "Expectation Failed", "The Expect header can't be met.", S + "5.18", "Refusing Expect: 100-continue."),
        new(418, "I'm a teapot (unused)", "Reserved after RFC 2324's April-fools joke.", S + "5.19", "Never in real APIs; some use it for bot traps."),
        new(421, "Misdirected Request", "This server can't answer for this host (connection reuse).", S + "5.20", "HTTP/2 connection coalesced to the wrong server."),
        new(422, "Unprocessable Content", "Well-formed but semantically invalid.", S + "5.21", "Validation errors in a syntactically valid body."),
        new(423, "Locked", "WebDAV: the resource is locked.", "RFC 4918", "Locked resources."),
        new(424, "Failed Dependency", "WebDAV: failed because an earlier action failed.", "RFC 4918", "Batch steps depending on a failed one."),
        new(425, "Too Early", "Won't process a request that might be replayed (TLS early data).", "RFC 8470", "0-RTT requests that aren't idempotent."),
        new(426, "Upgrade Required", "Switch to the protocol in Upgrade first.", S + "5.22", "Forcing TLS or a newer protocol."),
        new(428, "Precondition Required", "The request must be conditional.", "RFC 6585", "Requiring If-Match to prevent lost updates."),
        new(429, "Too Many Requests", "Rate limit exceeded.", "RFC 6585", "Throttling; send Retry-After."),
        new(431, "Request Header Fields Too Large", "Headers (or one header) too large.", "RFC 6585", "Oversized cookies or tokens."),
        new(451, "Unavailable For Legal Reasons", "Blocked for legal reasons.", "RFC 7725", "Court orders, sanctions; link the authority."),
        new(500, "Internal Server Error", "Unexpected server failure.", S + "6.1", "Unhandled exceptions; don't leak details."),
        new(501, "Not Implemented", "The server doesn't support the method at all.", S + "6.2", "Unknown methods server-wide."),
        new(502, "Bad Gateway", "The upstream server sent an invalid response.", S + "6.3", "Proxies and gateways when the backend fails."),
        new(503, "Service Unavailable", "Temporarily overloaded or down for maintenance.", S + "6.4", "Planned downtime, overload; send Retry-After."),
        new(504, "Gateway Timeout", "The upstream server didn't answer in time.", S + "6.5", "Proxies when the backend times out."),
        new(505, "HTTP Version Not Supported", "The HTTP version isn't supported.", S + "6.6", "Rare."),
        new(506, "Variant Also Negotiates", "Content negotiation misconfiguration (circular).", "RFC 2295", "Rare."),
        new(507, "Insufficient Storage", "WebDAV: no space to store the representation.", "RFC 4918", "Storage quota full."),
        new(508, "Loop Detected", "WebDAV: infinite loop while processing.", "RFC 5842", "Rare."),
        new(510, "Not Extended (obsolete)", "Further extensions are required (historic).", "RFC 2774", "Never."),
        new(511, "Network Authentication Required", "Log in to the network first (captive portal).", "RFC 6585", "Captive portals only."),
        new(419, "Page Expired", "The CSRF token expired.", "Laravel", "Laravel forms after a session timeout.", false),
        new(420, "Enhance Your Calm", "Rate limited.", "Twitter (old API)", "Historic; use 429.", false),
        new(440, "Login Time-out", "The session expired; log in again.", "Microsoft IIS", "IIS / Exchange.", false),
        new(444, "No Response", "nginx closed the connection without a response.", "nginx", "Dropping malicious requests (logged as 444).", false),
        new(449, "Retry With", "Retry after supplying the needed information.", "Microsoft IIS", "IIS only.", false),
        new(450, "Blocked by Windows Parental Controls", "Blocked by parental controls.", "Microsoft", "Windows only.", false),
        new(460, "Client Closed Connection", "The client closed before the load balancer's idle timeout.", "AWS ELB", "Seen in ALB logs.", false),
        new(463, "Too Many Forwarded IPs", "X-Forwarded-For listed more than 30 addresses.", "AWS ELB", "Seen in ALB logs.", false),
        new(494, "Request Header Too Large", "nginx: request headers too large.", "nginx", "Internal before 431 existed.", false),
        new(495, "SSL Certificate Error", "The client certificate is invalid.", "nginx", "Mutual TLS failures.", false),
        new(496, "SSL Certificate Required", "No client certificate was sent.", "nginx", "Mutual TLS without a certificate.", false),
        new(497, "HTTP Request Sent to HTTPS Port", "Plain HTTP to an HTTPS port.", "nginx", "Redirect to https:// instead.", false),
        new(498, "Invalid Token", "Expired or invalid token.", "Esri ArcGIS", "ArcGIS only.", false),
        new(499, "Client Closed Request", "The client hung up before the server answered.", "nginx", "Seen in nginx logs; clients never receive it.", false),
        new(509, "Bandwidth Limit Exceeded", "Hosting bandwidth quota exceeded.", "Apache / cPanel", "Shared hosting.", false),
        new(520, "Web Server Returned an Unknown Error", "The origin sent an empty or unexpected response.", "Cloudflare", "Check origin logs.", false),
        new(521, "Web Server Is Down", "The origin refused the connection.", "Cloudflare", "Origin down or firewalling Cloudflare.", false),
        new(522, "Connection Timed Out", "TCP connection to the origin timed out.", "Cloudflare", "Origin overloaded or unreachable.", false),
        new(523, "Origin Is Unreachable", "No route to the origin.", "Cloudflare", "DNS or routing problem at the origin.", false),
        new(524, "A Timeout Occurred", "Connected, but the origin didn't answer within 100 s.", "Cloudflare", "Slow origin requests.", false),
        new(525, "SSL Handshake Failed", "TLS handshake with the origin failed.", "Cloudflare", "Origin certificate or cipher mismatch.", false),
        new(526, "Invalid SSL Certificate", "The origin's certificate couldn't be validated.", "Cloudflare", "Full (strict) TLS mode with a bad certificate.", false),
        new(527, "Railgun Error", "Railgun connection error (retired).", "Cloudflare", "Historic.", false),
        new(529, "Site Is Overloaded", "The site is over capacity.", "Qualys SSL Labs", "Qualys API.", false),
        new(530, "Origin DNS Error / Site Frozen", "Cloudflare: paired with a 1xxx error; Pantheon: site frozen.", "Cloudflare / Pantheon", "See the error body.", false),
        new(561, "Unauthorized (load balancer)", "The identity provider rejected the user.", "AWS ELB", "ALB authentication.", false),
        new(598, "Network Read Timeout Error", "A proxy timed out reading from upstream.", "Informal (proxies)", "Some proxies only.", false),
        new(599, "Network Connect Timeout Error", "A proxy timed out connecting upstream.", "Informal (proxies)", "Some proxies only.", false),
    ];

    static readonly Dictionary<int, HttpStatusInfo> ByCode = Statuses.ToDictionary(s => s.Code);

    public static HttpStatusInfo? Status(int code) => ByCode.GetValueOrDefault(code);

    public static string StatusClass(int code) => (code / 100) switch
    {
        1 => "1xx Informational", 2 => "2xx Success", 3 => "3xx Redirection", 4 => "4xx Client error", 5 => "5xx Server error", _ => "Non-standard",
    };

    /// <summary>Codes matching a number prefix ("4", "40", "4xx") or text in the name, meaning or use; all for empty input.</summary>
    public static IEnumerable<HttpStatusInfo> SearchStatus(string query)
    {
        query = query.Trim();
        var digits = query.TrimEnd('x', 'X');
        if (digits.Length is > 0 and <= 3 && digits.All(char.IsAsciiDigit))
            return Statuses.Where(s => s.Code.ToString(CultureInfo.InvariantCulture).StartsWith(digits, StringComparison.Ordinal)).OrderBy(s => s.Code);
        return Statuses.Where(s => Has(s.Name, query) || Has(s.Meaning, query) || Has(s.Use, query) || Has(s.Spec, query)).OrderBy(s => s.Code);
    }

    static bool Has(string s, string q) => s.Contains(q, StringComparison.OrdinalIgnoreCase);

    // ---- Headers ----

    const string Q = "Request", P = "Response", B = "Both";

    public static IReadOnlyList<HttpHeaderInfo> Headers { get; } =
    [
        new("Accept", Q, "Media types the client can handle, with q weights.", "Accept: application/json, text/*;q=0.5", "RFC 9110 §12.5.1"),
        new("Accept-Charset", Q, "Charsets the client accepts (deprecated; browsers don't send it).", "Accept-Charset: utf-8", "RFC 9110 §12.5.2"),
        new("Accept-Encoding", Q, "Compression the client understands.", "Accept-Encoding: gzip, br, zstd", "RFC 9110 §12.5.3", "Compressing secrets alongside attacker input enables BREACH-style attacks."),
        new("Accept-Language", Q, "Preferred natural languages.", "Accept-Language: en-US, en;q=0.9", "RFC 9110 §12.5.4"),
        new("Accept-CH", P, "Client hints the server wants on later requests.", "Accept-CH: Sec-CH-UA-Platform-Version", "RFC 8942"),
        new("Accept-Patch", P, "Patch document formats the resource accepts.", "Accept-Patch: application/merge-patch+json", "RFC 5789"),
        new("Accept-Post", P, "Media types accepted by POST.", "Accept-Post: application/json", "W3C LDP"),
        new("Accept-Ranges", P, "Whether byte-range requests are supported.", "Accept-Ranges: bytes", "RFC 9110 §14.3"),
        new("Access-Control-Allow-Credentials", P, "CORS: lets the browser expose the response to credentialed requests.", "Access-Control-Allow-Credentials: true", "Fetch Standard", "Never combine with a reflected arbitrary Origin."),
        new("Access-Control-Allow-Headers", P, "CORS preflight: request headers allowed.", "Access-Control-Allow-Headers: Content-Type, Authorization", "Fetch Standard"),
        new("Access-Control-Allow-Methods", P, "CORS preflight: methods allowed.", "Access-Control-Allow-Methods: GET, POST, PUT", "Fetch Standard"),
        new("Access-Control-Allow-Origin", P, "CORS: the origin allowed to read the response, or *.", "Access-Control-Allow-Origin: https://app.example", "Fetch Standard", "Reflecting any Origin with credentials lets every site read user data; use an allow-list and Vary: Origin."),
        new("Access-Control-Allow-Private-Network", P, "Private Network Access: lets a public site reach this private server.", "Access-Control-Allow-Private-Network: true", "WICG PNA"),
        new("Access-Control-Expose-Headers", P, "CORS: response headers scripts may read.", "Access-Control-Expose-Headers: ETag, Link", "Fetch Standard"),
        new("Access-Control-Max-Age", P, "CORS: seconds a preflight result may be cached.", "Access-Control-Max-Age: 600", "Fetch Standard"),
        new("Access-Control-Request-Headers", Q, "CORS preflight: headers the real request will send.", "Access-Control-Request-Headers: content-type", "Fetch Standard"),
        new("Access-Control-Request-Method", Q, "CORS preflight: method of the real request.", "Access-Control-Request-Method: PUT", "Fetch Standard"),
        new("Age", P, "Seconds the response has been in a cache.", "Age: 24", "RFC 9111 §5.1"),
        new("Allow", P, "Methods the resource supports (with 405).", "Allow: GET, HEAD, PUT", "RFC 9110 §10.2.1"),
        new("Alt-Svc", P, "Alternative services, e.g. HTTP/3 on UDP.", "Alt-Svc: h3=\":443\"; ma=86400", "RFC 7838"),
        new("Authorization", Q, "Credentials: Basic, Bearer, Digest, AWS4-HMAC-SHA256...", "Authorization: Bearer eyJhbGciOi...", "RFC 9110 §11.6.2", "Never log it; Basic is only base64; send over HTTPS only."),
        new("Baggage", Q, "W3C trace context: application key/values propagated across services.", "Baggage: userId=alice", "W3C Baggage", "Don't put secrets or personal data in baggage: it crosses service boundaries."),
        new("Cache-Control", B, "Caching directives for browsers, CDNs and proxies.", "Cache-Control: public, max-age=3600", "RFC 9111 §5.2", "Use no-store for responses with personal or secret data."),
        new("Clear-Site-Data", P, "Clears cookies, storage or cache for the site (logout).", "Clear-Site-Data: \"cookies\", \"storage\"", "W3C Clear Site Data"),
        new("Connection", B, "Hop-by-hop options: keep-alive or close (forbidden in HTTP/2).", "Connection: close", "RFC 9110 §7.6.1"),
        new("Content-Digest", B, "Hash of the content as sent.", "Content-Digest: sha-256=:X48E9q...:", "RFC 9530"),
        new("Content-Disposition", B, "Inline display or download with a file name; also names multipart parts.", "Content-Disposition: attachment; filename=\"a.pdf\"", "RFC 6266", "Sanitize file names; use attachment for user uploads to avoid stored XSS."),
        new("Content-Encoding", B, "Compression applied to the body.", "Content-Encoding: br", "RFC 9110 §8.4"),
        new("Content-Language", B, "Language of the content.", "Content-Language: de-DE", "RFC 9110 §8.5"),
        new("Content-Length", B, "Body size in bytes.", "Content-Length: 348", "RFC 9110 §8.6", "Conflicts with Transfer-Encoding enable request smuggling."),
        new("Content-Location", P, "Direct URL of the returned representation.", "Content-Location: /docs/a.json", "RFC 9110 §8.7"),
        new("Content-Range", P, "Which part of the resource a 206 body is.", "Content-Range: bytes 0-1023/4096", "RFC 9110 §14.4"),
        new("Content-Security-Policy", P, "Restricts the sources of scripts, styles, frames and more.", "Content-Security-Policy: default-src 'self'; frame-ancestors 'none'", "W3C CSP3", "The main XSS mitigation; avoid 'unsafe-inline' and 'unsafe-eval', prefer nonces."),
        new("Content-Security-Policy-Report-Only", P, "CSP that only reports violations, for testing.", "Content-Security-Policy-Report-Only: default-src 'self'; report-to csp", "W3C CSP3"),
        new("Content-Type", B, "Media type of the body, with charset or boundary.", "Content-Type: application/json; charset=utf-8", "RFC 9110 §8.3", "Always set it; with X-Content-Type-Options: nosniff it prevents MIME confusion."),
        new("Cookie", Q, "Cookies the browser stored for this site.", "Cookie: session=abc; theme=dark", "RFC 6265", "Contains session tokens: never log it."),
        new("Cross-Origin-Embedder-Policy", P, "Requires subresources to opt in (CORP/CORS); needed for cross-origin isolation.", "Cross-Origin-Embedder-Policy: require-corp", "HTML Standard"),
        new("Cross-Origin-Opener-Policy", P, "Isolates the browsing context from cross-origin popups.", "Cross-Origin-Opener-Policy: same-origin", "HTML Standard", "Mitigates XS-Leaks and Spectre-style attacks."),
        new("Cross-Origin-Resource-Policy", P, "Who may embed this resource: same-site, same-origin or cross-origin.", "Cross-Origin-Resource-Policy: same-origin", "Fetch Standard", "Stops other sites from loading private resources."),
        new("Date", B, "When the message was created.", "Date: Tue, 15 Nov 1994 08:12:31 GMT", "RFC 9110 §6.6.1"),
        new("Deprecation", P, "The resource is (or will be) deprecated.", "Deprecation: @1688169599", "RFC 9745"),
        new("Digest", B, "Body hash (obsolete; use Content-Digest).", "Digest: sha-256=X48E9q...", "RFC 3230"),
        new("DNT", Q, "Do Not Track preference (deprecated).", "DNT: 1", "W3C TPE"),
        new("Early-Data", Q, "The request was sent in TLS 1.3 early data (replayable).", "Early-Data: 1", "RFC 8470", "Reject non-idempotent early-data requests with 425."),
        new("ETag", P, "Version tag of the representation, for caching and concurrency.", "ETag: \"33a64df5\"", "RFC 9110 §8.8.3"),
        new("Expect", Q, "Expectations the server must meet, i.e. 100-continue.", "Expect: 100-continue", "RFC 9110 §10.1.1"),
        new("Expect-CT", P, "Certificate Transparency enforcement (obsolete).", "Expect-CT: max-age=86400", "RFC 9163"),
        new("Expires", P, "Date after which the response is stale (Cache-Control max-age wins).", "Expires: Wed, 21 Oct 2026 07:28:00 GMT", "RFC 9111 §5.3"),
        new("Forwarded", Q, "Standard form of X-Forwarded-*: client, proxy, host and protocol.", "Forwarded: for=192.0.2.60;proto=https;by=203.0.113.43", "RFC 7239", "Trust it only when set by your own proxy; clients can forge it."),
        new("From", Q, "Email of the person or bot owner making the request.", "From: webmaster@example.org", "RFC 9110 §10.1.2"),
        new("Host", Q, "Target host and port (required in HTTP/1.1; :authority in HTTP/2).", "Host: api.example.com", "RFC 9110 §7.2", "Validate it: Host header injection poisons password-reset links and caches."),
        new("Idempotency-Key", Q, "Unique key so a retried POST/PATCH is applied once.", "Idempotency-Key: 8e03978e-40d5-43e8-bc93-6894a57f9324", "IETF draft"),
        new("If-Match", Q, "Proceed only if the ETag matches (optimistic locking).", "If-Match: \"33a64df5\"", "RFC 9110 §13.1.1"),
        new("If-Modified-Since", Q, "Send the body only if changed after this date.", "If-Modified-Since: Wed, 21 Oct 2026 07:28:00 GMT", "RFC 9110 §13.1.3"),
        new("If-None-Match", Q, "Send the body only if the ETag differs (else 304).", "If-None-Match: \"33a64df5\"", "RFC 9110 §13.1.2"),
        new("If-Range", Q, "Send the range only if unchanged, else the whole resource.", "If-Range: \"33a64df5\"", "RFC 9110 §13.1.5"),
        new("If-Unmodified-Since", Q, "Proceed only if not changed since this date.", "If-Unmodified-Since: Wed, 21 Oct 2026 07:28:00 GMT", "RFC 9110 §13.1.4"),
        new("Keep-Alive", B, "Connection timeout and max requests (HTTP/1.x only).", "Keep-Alive: timeout=5, max=1000", "RFC 9112"),
        new("Last-Modified", P, "When the resource last changed.", "Last-Modified: Wed, 21 Oct 2026 07:28:00 GMT", "RFC 9110 §8.8.2"),
        new("Link", B, "Typed links: pagination (next/prev), preload, canonical.", "Link: <https://api.example/items?page=2>; rel=\"next\"", "RFC 8288"),
        new("Location", P, "Redirect target, or the URL of a created resource.", "Location: /items/42", "RFC 9110 §10.2.2", "Don't redirect to unvalidated user input (open redirect)."),
        new("Max-Forwards", Q, "Hop limit for TRACE and OPTIONS.", "Max-Forwards: 10", "RFC 9110 §7.6.2"),
        new("NEL", P, "Network Error Logging policy.", "NEL: {\"report_to\":\"nel\",\"max_age\":31536000}", "W3C NEL"),
        new("Origin", Q, "Origin of the page making the request (CORS, POST).", "Origin: https://app.example", "RFC 6454", "Check it on state-changing requests as CSRF defence."),
        new("Origin-Agent-Cluster", P, "Asks for an origin-keyed agent cluster.", "Origin-Agent-Cluster: ?1", "HTML Standard"),
        new("Permissions-Policy", P, "Which browser features (camera, geolocation...) the page and frames may use.", "Permissions-Policy: geolocation=(), camera=()", "W3C Permissions Policy", "Disable what you don't use."),
        new("Pragma", Q, "HTTP/1.0 no-cache (obsolete).", "Pragma: no-cache", "RFC 9111 §5.4"),
        new("Prefer", Q, "Preferences such as return=minimal or respond-async.", "Prefer: return=representation", "RFC 7240"),
        new("Preference-Applied", P, "Which Prefer preferences were honored.", "Preference-Applied: return=minimal", "RFC 7240"),
        new("Priority", Q, "Request priority urgency and incremental flag.", "Priority: u=1, i", "RFC 9218"),
        new("Proxy-Authenticate", P, "Authentication scheme the proxy requires (with 407).", "Proxy-Authenticate: Basic realm=\"proxy\"", "RFC 9110 §11.7.1"),
        new("Proxy-Authorization", Q, "Credentials for the proxy.", "Proxy-Authorization: Basic dXNlcjpwYXNz", "RFC 9110 §11.7.2", "Never log it."),
        new("Range", Q, "Request only part of the resource.", "Range: bytes=0-1023", "RFC 9110 §14.2"),
        new("RateLimit", P, "Remaining quota and reset time (IETF).", "RateLimit: \"default\";r=50;t=30", "IETF draft"),
        new("RateLimit-Policy", P, "The quota policies that apply (IETF).", "RateLimit-Policy: \"default\";q=100;w=60", "IETF draft"),
        new("Referer", Q, "URL of the page that linked to this request.", "Referer: https://example.com/page", "RFC 9110 §10.1.3", "Leaks URLs (with tokens in them); control it with Referrer-Policy."),
        new("Referrer-Policy", P, "How much of the URL goes into Referer.", "Referrer-Policy: strict-origin-when-cross-origin", "W3C Referrer Policy", "Use strict-origin-when-cross-origin or no-referrer."),
        new("Refresh", P, "Reload or redirect after N seconds (non-standard but widely supported).", "Refresh: 5; url=/next", "HTML Standard"),
        new("Report-To", P, "Reporting endpoints (deprecated; use Reporting-Endpoints).", "Report-To: {\"group\":\"csp\",\"max_age\":10886400,\"endpoints\":[{\"url\":\"/r\"}]}", "W3C Reporting v0"),
        new("Reporting-Endpoints", P, "Named endpoints for CSP and other reports.", "Reporting-Endpoints: csp=\"https://example.com/csp\"", "W3C Reporting"),
        new("Repr-Digest", B, "Hash of the selected representation.", "Repr-Digest: sha-256=:X48E9q...:", "RFC 9530"),
        new("Retry-After", P, "When to retry (seconds or a date) after 429, 503 or a redirect.", "Retry-After: 120", "RFC 9110 §10.2.3"),
        new("Save-Data", Q, "The user wants reduced data usage.", "Save-Data: on", "WICG Client Hints"),
        new("Sec-CH-UA", Q, "Client hint: browser brands and major versions.", "Sec-CH-UA: \"Chromium\";v=\"124\"", "WICG UA-CH"),
        new("Sec-CH-UA-Mobile", Q, "Client hint: mobile device.", "Sec-CH-UA-Mobile: ?0", "WICG UA-CH"),
        new("Sec-CH-UA-Platform", Q, "Client hint: operating system.", "Sec-CH-UA-Platform: \"Windows\"", "WICG UA-CH"),
        new("Sec-Fetch-Dest", Q, "Fetch metadata: what the response will be used as (document, image, script...).", "Sec-Fetch-Dest: document", "W3C Fetch Metadata", "Lets servers reject cross-site requests for resources (resource isolation)."),
        new("Sec-Fetch-Mode", Q, "Fetch metadata: navigate, cors, no-cors, same-origin, websocket.", "Sec-Fetch-Mode: cors", "W3C Fetch Metadata"),
        new("Sec-Fetch-Site", Q, "Fetch metadata: same-origin, same-site, cross-site or none.", "Sec-Fetch-Site: cross-site", "W3C Fetch Metadata", "Reject cross-site on state-changing endpoints as CSRF defence."),
        new("Sec-Fetch-User", Q, "Fetch metadata: navigation triggered by the user.", "Sec-Fetch-User: ?1", "W3C Fetch Metadata"),
        new("Sec-WebSocket-Accept", P, "WebSocket handshake: hash proving the server understood the key.", "Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", "RFC 6455"),
        new("Sec-WebSocket-Extensions", B, "WebSocket extensions (permessage-deflate).", "Sec-WebSocket-Extensions: permessage-deflate", "RFC 6455"),
        new("Sec-WebSocket-Key", Q, "WebSocket handshake nonce.", "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==", "RFC 6455"),
        new("Sec-WebSocket-Protocol", B, "WebSocket subprotocols offered and chosen.", "Sec-WebSocket-Protocol: graphql-ws", "RFC 6455"),
        new("Sec-WebSocket-Version", Q, "WebSocket protocol version (13).", "Sec-WebSocket-Version: 13", "RFC 6455"),
        new("Server", P, "Server software.", "Server: nginx", "RFC 9110 §10.2.4", "Hide versions: they help attackers pick exploits."),
        new("Server-Timing", P, "Backend timing metrics shown in browser dev tools.", "Server-Timing: db;dur=53, app;dur=47.2", "W3C Server Timing", "Don't expose it publicly if it reveals internals."),
        new("Service-Worker-Allowed", P, "Widens the scope a service worker script may control.", "Service-Worker-Allowed: /", "W3C Service Workers"),
        new("Set-Cookie", P, "Stores a cookie with expiry, scope and security attributes.", "Set-Cookie: id=a3fW; Secure; HttpOnly; SameSite=Lax", "RFC 6265", "Session cookies need Secure, HttpOnly and SameSite; prefer the __Host- prefix."),
        new("SourceMap", P, "URL of the source map for a script or stylesheet.", "SourceMap: /app.js.map", "Source Map spec", "Source maps expose original code; don't publish them unintentionally."),
        new("Strict-Transport-Security", P, "HSTS: browsers use only HTTPS for this host for max-age seconds.", "Strict-Transport-Security: max-age=63072000; includeSubDomains; preload", "RFC 6797", "Stops SSL stripping; ignored over plain HTTP; preload only once all subdomains serve HTTPS."),
        new("Sunset", P, "When the resource will stop working.", "Sunset: Sat, 31 Dec 2026 23:59:59 GMT", "RFC 8594"),
        new("TE", Q, "Transfer codings the client accepts; in HTTP/2 only 'trailers'.", "TE: trailers", "RFC 9110 §10.1.4"),
        new("Timing-Allow-Origin", P, "Origins that may see detailed Resource Timing.", "Timing-Allow-Origin: https://app.example", "W3C Resource Timing"),
        new("Traceparent", Q, "W3C trace context: trace id, span id and flags.", "Traceparent: 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", "W3C Trace Context"),
        new("Tracestate", Q, "W3C trace context: vendor-specific trace data.", "Tracestate: congo=t61rcWkgMzE", "W3C Trace Context"),
        new("Trailer", B, "Headers that will follow the chunked body.", "Trailer: Expires", "RFC 9110 §6.6.2"),
        new("Transfer-Encoding", B, "Hop-by-hop body coding, i.e. chunked (HTTP/1.1 only).", "Transfer-Encoding: chunked", "RFC 9112 §6.1", "Mismatched handling between proxies enables request smuggling."),
        new("Upgrade", B, "Asks to switch protocols (websocket, h2c).", "Upgrade: websocket", "RFC 9110 §7.8"),
        new("Upgrade-Insecure-Requests", Q, "The client prefers HTTPS and handles upgrade-insecure-requests CSP.", "Upgrade-Insecure-Requests: 1", "W3C UIR"),
        new("User-Agent", Q, "Client software and version.", "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) ...", "RFC 9110 §10.1.5", "Trivially forged: never use it for security decisions."),
        new("Vary", P, "Request headers that select the representation (cache key).", "Vary: Accept-Encoding, Origin", "RFC 9110 §12.5.5", "Missing Vary: Origin with dynamic CORS lets caches serve one origin's response to another."),
        new("Via", B, "Proxies the message passed through.", "Via: 1.1 varnish", "RFC 9110 §7.6.3"),
        new("WWW-Authenticate", P, "Authentication schemes the server accepts (with 401).", "WWW-Authenticate: Bearer realm=\"api\", error=\"invalid_token\"", "RFC 9110 §11.6.1"),
        new("X-API-Key", Q, "API key (common convention, not a standard).", "X-API-Key: sk_live_...", "Convention", "A secret: don't put keys in URLs or logs; rotate on leaks."),
        new("X-Content-Type-Options", P, "nosniff: browsers trust Content-Type instead of guessing.", "X-Content-Type-Options: nosniff", "Fetch Standard", "Always send nosniff: stops uploads being run as scripts or styles."),
        new("X-Correlation-ID", B, "Id tying together the logs of one operation (convention).", "X-Correlation-ID: 5f2c...", "Convention"),
        new("X-CSRF-Token", Q, "Anti-CSRF token sent by scripts (convention).", "X-CSRF-Token: i8XNjC4b8KVok4uw5RftR38Wgp2BFwql", "Convention", "Must be unpredictable and tied to the session."),
        new("X-DNS-Prefetch-Control", P, "Turns DNS prefetching of links on or off.", "X-DNS-Prefetch-Control: off", "Non-standard"),
        new("X-Forwarded-For", Q, "Client IP chain added by proxies (de-facto standard).", "X-Forwarded-For: 203.0.113.195, 70.41.3.18", "De-facto", "Spoofable: trust only the entries your own proxies appended."),
        new("X-Forwarded-Host", Q, "Original Host seen by the proxy.", "X-Forwarded-Host: example.com", "De-facto", "Spoofable; validate before building absolute URLs."),
        new("X-Forwarded-Proto", Q, "Original scheme (http/https) seen by the proxy.", "X-Forwarded-Proto: https", "De-facto"),
        new("X-Frame-Options", P, "Whether the page may be framed: DENY or SAMEORIGIN.", "X-Frame-Options: DENY", "RFC 7034", "Prevents clickjacking; CSP frame-ancestors is the modern replacement."),
        new("X-Permitted-Cross-Domain-Policies", P, "Cross-domain policy for Flash/PDF clients.", "X-Permitted-Cross-Domain-Policies: none", "Adobe"),
        new("X-Powered-By", P, "Framework or language (e.g. Express, PHP).", "X-Powered-By: Express", "Non-standard", "Remove it: it advertises the stack to attackers."),
        new("X-RateLimit-Limit", P, "Requests allowed per window (convention).", "X-RateLimit-Limit: 100", "Convention"),
        new("X-RateLimit-Remaining", P, "Requests left in the window (convention).", "X-RateLimit-Remaining: 42", "Convention"),
        new("X-RateLimit-Reset", P, "When the window resets: seconds or a Unix time (convention).", "X-RateLimit-Reset: 1700000000", "Convention"),
        new("X-Real-IP", Q, "Client IP set by the proxy (nginx convention).", "X-Real-IP: 203.0.113.195", "De-facto", "Spoofable unless your proxy overwrites it."),
        new("X-Request-ID", B, "Unique id of a request for tracing (convention).", "X-Request-ID: f058ebd6-02f7-4d3f-942e-904344e8cde5", "Convention"),
        new("X-Requested-With", Q, "XMLHttpRequest marker from older JS libraries.", "X-Requested-With: XMLHttpRequest", "Non-standard"),
        new("X-Robots-Tag", P, "Indexing rules for crawlers (noindex, nofollow).", "X-Robots-Tag: noindex", "Google"),
        new("X-XSS-Protection", P, "Legacy XSS auditor switch; browsers removed it.", "X-XSS-Protection: 0", "Non-standard", "Send 0 or omit it; the auditor itself caused leaks. Use CSP."),
    ];

    static readonly Dictionary<string, HttpHeaderInfo> ByName = Headers.ToDictionary(h => h.Name, StringComparer.OrdinalIgnoreCase);

    public static HttpHeaderInfo? Header(string name) => ByName.GetValueOrDefault(name);

    public static IEnumerable<HttpHeaderInfo> SearchHeaders(string query)
    {
        query = query.Trim();
        return query.Length == 0 ? Headers : Headers.Where(h => Has(h.Name, query) || Has(h.Description, query) || Has(h.Security, query) || Has(h.Direction, query));
    }

    // ---- MIME types ----

    // NOTE: ~300 common extensions; the IANA registry and Apache's mime.types have thousands more. First listed extension of
    // a type is its preferred one.
    const string MimeTable = """
        aac audio/aac
        abw application/x-abiword
        ai application/postscript
        aif audio/aiff
        aiff audio/aiff
        apk application/vnd.android.package-archive
        apng image/apng
        appcache text/cache-manifest
        arc application/x-freearc
        arw image/x-sony-arw
        asf video/x-ms-asf
        asm text/x-asm
        atom application/atom+xml
        au audio/basic
        avi video/x-msvideo
        avif image/avif
        azw application/vnd.amazon.ebook
        bash application/x-sh
        bat application/x-msdownload
        bin application/octet-stream
        bmp image/bmp
        bz application/x-bzip
        bz2 application/x-bzip2
        c text/x-c
        cab application/vnd.ms-cab-compressed
        caf audio/x-caf
        cbor application/cbor
        cbz application/vnd.comicbook+zip
        cc text/x-c
        cda application/x-cdf
        cer application/pkix-cert
        cfg text/plain
        class application/java-vm
        cjs text/javascript
        clj text/x-clojure
        cmake text/x-cmake
        cmd application/x-msdownload
        coffee text/coffeescript
        conf text/plain
        cpp text/x-c
        cr2 image/x-canon-cr2
        crl application/pkix-crl
        crt application/x-x509-ca-cert
        crx application/x-chrome-extension
        cs text/x-csharp
        csh application/x-csh
        csr application/pkcs10
        css text/css
        csv text/csv
        cur image/x-icon
        cxx text/x-c
        dart application/dart
        dat application/octet-stream
        db application/vnd.sqlite3
        deb application/vnd.debian.binary-package
        der application/x-x509-ca-cert
        diff text/x-diff
        dll application/x-msdownload
        dmg application/x-apple-diskimage
        dng image/x-adobe-dng
        doc application/msword
        docm application/vnd.ms-word.document.macroEnabled.12
        docx application/vnd.openxmlformats-officedocument.wordprocessingml.document
        dot application/msword
        dotx application/vnd.openxmlformats-officedocument.wordprocessingml.template
        dtd application/xml-dtd
        dwg image/vnd.dwg
        dxf image/vnd.dxf
        ear application/java-archive
        eml message/rfc822
        eot application/vnd.ms-fontobject
        eps application/postscript
        epub application/epub+zip
        erl text/x-erlang
        es text/javascript
        exe application/vnd.microsoft.portable-executable
        f text/x-fortran
        flac audio/flac
        flv video/x-flv
        fs text/x-fsharp
        gemspec text/x-ruby
        geojson application/geo+json
        gif image/gif
        glb model/gltf-binary
        gltf model/gltf+json
        go text/x-go
        gpx application/gpx+xml
        gql application/graphql
        graphql application/graphql
        groovy text/x-groovy
        gz application/gzip
        h text/x-c
        h264 video/h264
        har application/json
        hbs text/x-handlebars-template
        hdr image/vnd.radiance
        heic image/heic
        heif image/heif
        hpp text/x-c
        hs text/x-haskell
        htm text/html
        html text/html
        ico image/vnd.microsoft.icon
        ics text/calendar
        ifb text/calendar
        img application/octet-stream
        ini text/plain
        ipa application/octet-stream
        iso application/x-iso9660-image
        jar application/java-archive
        java text/x-java-source
        jfif image/jpeg
        jks application/x-java-keystore
        jl text/x-julia
        jng image/x-jng
        jp2 image/jp2
        jpeg image/jpeg
        jpg image/jpeg
        jpe image/jpeg
        js text/javascript
        json application/json
        json5 application/json5
        jsonc application/json
        jsonld application/ld+json
        jsx text/jsx
        jwk application/jwk+json
        jwt application/jwt
        jxl image/jxl
        key application/pkcs8
        kml application/vnd.google-earth.kml+xml
        kmz application/vnd.google-earth.kmz
        kt text/x-kotlin
        kts text/x-kotlin
        latex application/x-latex
        less text/less
        lock text/plain
        log text/plain
        lua text/x-lua
        lz application/x-lzip
        lzma application/x-lzma
        m3u audio/x-mpegurl
        m3u8 application/vnd.apple.mpegurl
        m4a audio/mp4
        m4v video/x-m4v
        man text/troff
        manifest text/cache-manifest
        map application/json
        markdown text/markdown
        md text/markdown
        mdb application/x-msaccess
        mid audio/midi
        midi audio/midi
        mjs text/javascript
        mk text/x-makefile
        mkv video/x-matroska
        mobi application/x-mobipocket-ebook
        mov video/quicktime
        mp3 audio/mpeg
        mp4 video/mp4
        mpd application/dash+xml
        mpeg video/mpeg
        mpg video/mpeg
        mpkg application/vnd.apple.installer+xml
        msg application/vnd.ms-outlook
        msi application/x-msi
        msix application/msix
        mts video/mp2t
        mustache text/x-mustache
        nef image/x-nikon-nef
        nupkg application/zip
        odg application/vnd.oasis.opendocument.graphics
        odp application/vnd.oasis.opendocument.presentation
        ods application/vnd.oasis.opendocument.spreadsheet
        odt application/vnd.oasis.opendocument.text
        oga audio/ogg
        ogg audio/ogg
        ogv video/ogg
        ogx application/ogg
        one application/onenote
        opus audio/opus
        orf image/x-olympus-orf
        otf font/otf
        p10 application/pkcs10
        p12 application/x-pkcs12
        p7b application/x-pkcs7-certificates
        p7c application/pkcs7-mime
        p7m application/pkcs7-mime
        p7s application/pkcs7-signature
        p8 application/pkcs8
        pac application/x-ns-proxy-autoconfig
        parquet application/vnd.apache.parquet
        patch text/x-diff
        pdf application/pdf
        pem application/x-pem-file
        pfx application/x-pkcs12
        php application/x-httpd-php
        pkg application/octet-stream
        pl text/x-perl
        png image/png
        pps application/vnd.ms-powerpoint
        ppt application/vnd.ms-powerpoint
        pptm application/vnd.ms-powerpoint.presentation.macroEnabled.12
        pptx application/vnd.openxmlformats-officedocument.presentationml.presentation
        properties text/x-java-properties
        proto text/x-protobuf
        ps application/postscript
        ps1 text/x-powershell
        psd image/vnd.adobe.photoshop
        pub application/vnd.ms-publisher
        py text/x-python
        pyc application/x-python-code
        qt video/quicktime
        r text/x-r
        rar application/vnd.rar
        raw image/x-panasonic-raw
        rb text/x-ruby
        rdf application/rdf+xml
        reg text/plain
        rpm application/x-rpm
        rs text/rust
        rss application/rss+xml
        rst text/x-rst
        rtf application/rtf
        sass text/x-sass
        scala text/x-scala
        scss text/x-scss
        sh application/x-sh
        sig application/pgp-signature
        sitemap application/xml
        sql application/sql
        sqlite application/vnd.sqlite3
        srt application/x-subrip
        svg image/svg+xml
        svgz image/svg+xml
        swf application/x-shockwave-flash
        swift text/x-swift
        t text/troff
        tar application/x-tar
        tcl application/x-tcl
        tex application/x-tex
        tf text/plain
        tga image/x-tga
        tgz application/gzip
        tif image/tiff
        tiff image/tiff
        toml application/toml
        torrent application/x-bittorrent
        ts video/mp2t
        tsv text/tab-separated-values
        tsx text/tsx
        ttc font/collection
        ttf font/ttf
        txt text/plain
        uri text/uri-list
        vb text/x-vb
        vbs text/vbscript
        vcf text/vcard
        vcard text/vcard
        vsd application/vnd.visio
        vsdx application/vnd.ms-visio.drawing
        vtt text/vtt
        vue text/x-vue
        war application/java-archive
        wasm application/wasm
        wav audio/wav
        weba audio/webm
        webm video/webm
        webmanifest application/manifest+json
        webp image/webp
        wma audio/x-ms-wma
        wmv video/x-ms-wmv
        woff font/woff
        woff2 font/woff2
        wsdl application/wsdl+xml
        xaml application/xaml+xml
        xap application/x-silverlight-app
        xbm image/x-xbitmap
        xcf image/x-xcf
        xhtml application/xhtml+xml
        xla application/vnd.ms-excel
        xlam application/vnd.ms-excel.addin.macroEnabled.12
        xls application/vnd.ms-excel
        xlsb application/vnd.ms-excel.sheet.binary.macroEnabled.12
        xlsm application/vnd.ms-excel.sheet.macroEnabled.12
        xlsx application/vnd.openxmlformats-officedocument.spreadsheetml.sheet
        xlt application/vnd.ms-excel
        xltx application/vnd.openxmlformats-officedocument.spreadsheetml.template
        xml application/xml
        xpi application/x-xpinstall
        xps application/vnd.ms-xpsdocument
        xsd application/xml
        xsl application/xslt+xml
        xslt application/xslt+xml
        xul application/vnd.mozilla.xul+xml
        xz application/x-xz
        yaml application/yaml
        yml application/yaml
        z application/x-compress
        zip application/zip
        zsh text/x-shellscript
        zst application/zstd
        3g2 video/3gpp2
        3gp video/3gpp
        3mf model/3mf
        7z application/x-7z-compressed
        stl model/stl
        obj model/obj
        usdz model/vnd.usdz+zip
        ndjson application/x-ndjson
        jsonl application/jsonl
        sse text/event-stream
        msgpack application/msgpack
        avro application/avro
        pb application/x-protobuf
        mbox application/mbox
        """;

    /// <summary>(extension without dot, MIME type) pairs, parsed once.</summary>
    public static IReadOnlyList<(string Ext, string Mime)> Mimes => MimeData.All;

    static class MimeData
    {
        public static readonly (string Ext, string Mime)[] All =
            [.. MimeTable.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.Split(' ')).Select(p => (p[0], p[1]))];
    }

    /// <summary>Extension → type ("png", ".png", "a.png"), type → extensions ("image/png"), or substring search otherwise.</summary>
    public static IEnumerable<(string Ext, string Mime)> SearchMime(string query)
    {
        query = query.Trim().ToLowerInvariant();
        if (query.Length == 0) return Mimes;
        if (query.Contains('/', StringComparison.Ordinal))
        {
            var exact = Mimes.Where(m => m.Mime == query).ToList();
            return exact.Count > 0 ? exact : Mimes.Where(m => m.Mime.Contains(query, StringComparison.Ordinal));
        }
        var ext = query.LastIndexOf('.') is >= 0 and var dot ? query[(dot + 1)..] : query;
        var byExt = Mimes.Where(m => m.Ext == ext).ToList();
        return byExt.Count > 0 ? byExt : Mimes.Where(m => m.Ext.Contains(query, StringComparison.Ordinal) || m.Mime.Contains(query, StringComparison.Ordinal));
    }

    // ---- CORS ----

    static readonly HashSet<string> SafelistedHeaders = new(StringComparer.OrdinalIgnoreCase) { "accept", "accept-language", "content-language", "content-type", "range" };
    static readonly HashSet<string> SimpleContentTypes = new(StringComparer.OrdinalIgnoreCase) { "application/x-www-form-urlencoded", "multipart/form-data", "text/plain" };

    public const string CorsCheatSheet = """
        CORS in one page

        Same origin = same scheme, host and port. Anything else is cross-origin, and the browser (not the server) decides
        whether scripts may read the response. Servers, curl and this app's requests are never blocked by CORS.

        Simple request (no preflight): method GET, HEAD or POST; only safelisted headers (Accept, Accept-Language,
        Content-Language, Content-Type, Range); Content-Type only application/x-www-form-urlencoded, multipart/form-data or
        text/plain; no ReadableStream body, no upload listeners.

        Anything else is preflighted: the browser first sends
          OPTIONS /path
          Origin: https://app.example
          Access-Control-Request-Method: PUT
          Access-Control-Request-Headers: content-type, authorization
        and the server must answer 2xx with
          Access-Control-Allow-Origin: https://app.example
          Access-Control-Allow-Methods: PUT
          Access-Control-Allow-Headers: content-type, authorization
          Access-Control-Max-Age: 600            (optional cache)

        The actual response then needs Access-Control-Allow-Origin again (plus Vary: Origin when it isn't *).

        Credentials (cookies, Authorization via fetch credentials: 'include'): the server must send
          Access-Control-Allow-Credentials: true
        and an exact origin; * is not allowed for origin, methods or headers.

        Scripts can read only safelisted response headers (Cache-Control, Content-Language, Content-Length, Content-Type,
        Expires, Last-Modified, Pragma) unless the server lists more in Access-Control-Expose-Headers.

        Fill in the options (Origin, method, headers) to see what a specific request needs.
        """;

    /// <summary>What a cross-origin request from <paramref name="origin"/> to <paramref name="target"/> needs: preflight or not,
    /// and the response headers the server must send.</summary>
    public static (bool SameOrigin, bool Preflight, List<string> Reasons, List<string> Preflights, List<string> Response) Cors(
        string target, string origin, string method, IReadOnlyList<string> headers, string contentType, bool credentials)
    {
        method = method.Trim().ToUpperInvariant();
        origin = origin.Trim().TrimEnd('/');
        if (target.Length > 0 && origin.Length > 0)
        {
            var t = UrlParts.Parse(target);
            var o = UrlParts.Parse(origin);
            if (t.Origin == o.Origin) return (true, false, ["Same scheme, host and port: no CORS involved"], [], []);
        }
        var reasons = new List<string>();
        if (method is not ("GET" or "HEAD" or "POST")) reasons.Add($"Method {method} isn't GET, HEAD or POST");
        var custom = headers.Where(h => !SafelistedHeaders.Contains(h)).ToList();
        if (custom.Count > 0) reasons.Add("Non-safelisted request headers: " + string.Join(", ", custom));
        var ct = contentType.Split(';')[0].Trim();
        if (ct.Length > 0 && !SimpleContentTypes.Contains(ct)) reasons.Add($"Content-Type {ct} isn't form, multipart or text/plain");
        var allowOrigin = credentials || origin.Length == 0 ? (origin.Length > 0 ? origin : "<the Origin>") : origin + "  (or * for public data)";
        var preflight = new List<string>();
        if (reasons.Count > 0)
        {
            var requested = custom.Concat(ct.Length > 0 && !SimpleContentTypes.Contains(ct) ? ["content-type"] : Array.Empty<string>())
                .Select(h => h.ToLowerInvariant()).Distinct().ToList();
            preflight.Add("Access-Control-Allow-Origin: " + allowOrigin);
            preflight.Add("Access-Control-Allow-Methods: " + method);
            if (requested.Count > 0) preflight.Add("Access-Control-Allow-Headers: " + string.Join(", ", requested));
            if (credentials) preflight.Add("Access-Control-Allow-Credentials: true");
            preflight.Add("Access-Control-Max-Age: 600  (optional: caches the preflight)");
        }
        var response = new List<string> { "Access-Control-Allow-Origin: " + allowOrigin };
        if (credentials) response.Add("Access-Control-Allow-Credentials: true");
        if (credentials || origin.Length > 0) response.Add("Vary: Origin");
        response.Add("Access-Control-Expose-Headers: <headers scripts must read>  (optional)");
        return (false, reasons.Count > 0, reasons, preflight, response);
    }

}
