using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace PRDC.MultiWindowPoC;

internal sealed class PocRdpHost : AxHost
{
    private const int MinimumSessionDimension = 200;

    private static readonly (string Name, string Clsid)[] CandidateClsids =
    [
        ("MsRdpClient11NotSafeForScripting", "A0C63C30-F08D-4AB4-907C-34905D770C7D"),
        ("MsRdpClient10NotSafeForScripting", "C0E51A88-2620-4895-A43D-B1A832D3A8D3"),
        ("MsRdpClient9NotSafeForScripting", "8B918B82-7985-4C24-89DF-C33AD2BBFBCD"),
        ("MsRdpClient8NotSafeForScripting", "5F681803-2900-4C43-A1CC-CF405404A676"),
        ("MsRdpClient7NotSafeForScripting", "A9D7038D-B5ED-472E-9C47-94BEA90A5910"),
        ("MsRdpClient6NotSafeForScripting", "4EB89FF4-7F78-4A0F-8B8D-2BF02E94E4B2")
    ];

    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = 250 };
    private readonly List<string> _eventLog = [];

    private object? _client;
    private ConnectionPointCookie? _eventCookie;
    private RdpEventSink? _eventSink;
    private Size _lastAppliedSize;
    private bool _disposed;

    private PocRdpHost(string clsidName, string clsid)
        : base(clsid)
    {
        ActiveXClassName = clsidName;
        ActiveXClsid = clsid;
        Dock = DockStyle.Fill;
        _resizeTimer.Tick += (_, _) => ApplySessionSize();
    }

    public string ActiveXClassName { get; }
    public string ActiveXClsid { get; }
    public string Server { get; private set; } = string.Empty;
    public object? OcxInstance => _client;

    public int HandleCreatedCount { get; private set; }
    public int HandleDestroyedCount { get; private set; }
    public int CreateSinkCount { get; private set; }
    public int DetachSinkCount { get; private set; }
    public int OnConnectingCount { get; private set; }
    public int OnConnectedCount { get; private set; }
    public int OnLoginCompleteCount { get; private set; }
    public int OnDisconnectedCount { get; private set; }
    public int OnAutoReconnectedCount { get; private set; }
    public int OnFatalErrorCount { get; private set; }
    public int SizeChangedCount { get; private set; }
    public int? LastDisconnectReason { get; private set; }

    public IReadOnlyList<string> EventLog => _eventLog;

    public event Action<string>? DiagnosticEvent;

    public static PocRdpHost Create()
    {
        Exception? lastError = null;
        foreach ((string name, string clsid) in CandidateClsids)
        {
            if (Type.GetTypeFromCLSID(new Guid(clsid), throwOnError: false) is null)
            {
                continue;
            }

            try
            {
                return new PocRdpHost(name, clsid);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            "Não foi possível instanciar o controle COM mstscax.dll (MsRdpClient).",
            lastError);
    }

    public int ReadNativeConnectedState()
    {
        if (_client is null || _disposed || IsDisposed)
        {
            return 0;
        }

        try
        {
            object? value = GetProperty(_client, "Connected");
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (IsInteropFailure(ex))
        {
            return -1;
        }
    }

    public void ConnectTo(string server, int port = 3389, string? username = null, string? domain = null)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            throw new ArgumentException("Servidor RDP obrigatório.", nameof(server));
        }

        EnsureOcxReady();
        if (_client is null)
        {
            throw new InvalidOperationException("Controle COM RDP indisponível.");
        }

        Server = server.Trim();
        Size size = GetSessionSize();
        SetProperty(_client, "Server", Server);
        SetProperty(_client, "DesktopWidth", size.Width);
        SetProperty(_client, "DesktopHeight", size.Height);
        SetProperty(_client, "ColorDepth", 32);

        if (!string.IsNullOrWhiteSpace(username))
        {
            SetOptionalProperty(_client, "UserName", username.Trim());
        }

        if (!string.IsNullOrWhiteSpace(domain))
        {
            SetOptionalProperty(_client, "Domain", domain.Trim());
        }

        object? advanced = GetOptionalProperty(_client, "AdvancedSettings2");
        if (advanced is not null)
        {
            SetOptionalProperty(advanced, "RDPPort", port);
            SetOptionalProperty(advanced, "SmartSizing", true);
            SetOptionalProperty(advanced, "RedirectClipboard", true);
            SetOptionalProperty(advanced, "EnableCredSspSupport", true);
        }

        object? advanced7 = GetOptionalProperty(_client, "AdvancedSettings7");
        if (advanced7 is not null)
        {
            SetOptionalProperty(advanced7, "EnableCredSspSupport", true);
        }

        object? advanced9 = GetOptionalProperty(_client, "AdvancedSettings9");
        if (advanced9 is not null)
        {
            SetOptionalProperty(advanced9, "EnableAutoReconnect", true);
            SetOptionalProperty(advanced9, "MaxReconnectAttempts", 0);
        }

        LogEvent($"ConnectTo({Server}:{port}) desktop={size.Width}x{size.Height}");
        InvokeMethod(_client, "Connect");
    }

    public void ConfigureLocalTestProperties(string placeholderHost)
    {
        EnsureOcxReady();
        if (_client is null)
        {
            throw new InvalidOperationException("Controle COM RDP não inicializado.");
        }

        Server = placeholderHost;
        SetProperty(_client, "Server", Server);
        Size size = GetSessionSize();
        SetProperty(_client, "DesktopWidth", size.Width);
        SetProperty(_client, "DesktopHeight", size.Height);

        object? advanced = GetOptionalProperty(_client, "AdvancedSettings2");
        if (advanced is not null)
        {
            SetOptionalProperty(advanced, "SmartSizing", true);
            SetOptionalProperty(advanced, "RedirectClipboard", true);
        }
    }

    public string? ReadConfiguredServer()
    {
        if (_client is null || _disposed || IsDisposed)
        {
            return null;
        }

        return GetOptionalProperty(_client, "Server")?.ToString();
    }

    public void DisconnectSession()
    {
        _resizeTimer.Stop();
        if (_client is null || _disposed || IsDisposed)
        {
            return;
        }

        try
        {
            if (ReadNativeConnectedState() != 0)
            {
                LogEvent("DisconnectSession() chamado explicitamente");
                InvokeMethod(_client, "Disconnect");
            }
        }
        catch (Exception ex) when (IsInteropFailure(ex))
        {
            LogEvent($"DisconnectSession erro COM ignorado: {ex.Message}");
        }
    }

    public void EnsureOcxReady()
    {
        if (!IsHandleCreated)
        {
            CreateControl();
        }

        if (_client is null && IsHandleCreated)
        {
            try
            {
                _client = GetOcx();
            }
            catch
            {
                // Será preenchido em AttachInterfaces.
            }
        }
    }

    public void RequestDynamicResize()
    {
        if (_disposed || IsDisposed)
        {
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    protected override void AttachInterfaces()
    {
        base.AttachInterfaces();
        _client = GetOcx();
        LogEvent($"AttachInterfaces ({ActiveXClassName})");
    }

    protected override void CreateSink()
    {
        base.CreateSink();
        CreateSinkCount++;
        if (_client is null)
        {
            try
            {
                _client = GetOcx();
            }
            catch
            {
                return;
            }
        }

        if (_client is not null && _eventCookie is null)
        {
            _eventSink = new RdpEventSink(this);
            _eventCookie = new ConnectionPointCookie(_client, _eventSink, typeof(IRdpClientEvents));
            LogEvent($"CreateSink #{CreateSinkCount}");
        }
    }

    protected override void DetachSink()
    {
        DetachSinkCount++;
        if (_eventCookie is not null)
        {
            try
            {
                _eventCookie.Disconnect();
            }
            catch
            {
                // Ignora desconexão durante teardown.
            }

            _eventCookie = null;
            _eventSink = null;
        }

        LogEvent($"DetachSink #{DetachSinkCount}");
        base.DetachSink();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        HandleCreatedCount++;
        LogEvent($"OnHandleCreated #{HandleCreatedCount} hwnd=0x{Handle.ToInt64():X}");
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        HandleDestroyedCount++;
        LogEvent($"OnHandleDestroyed #{HandleDestroyedCount}");
        base.OnHandleDestroyed(e);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        SizeChangedCount++;
        if (ReadNativeConnectedState() == 1)
        {
            RequestDynamicResize();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            _resizeTimer.Stop();
            _resizeTimer.Dispose();
            DisconnectSession();
        }

        base.Dispose(disposing);
    }

    private void ApplySessionSize()
    {
        _resizeTimer.Stop();
        if (_client is null || _disposed || IsDisposed || ReadNativeConnectedState() != 1)
        {
            return;
        }

        Size sessionSize = GetSessionSize();
        if (sessionSize == _lastAppliedSize)
        {
            return;
        }

        uint physW = (uint)Math.Max(1, Math.Round(sessionSize.Width * 25.4 / Math.Max(96, DeviceDpi)));
        uint physH = (uint)Math.Max(1, Math.Round(sessionSize.Height * 25.4 / Math.Max(96, DeviceDpi)));

        try
        {
            InvokeMethod(
                _client,
                "UpdateSessionDisplaySettings",
                (uint)sessionSize.Width,
                (uint)sessionSize.Height,
                physW,
                physH,
                0u,
                100u,
                100u);
            _lastAppliedSize = sessionSize;
            LogEvent($"UpdateSessionDisplaySettings({sessionSize.Width}x{sessionSize.Height}, dpi={DeviceDpi})");
        }
        catch (Exception ex) when (IsInteropFailure(ex))
        {
            LogEvent($"UpdateSessionDisplaySettings indisponível: {ex.Message}");
        }
    }

    private Size GetSessionSize()
    {
        return new Size(
            Math.Max(MinimumSessionDimension, ClientSize.Width),
            Math.Max(MinimumSessionDimension, ClientSize.Height));
    }

    private void OnConnecting()
    {
        OnConnectingCount++;
        LogEvent($"COM Event: OnConnecting (#{OnConnectingCount})");
    }

    private void OnConnected()
    {
        OnConnectedCount++;
        LogEvent($"COM Event: OnConnected (#{OnConnectedCount})");
        RequestDynamicResize();
    }

    private void OnLoginComplete()
    {
        OnLoginCompleteCount++;
        LogEvent($"COM Event: OnLoginComplete (#{OnLoginCompleteCount})");
        RequestDynamicResize();
    }

    private void OnDisconnected(int reason)
    {
        OnDisconnectedCount++;
        LastDisconnectReason = reason;
        LogEvent($"COM Event: OnDisconnected (reason={reason}, #{OnDisconnectedCount})");
    }

    private void OnFatalError(int errorCode)
    {
        OnFatalErrorCount++;
        LogEvent($"COM Event: OnFatalError (code={errorCode}, #{OnFatalErrorCount})");
    }

    private void OnWarning(int warningCode)
    {
        LogEvent($"COM Event: OnWarning (code={warningCode})");
    }

    private void OnLogonError(int errorCode)
    {
        LogEvent($"COM Event: OnLogonError (code={errorCode})");
    }

    private void OnAutoReconnected()
    {
        OnAutoReconnectedCount++;
        LogEvent($"COM Event: OnAutoReconnected (#{OnAutoReconnectedCount})");
    }

    private void LogEvent(string message)
    {
        string entry = $"[{DateTime.Now:HH:mm:ss.fff}] [RDP] {message}";
        _eventLog.Add(entry);
        DiagnosticEvent?.Invoke(entry);
    }

    private static object? GetOptionalProperty(object target, string propertyName)
    {
        try
        {
            return GetProperty(target, propertyName);
        }
        catch (Exception ex) when (IsInteropFailure(ex))
        {
            return null;
        }
    }

    private static void SetOptionalProperty(object target, string propertyName, object value)
    {
        try
        {
            SetProperty(target, propertyName, value);
        }
        catch (Exception ex) when (IsInteropFailure(ex))
        {
            // Propriedades opcionais variam conforme versão do ActiveX.
        }
    }

    private static object? GetProperty(object target, string propertyName)
    {
        return target.GetType().InvokeMember(
            propertyName,
            BindingFlags.GetProperty,
            binder: null,
            target,
            args: null,
            CultureInfo.InvariantCulture);
    }

    private static void SetProperty(object target, string propertyName, object value)
    {
        target.GetType().InvokeMember(
            propertyName,
            BindingFlags.SetProperty,
            binder: null,
            target,
            [value],
            CultureInfo.InvariantCulture);
    }

    private static void InvokeMethod(object target, string methodName, params object[] args)
    {
        target.GetType().InvokeMember(
            methodName,
            BindingFlags.InvokeMethod,
            binder: null,
            target,
            args.Length == 0 ? null : args,
            CultureInfo.InvariantCulture);
    }

    private static bool IsInteropFailure(Exception ex)
    {
        return ex is COMException
            or InvalidComObjectException
            or MissingMethodException
            or TargetInvocationException;
    }

    [ComImport]
    [Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IRdpClientEvents
    {
        [DispId(1)]
        void OnConnecting();

        [DispId(2)]
        void OnConnected();

        [DispId(3)]
        void OnLoginComplete();

        [DispId(4)]
        void OnDisconnected(int reason);

        [DispId(10)]
        void OnFatalError(int errorCode);

        [DispId(11)]
        void OnWarning(int warningCode);

        [DispId(22)]
        void OnLogonError(int errorCode);

        [DispId(29)]
        void OnAutoReconnected();
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpEventSink(PocRdpHost owner) : StandardOleMarshalObject, IRdpClientEvents
    {
        public void OnConnecting() => owner.OnConnecting();
        public void OnConnected() => owner.OnConnected();
        public void OnLoginComplete() => owner.OnLoginComplete();
        public void OnDisconnected(int reason) => owner.OnDisconnected(reason);
        public void OnFatalError(int errorCode) => owner.OnFatalError(errorCode);
        public void OnWarning(int warningCode) => owner.OnWarning(warningCode);
        public void OnLogonError(int errorCode) => owner.OnLogonError(errorCode);
        public void OnAutoReconnected() => owner.OnAutoReconnected();
    }
}
