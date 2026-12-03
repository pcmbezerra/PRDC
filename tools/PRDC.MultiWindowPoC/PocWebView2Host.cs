using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PRDC.MultiWindowPoC;

internal sealed class PocWebView2EnvironmentPool
{
    private const string AdditionalBrowserArguments = "--no-proxy-server";
    private readonly ConcurrentDictionary<Guid, Task<CoreWebView2Environment>> _environments = new();

    public PocWebView2EnvironmentPool(string rootDirectory)
    {
        RootDirectory = rootDirectory;
    }

    public string RootDirectory { get; }

    public string GetPortalUserDataFolder(Guid portalId)
    {
        return Path.Combine(RootDirectory, "WebView2", "portals", portalId.ToString("N"));
    }

    public Task<CoreWebView2Environment> GetOrCreateAsync(Guid portalId)
    {
        return _environments.GetOrAdd(portalId, async id =>
        {
            string folder = GetPortalUserDataFolder(id);
            Directory.CreateDirectory(folder);
            CoreWebView2EnvironmentOptions options = new(AdditionalBrowserArguments);
            return await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: folder,
                options: options);
        });
    }

    public void Clear()
    {
        _environments.Clear();
    }
}

internal sealed class PocWebView2Host : UserControl
{
    private const string RemoteResizeScript =
        """
        (() => {
            try { window.dispatchEvent(new Event('resize')); } catch (e) {}
            try {
                document.querySelectorAll('object.resize-sensor').forEach(sensor => {
                    try {
                        if (sensor.contentDocument && sensor.contentDocument.defaultView) {
                            sensor.contentDocument.defaultView.dispatchEvent(new Event('resize'));
                        }
                    } catch (e) {}
                });
            } catch (e) {}
        })()
        """;

    private sealed class ReparentableWebView2 : WebView2
    {
        public void NotifyAncestorWindowChanged()
        {
            // Usa exclusivamente métodos protected oficiais de System.Windows.Forms.Control
            // (zero reflexão privada em _coreWebView2Controller) para que o WebView2 WinForms
            // faça rebind de eventos do novo Form pai e notifique CoreWebView2Controller.
            OnParentChanged(EventArgs.Empty);
            OnLocationChanged(EventArgs.Empty);
        }

        public void NotifyHostLocationChanged()
        {
            OnLocationChanged(EventArgs.Empty);
        }
    }

    private readonly PocWebView2EnvironmentPool _environmentPool;
    private readonly ReparentableWebView2 _webView = new()
    {
        Dock = DockStyle.Fill,
        DefaultBackgroundColor = Color.FromArgb(16, 20, 26)
    };

    private readonly System.Windows.Forms.Timer _resizeDebounceTimer = new() { Interval = 120 };
    private readonly List<string> _eventLog = [];

    private Form? _trackedOwnerForm;
    private bool _handlersAttached;
    private bool _disposed;

    public PocWebView2Host(PocWebView2EnvironmentPool environmentPool, Guid portalId, string portalLabel)
    {
        _environmentPool = environmentPool;
        PortalId = portalId;
        PortalLabel = portalLabel;

        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(16, 20, 26);

        _webView.HandleCreated += (_, _) =>
        {
            WebViewHandleCreatedCount++;
            LogEvent($"WebView2.HandleCreated #{WebViewHandleCreatedCount} hwnd=0x{_webView.Handle.ToInt64():X}");
        };
        _webView.HandleDestroyed += (_, _) =>
        {
            WebViewHandleDestroyedCount++;
            LogEvent($"WebView2.HandleDestroyed #{WebViewHandleDestroyedCount}");
        };

        Controls.Add(_webView);
        _resizeDebounceTimer.Tick += OnResizeDebounceTick;
    }

