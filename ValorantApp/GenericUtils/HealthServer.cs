using System.Net;
using System.Text;

namespace ValorantApp.GenericUtils
{
    /// <summary>
    /// Liveness endpoint for the container probe (#257): GET /healthz is 200 while <c>healthy</c> returns true, else 503.
    /// Its own listener because prometheus-net's MetricServer serves one path, and two listeners cannot share a port on Linux.
    /// The body never carries names or IDs.
    /// </summary>
    public sealed class HealthServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Func<bool> _healthy;

        /// <param name="host">"+" listens on every interface (needed in a container); tests pass "localhost".</param>
        public HealthServer(int port, Func<bool> healthy, string host = "+")
        {
            _healthy = healthy;
            _listener.Prefixes.Add($"http://{host}:{port}/healthz/");
        }

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is ObjectDisposedException or HttpListenerException)
                {
                    return; // stopped
                }

                try
                {
                    bool ok = _healthy();
                    byte[] body = Encoding.UTF8.GetBytes(ok ? "ok" : "stalled");
                    context.Response.StatusCode = ok ? 200 : 503;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
                catch (Exception)
                {
                    // A client that disconnects mid-response must not end the probe endpoint.
                    context.Response.Abort();
                }
            }
        }

        public void Dispose() => _listener.Close();
    }
}
