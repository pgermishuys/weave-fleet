using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WeaveFleet.E2E.Infrastructure;

/// <summary>
/// A tiny web server on a loopback port the test owns, for what <c>fleet_browser_open</c> shows: every path answers an
/// HTML page naming the path, so a test can tell which page the tab is on.
/// </summary>
public sealed class LoopbackSite : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;

    public LoopbackSite(string name)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Port = port;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }

                var path = context.Request.Url?.AbsolutePath ?? "/";
                var body = Encoding.UTF8.GetBytes($"<!doctype html><title>{name}</title><body style=\"font-family:sans-serif;padding:24px\"><h1 id=\"site\">{name}</h1><p id=\"path\">{path}</p></body>");
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.OutputStream.Write(body);
                context.Response.Close();
            }
        });
    }

    public int Port { get; }

    public string Url(string path = "/") => $"http://127.0.0.1:{Port}{path}";

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await _loop;
    }
}