    public Guid PortalId { get; }
    public string PortalLabel { get; }
    public WebView2 InnerWebView => _webView;
    public CoreWebView2? CoreWebView2 => _webView.CoreWebView2;
    public int? BrowserProcessId => _webView.CoreWebView2 is null ? null : (int)_webView.CoreWebView2.BrowserProcessId;
    public bool IsInitialized { get; private set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool SyncOwnerFormMoveToController { get; set; } = true;

    public int WebViewHandleCreatedCount { get; private set; }
    public int WebViewHandleDestroyedCount { get; private set; }
    public int NavigationStartingCount { get; private set; }
    public int NavigationCompletedCount { get; private set; }
    public int SourceChangedCount { get; private set; }
    public int HistoryChangedCount { get; private set; }
    public int ProcessFailedCount { get; private set; }
    public int ProtocolWebResourceCount { get; private set; }
    public int ControllerPositionSyncCount { get; private set; }

    public IReadOnlyList<string> EventLog => _eventLog;

    public event Action<string>? DiagnosticEvent;

    public async Task InitializeAndNavigateAsync(Uri targetUri)
    {
        if (!IsHandleCreated)
        {
            CreateControl();
        }

        if (!IsInitialized)
        {
            CoreWebView2Environment env = await _environmentPool.GetOrCreateAsync(PortalId);
            await _webView.EnsureCoreWebView2Async(env);
            AttachCoreEvents();
            IsInitialized = true;
            LogEvent($"CoreWebView2 inicializado (Portal={PortalLabel}, PID={BrowserProcessId})");
        }

        BindToCurrentTopLevelForm();

        TaskCompletionSource<bool> navigationDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnInitialCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            _webView.CoreWebView2!.NavigationCompleted -= OnInitialCompleted;
            navigationDone.TrySetResult(e.IsSuccess);
        }

        _webView.CoreWebView2!.NavigationCompleted += OnInitialCompleted;
        _webView.CoreWebView2.Navigate(targetUri.AbsoluteUri);

        Task completed = await Task.WhenAny(navigationDone.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        if (completed != navigationDone.Task)
        {
            _webView.CoreWebView2.NavigationCompleted -= OnInitialCompleted;
            throw new TimeoutException($"Timeout aguardando carregamento de {targetUri}.");
        }

        bool success = await navigationDone.Task;
        if (!success)
        {
            throw new InvalidOperationException($"Navegação falhou para {targetUri}.");
        }
    }

    public async Task<string> ExecuteScriptAsync(string script)
    {
        if (!IsInitialized || _webView.CoreWebView2 is null || _disposed || IsDisposed)
        {
            throw new InvalidOperationException("WebView2 não inicializado.");
        }

        return await _webView.CoreWebView2.ExecuteScriptAsync(script);
    }

    public void OnReparentedToWindow(Form? newTopLevelForm)
    {
        RebindOwnerForm(newTopLevelForm);
        if (SyncOwnerFormMoveToController)
        {
            NotifyAncestorWindowChanged();
        }

        TriggerRemoteResize();
    }

    public bool NotifyAncestorWindowChanged()
    {
        if (!IsInitialized || _disposed || IsDisposed || _webView.IsDisposed)
        {
            return false;
        }

        _webView.NotifyAncestorWindowChanged();
        ControllerPositionSyncCount++;
        return true;
    }

    public bool NotifyControllerPositionChanged()
    {
        if (!IsInitialized || _disposed || IsDisposed || _webView.IsDisposed)
        {
            return false;
        }

        _webView.NotifyHostLocationChanged();
        ControllerPositionSyncCount++;
        return true;
    }

    public void FocusWebView()
    {
        if (_disposed || IsDisposed || _webView.IsDisposed)
        {
            return;
        }

        _webView.Focus();
    }

    public void TriggerRemoteResize()
    {
        if (!IsInitialized || _disposed || IsDisposed)
        {
            return;
        }

        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        TriggerRemoteResize();
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            RebindOwnerForm(null);
            _resizeDebounceTimer.Stop();
            _resizeDebounceTimer.Dispose();
            DetachCoreEvents();
            _webView.Dispose();
        }

        base.Dispose(disposing);
    }

