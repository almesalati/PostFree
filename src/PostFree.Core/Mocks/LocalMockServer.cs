using System.Net;
using System.Text;

namespace PostFree.Core.Mocks;

/// <summary>Serves a <see cref="MockMatcher"/> on http://localhost:{port}/ (localhost needs no URL ACL).</summary>
public sealed class LocalMockServer(MockMatcher matcher, int port) : IDisposable
{
    static readonly HashSet<string> HopHeaders = new(["Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive"], StringComparer.OrdinalIgnoreCase);

    HttpListener? _listener;

    /// <summary>Swap when the collection changes; takes effect on the next request.</summary>
    public MockMatcher Matcher { get; set; } = matcher;
    public int Port => port;
    public string BaseUrl => $"http://localhost:{port}/";
    public bool IsRunning => _listener?.IsListening == true;

    public void Start()
    {
        if (IsRunning) return;
        var listener = new HttpListener();
        listener.Prefixes.Add(BaseUrl);
        listener.Start();
        _listener = listener;
        _ = Task.Run(() => Loop(listener));
    }

    public void Stop()
    {
        _listener?.Close();
        _listener = null;
    }

    public void Dispose() => Stop();

    async Task Loop(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; } // stopped
            _ = Task.Run(() => Serve(ctx));
        }
    }

    void Serve(HttpListenerContext ctx)
    {
        var res = ctx.Response;
        try
        {
            string? requestBody = null;
            if (ctx.Request.HasEntityBody)
            {
                using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                requestBody = reader.ReadToEnd(); // NOTE: unbounded; a local mock serves the user's own client
            }
            var mock = Matcher.Match(ctx.Request.HttpMethod, ctx.Request.Url!.PathAndQuery, name => ctx.Request.Headers[name], requestBody);
            res.StatusCode = mock.Status;
            foreach (var h in mock.Headers)
            {
                if (HopHeaders.Contains(h.Key)) continue;
                if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) res.ContentType = h.Value;
                else try { res.Headers[h.Key] = h.Value; } catch (ArgumentException) { } // header HttpListener won't let us set
            }
            var body = Encoding.UTF8.GetBytes(mock.Body);
            res.ContentLength64 = body.Length;
            res.OutputStream.Write(body);
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // client went away or server stopped mid-response
        }
        finally
        {
            try { res.Close(); } catch (ObjectDisposedException) { }
        }
    }
}
