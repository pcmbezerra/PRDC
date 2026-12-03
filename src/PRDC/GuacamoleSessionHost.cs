using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PRDC;

internal sealed class GuacamoleSessionHost : UserControl
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private const string RuntimeMissingMessage =
        "O Microsoft Edge WebView2 Runtime é necessário para abrir sessões do Apache Guacamole dentro do PRDC.";

    private const string RemoteResizeScript =
        """
        (() => {
            try {
                window.dispatchEvent(new Event('resize'));
            } catch (e) {}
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
            // Usa exclusivamente métodos protected oficiais de Control (sem reflexão privada)
            // para sincronizar o WebView2 com o Form pai após reparenting de ancestral.
            OnParentChanged(EventArgs.Empty);
            OnLocationChanged(EventArgs.Empty);
        }

        public void NotifyHostLocationChanged()
        {
            OnLocationChanged(EventArgs.Empty);
        }
    }

    private readonly ReparentableWebView2 _webView = new()
    {
        Dock = DockStyle.Fill,
        DefaultBackgroundColor = Color.FromArgb(16, 20, 26)
    };

    private readonly System.Windows.Forms.Timer _resizeDebounceTimer = new()
    {
        Interval = 250
    };

    private Form? _trackedOwnerForm;
    private Task? _initializationTask;
    private bool _coreWebView2Initialized;
    private bool _handlersAttached;
    private bool _connectionRequested;
    private bool _disposed;
    private string _lastStateMessage = string.Empty;

    public Guid PortalId { get; }

    public GuacamoleSessionHost(GuacamoleConnectionReference connectionReference, Guid? portalId = null)
    {
        ArgumentNullException.ThrowIfNull(connectionReference);

        PortalId = portalId ?? connectionReference.PortalId ?? Guid.Empty;
        ConnectionReference = connectionReference;
        TargetClientUri = connectionReference.BuildClientUri();

        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(16, 20, 26);
        Controls.Add(_webView);

        _resizeDebounceTimer.Tick += OnResizeDebounceTimerTick;
    }

    public event EventHandler<RdpConnectionStateChangedEventArgs>? ConnectionStateChanged;

    public RdpConnectionState ConnectionState { get; private set; } = RdpConnectionState.Disconnected;

    public GuacamoleConnectionReference ConnectionReference { get; }

    public Uri TargetClientUri { get; }

    internal WebView2 InnerWebView => _webView;

    internal void NotifyHostWindowChanged(Form? newTopLevelForm)
    {
        if (_disposed || IsDisposed || Disposing || _webView.IsDisposed)
        {
            return;
        }

        RebindOwnerForm(newTopLevelForm ?? FindForm());
        _webView.NotifyAncestorWindowChanged();
        ScheduleResizeNotification();
    }

    public async Task ConnectAsync()
    {
        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        _connectionRequested = true;
        SetState(RdpConnectionState.Connecting, $"Conectando a {ConnectionReference.DisplayName} via Guacamole...");

        try
        {
            await EnsureCoreWebView2InitializedAsync();
            if (!CanNavigate())
            {
                return;
            }

            _webView.CoreWebView2!.Navigate(TargetClientUri.AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            _connectionRequested = false;
            SetState(RdpConnectionState.Disconnected, RuntimeMissingMessage);
            throw new InvalidOperationException(RuntimeMissingMessage, exception);
        }
        catch (Exception) when (_disposed || IsDisposed || Disposing)
        {
            // Aba/host descartado durante a inicialização assíncrona (ex.: ObjectDisposedException, InvalidOperationException, COMException E_ABORT).
        }
        catch (Exception exception)
        {
            _connectionRequested = false;
            SetState(
                RdpConnectionState.Disconnected,
                $"Falha ao iniciar o WebView2 para {ConnectionReference.DisplayName}: {exception.Message}");
            throw;
        }
    }

    public async Task ReconnectAsync()
    {
        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        _connectionRequested = true;
        SetState(RdpConnectionState.Connecting, $"Reconectando a {ConnectionReference.DisplayName} via Guacamole...");

        try
        {
            await EnsureCoreWebView2InitializedAsync();
            if (!CanNavigate())
            {
                return;
            }

            string currentSource = _webView.CoreWebView2!.Source;
            if (string.Equals(currentSource, TargetClientUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            {
                _webView.CoreWebView2.Reload();
            }
            else
            {
                _webView.CoreWebView2.Navigate(TargetClientUri.AbsoluteUri);
            }
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            _connectionRequested = false;
            SetState(RdpConnectionState.Disconnected, RuntimeMissingMessage);
            throw new InvalidOperationException(RuntimeMissingMessage, exception);
        }
        catch (Exception) when (_disposed || IsDisposed || Disposing)
        {
            // Aba/host descartado durante a reconexão assíncrona (ex.: ObjectDisposedException, InvalidOperationException, COMException E_ABORT).
        }
        catch (Exception exception)
        {
            _connectionRequested = false;
            SetState(
                RdpConnectionState.Disconnected,
                $"Falha ao reconectar a {ConnectionReference.DisplayName}: {exception.Message}");
            throw;
        }
    }

    public void DisconnectSession()
    {
        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        _connectionRequested = false;
        _resizeDebounceTimer.Stop();

        try
        {
            if (_coreWebView2Initialized && !_webView.IsDisposed && _webView.CoreWebView2 is not null)
            {
                _webView.CoreWebView2.Navigate("about:blank");
            }
        }
        catch
        {
            // Ignora falhas de navegação ao desconectar.
        }

        SetState(RdpConnectionState.Disconnected, $"Sessão desconectada de {ConnectionReference.DisplayName}.");
    }

    internal static bool IsAllowedUri(Uri baseUri, string? candidateUriString)
    {
        ArgumentNullException.ThrowIfNull(baseUri);

        if (!baseUri.IsAbsoluteUri
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(baseUri.UserInfo)
            || HasUserInfoOrInvalidAuthority(baseUri.OriginalString.Trim(), out _))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidateUriString))
        {
            return false;
        }

        string trimmedCandidate = candidateUriString.Trim();
        if (string.Equals(trimmedCandidate, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (char c in trimmedCandidate)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        if (!Uri.TryCreate(trimmedCandidate, UriKind.Absolute, out Uri? candidateUri))
        {
            return false;
        }

        if (candidateUri.Scheme != Uri.UriSchemeHttp && candidateUri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(candidateUri.UserInfo)
            || HasUserInfoOrInvalidAuthority(trimmedCandidate, out ReadOnlySpan<char> rawPath))
        {
            return false;
        }

        if (!IsSafeNormalizedPath(rawPath) || !IsSafeNormalizedPath(candidateUri.AbsolutePath.AsSpan()))
        {
            return false;
        }

        string requiredPathPrefix = baseUri.AbsolutePath.TrimEnd('/') + "/";

        return string.Equals(candidateUri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidateUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidateUri.DnsSafeHost, baseUri.DnsSafeHost, StringComparison.OrdinalIgnoreCase)
            && candidateUri.Port == baseUri.Port
            && candidateUri.AbsolutePath.StartsWith(requiredPathPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasUserInfoOrInvalidAuthority(string rawUri, out ReadOnlySpan<char> rawPath)
    {
        rawPath = ReadOnlySpan<char>.Empty;
        int schemeSeparator = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator <= 0)
        {
            return true;
        }

        ReadOnlySpan<char> afterScheme = rawUri.AsSpan(schemeSeparator + 3);
        int authorityEnd = afterScheme.IndexOfAny(['/', '\\', '?', '#']);
        ReadOnlySpan<char> authority = authorityEnd < 0 ? afterScheme : afterScheme[..authorityEnd];
        if (authority.IsEmpty || authority.Contains('@'))
        {
            return true;
        }

        if (authorityEnd >= 0 && (afterScheme[authorityEnd] == '/' || afterScheme[authorityEnd] == '\\'))
        {
            ReadOnlySpan<char> fromPath = afterScheme[authorityEnd..];
            int pathEnd = fromPath.IndexOfAny('?', '#');
            rawPath = pathEnd < 0 ? fromPath : fromPath[..pathEnd];
        }

        return false;
    }

    private static bool IsSafeNormalizedPath(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty)
        {
            return true;
        }

        if (path.Contains('\\'))
        {
            return false;
        }

        ReadOnlySpan<char> remaining = path;
        while (!remaining.IsEmpty)
        {
            int slashIndex = remaining.IndexOf('/');
            ReadOnlySpan<char> segment = slashIndex < 0 ? remaining : remaining[..slashIndex];
            remaining = slashIndex < 0 ? ReadOnlySpan<char>.Empty : remaining[(slashIndex + 1)..];

            if (segment.IsEmpty)
            {
                continue;
            }

            if (!IsSafePathSegment(segment))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafePathSegment(ReadOnlySpan<char> rawSegment)
    {
        string current = rawSegment.ToString();

        const int maxDecodePasses = 3;
        for (int pass = 0; pass <= maxDecodePasses; pass++)
        {
            foreach (char ch in current)
            {
                if (char.IsControl(ch) || ch is '/' or '\\')
                {
                    return false;
                }
            }

            int semicolonIndex = current.IndexOf(';');
            ReadOnlySpan<char> baseSegment = semicolonIndex >= 0
                ? current.AsSpan(0, semicolonIndex)
                : current.AsSpan();

            if (baseSegment is "." or "..")
            {
                return false;
            }

            if (!current.Contains('%'))
            {
                return true;
            }

            if (pass == maxDecodePasses || !TryPercentDecodeUtf8Once(current, out string decoded))
            {
                return false;
            }

            current = decoded;
        }

        return false;
    }

    private static bool TryPercentDecodeUtf8Once(string input, out string decoded)
    {
        decoded = string.Empty;
        byte[] buffer = new byte[Encoding.UTF8.GetMaxByteCount(input.Length)];
        int byteCount = 0;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '%')
            {
                if (i + 2 >= input.Length
                    || !Uri.IsHexDigit(input[i + 1])
                    || !Uri.IsHexDigit(input[i + 2]))
                {
                    return false;
                }

                int hi = FromHexDigit(input[i + 1]);
                int lo = FromHexDigit(input[i + 2]);
                buffer[byteCount++] = (byte)((hi << 4) | lo);
                i += 2;
            }
            else if (c <= 0x7F)
            {
                buffer[byteCount++] = (byte)c;
            }
            else if (char.IsSurrogate(c))
            {
                if (i + 1 >= input.Length || !char.IsSurrogatePair(c, input[i + 1]))
                {
                    return false;
                }

                byteCount += StrictUtf8.GetBytes(input.AsSpan(i, 2), buffer.AsSpan(byteCount));
                i++;
            }
            else
            {
                byteCount += StrictUtf8.GetBytes(input.AsSpan(i, 1), buffer.AsSpan(byteCount));
            }
        }

        try
        {
            decoded = StrictUtf8.GetString(buffer, 0, byteCount);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static int FromHexDigit(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => 0
    };

    internal static bool IsTunnelProtocolUri(Uri baseUri, string? requestUriString)
    {
        if (!IsAllowedUri(baseUri, requestUriString)
            || !Uri.TryCreate(requestUriString, UriKind.Absolute, out Uri? requestUri))
        {
            return false;
        }

        string basePrefix = baseUri.AbsolutePath.TrimEnd('/') + "/api/session/tunnels/";
        const string protocolSuffix = "/protocol";

        string path = requestUri.AbsolutePath;
        if (!path.StartsWith(basePrefix, StringComparison.OrdinalIgnoreCase)
            || !path.EndsWith(protocolSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int uuidLength = path.Length - basePrefix.Length - protocolSuffix.Length;
        if (uuidLength <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> uuidSegment = path.AsSpan(basePrefix.Length, uuidLength);
        return !uuidSegment.IsWhiteSpace() && !uuidSegment.Contains('/');
    }

    internal static bool IsTokensUri(Uri baseUri, string? requestUriString)
    {
        if (!IsAllowedUri(baseUri, requestUriString)
            || !Uri.TryCreate(requestUriString, UriKind.Absolute, out Uri? requestUri))
        {
            return false;
        }

        string expectedPath = baseUri.AbsolutePath.TrimEnd('/') + "/api/tokens";
        return string.Equals(requestUri.AbsolutePath, expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            base.Dispose(disposing);
            return;
        }

        _disposed = true;
        _connectionRequested = false;

        if (disposing)
        {
            RebindOwnerForm(null);

            try
            {
                _resizeDebounceTimer.Stop();
                _resizeDebounceTimer.Tick -= OnResizeDebounceTimerTick;
                _resizeDebounceTimer.Dispose();
            }
            catch
            {
                // Ignora falhas de descarte do timer de debounce.
            }

            try
            {
                if (!_webView.IsDisposed && _webView.CoreWebView2 is not null)
                {
                    DetachCoreWebView2Handlers(_webView.CoreWebView2);
                    _webView.CoreWebView2.Navigate("about:blank");
                }
            }
            catch
            {
                // Ignora falhas de limpeza durante o dispose.
            }

            try
            {
                if (!_webView.IsDisposed)
                {
                    _webView.Dispose();
                }
            }
            catch
            {
                // Ignora falhas de dispose do controle nativo.
            }
        }

        base.Dispose(disposing);
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        ScheduleResizeNotification();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            RebindOwnerForm(FindForm());
            ScheduleResizeNotification();
        }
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

        if (_trackedOwnerForm is not null && !_trackedOwnerForm.IsDisposed)
        {
            _trackedOwnerForm.Move += OnOwnerFormMoved;
            _trackedOwnerForm.LocationChanged += OnOwnerFormMoved;
        }
    }

    private void OnOwnerFormMoved(object? sender, EventArgs e)
    {
        if (_disposed || IsDisposed || Disposing || _webView.IsDisposed)
        {
            return;
        }

        _webView.NotifyHostLocationChanged();
    }

    private void ScheduleResizeNotification()
    {
        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        if (!_coreWebView2Initialized || _webView.IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        if (ConnectionState is not (RdpConnectionState.Connected or RdpConnectionState.LoggedIn))
        {
            return;
        }

        _resizeDebounceTimer.Stop();
        _resizeDebounceTimer.Start();
    }

    private async void OnResizeDebounceTimerTick(object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();

        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        if (!_coreWebView2Initialized || _webView.IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        if (ConnectionState is not (RdpConnectionState.Connected or RdpConnectionState.LoggedIn))
        {
            return;
        }

        if (ClientSize.Width <= 0 || ClientSize.Height <= 0)
        {
            return;
        }

        try
        {
            string currentSource = _webView.CoreWebView2.Source;
            if (!IsAllowedUri(ConnectionReference.BaseUri, currentSource)
                || string.Equals(currentSource, "about:blank", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await _webView.CoreWebView2.ExecuteScriptAsync(RemoteResizeScript);
        }
        catch
        {
            // Ignora falhas transitórias de execução de script durante redimensionamento ou descarte.
        }
    }

    private bool CanNavigate()
    {
        return !_disposed
            && !IsDisposed
            && !Disposing
            && _connectionRequested
            && !_webView.IsDisposed
            && _webView.CoreWebView2 is not null;
    }

    private Task EnsureCoreWebView2InitializedAsync()
    {
        if (_coreWebView2Initialized && !_webView.IsDisposed && _webView.CoreWebView2 is not null)
        {
            return Task.CompletedTask;
        }

        if (_initializationTask is null || _initializationTask.IsFaulted || _initializationTask.IsCanceled)
        {
            _initializationTask = InitializeCoreWebView2InternalAsync();
        }

        return _initializationTask;
    }

    private async Task InitializeCoreWebView2InternalAsync()
    {
        CoreWebView2Environment environment = PortalId != Guid.Empty
            ? await WebView2EnvironmentPool.GetOrCreateForPortalAsync(PortalId)
            : await WebView2EnvironmentProvider.GetOrCreateAsync();
        if (_disposed || IsDisposed || Disposing || _webView.IsDisposed)
        {
            return;
        }

        await _webView.EnsureCoreWebView2Async(environment);
        if (_disposed || IsDisposed || Disposing || _webView.IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        if (!_coreWebView2Initialized)
        {
            ConfigureCoreWebView2(_webView.CoreWebView2);
            _coreWebView2Initialized = true;
        }
    }

    private void ConfigureCoreWebView2(CoreWebView2 coreWebView2)
    {
        CoreWebView2Settings settings = coreWebView2.Settings;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
#if !DEBUG
        settings.AreDevToolsEnabled = false;
#endif

        if (!_handlersAttached)
        {
            coreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
            coreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
            coreWebView2.SourceChanged += CoreWebView2_SourceChanged;
            coreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
            coreWebView2.PermissionRequested += CoreWebView2_PermissionRequested;
            coreWebView2.WebResourceResponseReceived += CoreWebView2_WebResourceResponseReceived;
            coreWebView2.ProcessFailed += CoreWebView2_ProcessFailed;
            _handlersAttached = true;
        }
    }

    private void DetachCoreWebView2Handlers(CoreWebView2 coreWebView2)
    {
        if (!_handlersAttached)
        {
            return;
        }

        _handlersAttached = false;
        coreWebView2.NavigationStarting -= CoreWebView2_NavigationStarting;
        coreWebView2.NavigationCompleted -= CoreWebView2_NavigationCompleted;
        coreWebView2.SourceChanged -= CoreWebView2_SourceChanged;
        coreWebView2.NewWindowRequested -= CoreWebView2_NewWindowRequested;
        coreWebView2.PermissionRequested -= CoreWebView2_PermissionRequested;
        coreWebView2.WebResourceResponseReceived -= CoreWebView2_WebResourceResponseReceived;
        coreWebView2.ProcessFailed -= CoreWebView2_ProcessFailed;
    }

    private void CoreWebView2_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs eventArgs)
    {
        if (_disposed || IsDisposed || Disposing)
        {
            eventArgs.Cancel = true;
            return;
        }

        if (!IsAllowedUri(ConnectionReference.BaseUri, eventArgs.Uri))
        {
            eventArgs.Cancel = true;
            return;
        }

        if (_connectionRequested
            && !string.Equals(eventArgs.Uri, "about:blank", StringComparison.OrdinalIgnoreCase)
            && ConnectionState == RdpConnectionState.Disconnected)
        {
            SetState(RdpConnectionState.Connecting, $"Carregando sessão Guacamole para {ConnectionReference.DisplayName}...");
        }
    }

    private void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs eventArgs)
    {
        if (!CanNavigate())
        {
            return;
        }

        string currentSource;
        try
        {
            currentSource = _webView.CoreWebView2!.Source;
        }
        catch
        {
            return;
        }

        if (string.Equals(currentSource, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!eventArgs.IsSuccess)
        {
            if (eventArgs.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
            {
                return;
            }

            _connectionRequested = false;
            SetState(
                RdpConnectionState.Disconnected,
                $"Não foi possível carregar a sessão do Apache Guacamole ({ConnectionReference.DisplayName}: {eventArgs.WebErrorStatus}).");
            return;
        }

        if (ConnectionState == RdpConnectionState.Connecting)
        {
            SetState(
                RdpConnectionState.Connected,
                $"Conectado ao Guacamole ({ConnectionReference.DisplayName}); aguardando abertura do túnel...");
            ScheduleResizeNotification();
        }
    }

    private void CoreWebView2_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs eventArgs)
    {
        if (_disposed || IsDisposed || Disposing || _webView.IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            string currentSource = _webView.CoreWebView2.Source;
            if (!IsAllowedUri(ConnectionReference.BaseUri, currentSource))
            {
                _connectionRequested = false;
                _webView.CoreWebView2.Navigate("about:blank");
                SetState(RdpConnectionState.Disconnected, $"Navegação bloqueada fora do escopo do Guacamole ({ConnectionReference.DisplayName}).");
            }
        }
        catch
        {
            // Ignora falhas de acesso ao Source durante o descarte.
        }
    }

    private void CoreWebView2_WebResourceResponseReceived(
        object? sender,
        CoreWebView2WebResourceResponseReceivedEventArgs eventArgs)
    {
        if (!CanNavigate())
        {
            return;
        }

        try
        {
            int statusCode = eventArgs.Response.StatusCode;
            if (statusCode != 200)
            {
                return;
            }

            string requestUri = eventArgs.Request.Uri;
            if (IsTunnelProtocolUri(ConnectionReference.BaseUri, requestUri))
            {
                SetState(
                    RdpConnectionState.LoggedIn,
                    $"Sessão Guacamole ativa em {ConnectionReference.DisplayName}.");
                ScheduleResizeNotification();
                return;
            }

            if (string.Equals(eventArgs.Request.Method, "POST", StringComparison.OrdinalIgnoreCase)
                && IsTokensUri(ConnectionReference.BaseUri, requestUri))
            {
                string currentSource = _webView.CoreWebView2!.Source;
                if (!currentSource.EndsWith(TargetClientUri.Fragment, StringComparison.Ordinal))
                {
                    _webView.CoreWebView2.Navigate(TargetClientUri.AbsoluteUri);
                }
            }
        }
        catch
        {
            // Protege contra ObjectDisposedException/COMException em Dispose concorrente.
        }
    }

    private void CoreWebView2_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs eventArgs)
    {
        eventArgs.Handled = true;

        try
        {
            if (CanNavigate() && IsAllowedUri(ConnectionReference.BaseUri, eventArgs.Uri))
            {
                _webView.CoreWebView2!.Navigate(eventArgs.Uri);
            }
        }
        catch
        {
            // Ignora falhas de navegação em janelas interceptadas durante o descarte.
        }
    }

    private void CoreWebView2_PermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs eventArgs)
    {
        eventArgs.State = eventArgs.PermissionKind switch
        {
            CoreWebView2PermissionKind.ClipboardRead => CoreWebView2PermissionState.Default,
            CoreWebView2PermissionKind.Camera => CoreWebView2PermissionState.Deny,
            CoreWebView2PermissionKind.Microphone => CoreWebView2PermissionState.Deny,
            CoreWebView2PermissionKind.Geolocation => CoreWebView2PermissionState.Deny,
            CoreWebView2PermissionKind.Notifications => CoreWebView2PermissionState.Deny,
            CoreWebView2PermissionKind.OtherSensors => CoreWebView2PermissionState.Deny,
            _ => CoreWebView2PermissionState.Deny
        };
    }

    private void CoreWebView2_ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs eventArgs)
    {
        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        _connectionRequested = false;
        SetState(
            RdpConnectionState.Disconnected,
            $"O processo do WebView2 falhou ({eventArgs.ProcessFailedKind}).");
    }

    private void SetState(RdpConnectionState state, string message)
    {
        if (_disposed || IsDisposed || Disposing)
        {
            return;
        }

        if (ConnectionState == state && string.Equals(_lastStateMessage, message, StringComparison.Ordinal))
        {
            return;
        }

        ConnectionState = state;
        _lastStateMessage = message;
        ConnectionStateChanged?.Invoke(this, new RdpConnectionStateChangedEventArgs(state, message));
    }
}