    private void AttachCoreEvents()
    {
        if (_handlersAttached || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.NavigationStarting += OnNavigationStarting;
        _webView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
        _webView.CoreWebView2.SourceChanged += OnSourceChanged;
        _webView.CoreWebView2.HistoryChanged += OnHistoryChanged;
        _webView.CoreWebView2.ProcessFailed += OnProcessFailed;
        _webView.CoreWebView2.WebResourceResponseReceived += OnWebResourceResponseReceived;
        _handlersAttached = true;
    }

    private void DetachCoreEvents()
    {
        if (!_handlersAttached || _webView.IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
        _webView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
        _webView.CoreWebView2.SourceChanged -= OnSourceChanged;
        _webView.CoreWebView2.HistoryChanged -= OnHistoryChanged;
        _webView.CoreWebView2.ProcessFailed -= OnProcessFailed;
        _webView.CoreWebView2.WebResourceResponseReceived -= OnWebResourceResponseReceived;
        _handlersAttached = false;
    }

    private void BindToCurrentTopLevelForm()
    {
        RebindOwnerForm(FindForm());
    }

    private void RebindOwnerForm(Form? newForm)
    {
        if (ReferenceEquals(_trackedOwnerForm, newForm))
        {
            return;
        }

        if (_trackedOwnerForm is not null)
        {
            _trackedOwnerForm.Move -= OnOwnerFormMoved;
            _trackedOwnerForm.LocationChanged -= OnOwnerFormMoved;
        }

        _trackedOwnerForm = newForm;

        if (_trackedOwnerForm is not null)
        {
            _trackedOwnerForm.Move += OnOwnerFormMoved;
            _trackedOwnerForm.LocationChanged += OnOwnerFormMoved;
        }
    }

    private void OnOwnerFormMoved(object? sender, EventArgs e)
    {
        if (SyncOwnerFormMoveToController)
        {
            NotifyControllerPositionChanged();
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        NavigationStartingCount++;
        LogEvent($"NavigationStarting #{NavigationStartingCount} uri={SanitizeUri(e.Uri)}");
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        NavigationCompletedCount++;
        LogEvent($"NavigationCompleted #{NavigationCompletedCount} ok={e.IsSuccess}");
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        SourceChangedCount++;
        LogEvent($"SourceChanged #{SourceChangedCount} isNewDoc={e.IsNewDocument}");
    }

    private void OnHistoryChanged(object? sender, object e)
    {
        HistoryChangedCount++;
        LogEvent($"HistoryChanged #{HistoryChangedCount}");
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        ProcessFailedCount++;
        LogEvent($"ProcessFailed #{ProcessFailedCount} kind={e.ProcessFailedKind}");
    }

    private void OnWebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        string uri = e.Request.Uri;
        if (uri.Contains("/tunnel", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("/websocket-tunnel", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("/api/tokens", StringComparison.OrdinalIgnoreCase)
            || uri.Contains("/ws", StringComparison.OrdinalIgnoreCase))
        {
            ProtocolWebResourceCount++;
            LogEvent($"WebResource({e.Response.StatusCode}) {SanitizeUri(uri)}");
        }
    }

    private async void OnResizeDebounceTick(object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();
        if (!IsInitialized || _disposed || IsDisposed || _webView.IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(RemoteResizeScript);
        }
        catch
        {
            // Ignora erro caso controle esteja sendo fechado.
        }
    }

    private static string SanitizeUri(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed))
        {
            return "<uri>";
        }

        // Nunca registra query string/fragmento (pode conter tokens).
        return $"{parsed.Scheme}://{parsed.Host}:{parsed.Port}{parsed.AbsolutePath}";
    }

    private void LogEvent(string message)
    {
        string entry = $"[{DateTime.Now:HH:mm:ss.fff}] [WV2:{PortalLabel}] {message}";
        _eventLog.Add(entry);
        DiagnosticEvent?.Invoke(entry);
    }
}
