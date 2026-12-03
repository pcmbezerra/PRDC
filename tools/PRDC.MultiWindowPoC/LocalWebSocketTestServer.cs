using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace PRDC.MultiWindowPoC;

internal sealed class LocalWebSocketTestServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, PortalSocketMetrics> _portalMetrics = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Task> _socketTasks = [];
    private Task? _acceptLoopTask;
    private int _connectionSeq;

    public LocalWebSocketTestServer()
    {
        Port = AllocateLoopbackPort();
        BaseUri = new Uri($"http://127.0.0.1:{Port}/");
        _listener.Prefixes.Add(BaseUri.AbsoluteUri);
    }

    public int Port { get; }
    public Uri BaseUri { get; }

    public Uri GetPortalPageUri(string portalName)
    {
        return new Uri(BaseUri, $"session?portal={Uri.EscapeDataString(portalName)}");
    }

    public void Start()
    {
        _listener.Start();
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public PortalSocketMetrics GetPortalMetrics(string portalName)
    {
        return _portalMetrics.GetOrAdd(portalName, _ => new PortalSocketMetrics());
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch
        {
            // Encerramento idempotente.
        }

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignora cancelamento.
            }
        }

        Task[] pending;
        lock (_socketTasks)
        {
            pending = [.. _socketTasks];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignora sockets já encerrados.
        }

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            if (context.Request.IsWebSocketRequest && context.Request.Url?.AbsolutePath == "/ws")
            {
                Task wsTask = HandleWebSocketAsync(context, ct);
                lock (_socketTasks)
                {
                    _socketTasks.Add(wsTask);
                }
            }
            else if (context.Request.Url?.AbsolutePath == "/session")
            {
                await ServeSessionHtmlAsync(context);
            }
            else
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
            }
        }
    }

    private static async Task ServeSessionHtmlAsync(HttpListenerContext context)
    {
        string portal = context.Request.QueryString["portal"] ?? "default";
        string escapedPortal = WebUtility.HtmlEncode(portal);

        string html = $$"""
            <!DOCTYPE html>
            <html lang="pt-BR">
            <head>
              <meta charset="utf-8" />
              <title>PRDC MultiWindow PoC - {{escapedPortal}}</title>
              <style>
                html, body { margin: 0; padding: 12px; width: 100%; height: 100%; box-sizing: border-box;
                  background: #10141a; color: #e2e8f0; font-family: Consolas, monospace; font-size: 13px; }
                input { background: #1e293b; color: #fff; border: 1px solid #475569; padding: 6px; width: 280px; }
              </style>
            </head>
            <body>
              <h3>PRDC Multi-Window WebView2 PoC ({{escapedPortal}})</h3>
              <div><input id="pocInput" type="text" placeholder="Teste foco/teclado" /></div>
              <pre id="status"></pre>
              <script>
                (() => {
                  const portal = {{System.Text.Json.JsonSerializer.Serialize(portal)}};
                  const pageInstanceId = (crypto && crypto.randomUUID) ? crypto.randomUUID() : String(Math.random());
                  const timeOrigin = performance.timeOrigin;
                  let ticks = 0;
                  let resizeCount = 0;
                  let wsOpen = false;
                  let wsConnectionId = null;
                  let wsMessages = 0;
                  let wsCloseCount = 0;
                  let keyEvents = 0;

                  localStorage.setItem('poc_portal_marker', portal);
                  document.cookie = 'GUAC_AUTH=TOKEN_' + portal + '; path=/; SameSite=Lax';

                  window.addEventListener('resize', () => { resizeCount++; render(); });

                  const inputEl = document.getElementById('pocInput');
                  inputEl.addEventListener('keydown', () => { keyEvents++; });

                  setInterval(() => {
                    ticks++;
                    if (ws && ws.readyState === WebSocket.OPEN) {
                      ws.send('ping:' + ticks);
                    }
                    render();
                  }, 100);

                  const wsUrl = 'ws://' + location.host + '/ws?portal=' + encodeURIComponent(portal);
                  const ws = new WebSocket(wsUrl);
                  ws.onopen = () => { wsOpen = true; render(); };
                  ws.onmessage = (ev) => {
                    wsMessages++;
                    if (typeof ev.data === 'string' && ev.data.startsWith('welcome:')) {
                      wsConnectionId = ev.data.substring('welcome:'.length);
                    }
                    render();
                  };
                  ws.onclose = () => { wsOpen = false; wsCloseCount++; render(); };

                  function render() {
                    const st = document.getElementById('status');
                    if (st) {
                      st.textContent = JSON.stringify(window.__pocState(), null, 2);
                    }
                  }

                  window.__pocFocusInput = () => {
                    inputEl.focus();
                    return document.activeElement === inputEl;
                  };

                  window.__pocSetInput = (val) => {
                    inputEl.focus();
                    inputEl.value = val;
                    inputEl.dispatchEvent(new KeyboardEvent('keydown', { key: 'a' }));
                    return inputEl.value;
                  };

                  window.__pocState = () => ({
                    portal,
                    pageInstanceId,
                    timeOrigin,
                    ticks,
                    resizeCount,
                    wsOpen,
                    wsConnectionId,
                    wsMessages,
                    wsCloseCount,
                    innerWidth: window.innerWidth,
                    innerHeight: window.innerHeight,
                    screenX: window.screenX,
                    screenY: window.screenY,
                    hasFocus: document.hasFocus(),
                    activeElementId: document.activeElement ? document.activeElement.id : null,
                    localStorageMarker: localStorage.getItem('poc_portal_marker'),
                    cookie: document.cookie,
                    keyEvents,
                    inputValue: inputEl.value
                  });

                  render();
                })();
              </script>
            </body>
            </html>
            """;

        byte[] payload = Encoding.UTF8.GetBytes(html);
        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = payload.Length;
        await context.Response.OutputStream.WriteAsync(payload);
        context.Response.Close();
    }

    private async Task HandleWebSocketAsync(HttpListenerContext context, CancellationToken ct)
    {
        string portal = context.Request.QueryString["portal"] ?? "default";
        PortalSocketMetrics metrics = GetPortalMetrics(portal);
        int id = Interlocked.Increment(ref _connectionSeq);

        HttpListenerWebSocketContext wsContext;
        try
        {
            wsContext = await context.AcceptWebSocketAsync(subProtocol: null);
        }
        catch
        {
            return;
        }

        Interlocked.Increment(ref metrics.TotalAcceptedConnections);
        Interlocked.Increment(ref metrics.ActiveConnections);

        using WebSocket socket = wsContext.WebSocket;
        try
        {
            byte[] welcome = Encoding.UTF8.GetBytes($"welcome:ws-{portal}-{id}");
            await socket.SendAsync(welcome, WebSocketMessageType.Text, endOfMessage: true, ct);

            byte[] buffer = new byte[1024];
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                WebSocketReceiveResult recv = await socket.ReceiveAsync(buffer, ct);
                if (recv.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                Interlocked.Increment(ref metrics.TotalMessagesReceived);
                byte[] echo = Encoding.UTF8.GetBytes("pong");
                await socket.SendAsync(echo, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch
        {
            // Encerramento normal durante teardown ou cancelamento.
        }
        finally
        {
            Interlocked.Decrement(ref metrics.ActiveConnections);
            Interlocked.Increment(ref metrics.TotalClosedConnections);
        }
    }

    private static int AllocateLoopbackPort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

internal sealed class PortalSocketMetrics
{
    public int TotalAcceptedConnections;
    public int ActiveConnections;
    public int TotalClosedConnections;
    public int TotalMessagesReceived;
}
