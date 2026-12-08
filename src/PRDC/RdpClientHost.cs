using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace PRDC;

internal enum RdpConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    LoggedIn
}

internal sealed class RdpConnectionStateChangedEventArgs(
    RdpConnectionState state,
    string message) : EventArgs
{
    public RdpConnectionState State { get; } = state;

    public string Message { get; } = message;
}

internal sealed class RdpClientHost : AxHost
{
    internal sealed record RdpControlDescriptor(
        string DisplayName,
        string ClassId,
        int VersionNumber,
        bool IsRedistributable);

    private static readonly RdpControlDescriptor[] CandidateControls =
    [
        // 1. MsRdpClient11 (Windows 11 builds modernos)
        new("Microsoft RDP Client Control - version 11", "A0C63C30-F08D-4AB4-907C-34905D770C7D", 11, false),
        new("Microsoft RDP Client Control (redistributable) - version 11", "C0EFA91A-EEB7-41C7-97FA-F0ED645EFB24", 11, true),

        // 2. MsRdpClient10 (Windows 10 / Server 2019 / Server 2022 / Windows 11)
        new("Microsoft RDP Client Control - version 10", "8B918B82-7985-4C24-89DF-C33AD2BBFBCD", 10, false),
        new("Microsoft RDP Client Control (redistributable) - version 10", "301B94BA-5D25-4A12-BFFE-3B6E7A616585", 10, true),

        // 3. MsRdpClient9 (Windows 8.1 / Windows 10 RTM / Server 2016)
        new("Microsoft RDP Client Control - version 9", "A3BC03A0-041D-42E3-AD22-882B7865C9C5", 9, false),
        new("Microsoft RDP Client Control (redistributable) - version 9", "5F681803-2900-4C43-A1CC-CF405404A676", 9, true),

        // 4. MsRdpClient8 (Windows 8 / Server 2012)
        new("Microsoft RDP Client Control - version 8", "54d38bf7-b1ef-4479-9674-1bd6ea465258", 8, false),
        new("Microsoft RDP Client Control (redistributable) - version 8", "a9d7038d-b5ed-472e-9c47-94bea90a5910", 8, true),

        // 5. MsRdpClient7 (Windows 7 SP1 / Server 2008 R2)
        new("Microsoft RDP Client Control - version 7", "d2ea46a7-c2bf-426b-af24-e19c44456399", 7, false),
        new("Microsoft RDP Client Control (redistributable) - version 7", "7390f3d8-0439-4c05-91e3-cf5cb290c3d0", 7, true),

        // 6. MsRdpClient6 (Fallback legado)
        new("Microsoft RDP Client Control - version 6", "4eb2f086-c818-447e-b32c-c51ce2b30d31", 6, false),
        new("Microsoft RDP Client Control (redistributable) - version 6", "4eb89ff4-7f78-4a0f-8b8d-2bf02e94e4b2", 6, true)
    ];

    private static readonly Lazy<RdpControlDescriptor?> ActiveControlDescriptor = new(DiscoverSupportedControl);
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const string NativeInputWindowClassName = "IHWindowClass";
    private const uint PrintWindowRenderFullContent = 0x00000002;
    private const int MinimumSessionDimension = 200;
    private const int LeftWindowsScanCode = 0x5B;
    private const int EnterScanCode = 0x1C;
    private const uint InputKeyboard = 1;
    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventScanCode = 0x0008;
    private readonly System.Windows.Forms.Timer _stateTimer = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = 250 };
    private readonly RdpInputWindowInterceptor _inputWindowInterceptor;
    private ConnectionPointCookie? _eventCookie;
    private RdpClientEventSink? _eventSink;
    private object? _client;
    private bool _connectionRequested;
    private volatile bool _disposed;
    private int _localShortcutDispatchPending;
    private bool _logOffPending;
    private string _lastStateMessage = string.Empty;
    private Size _lastSessionSize;
    private readonly List<string> _sanitizedDiagnosticEvents = [];

    public int LastDisconnectReason { get; private set; }

    public int LastExtendedDisconnectReason { get; private set; }

    public string LastDisconnectDescription { get; private set; } = string.Empty;

    internal IReadOnlyList<string> SanitizedDiagnosticEvents => _sanitizedDiagnosticEvents;

    public static RdpControlDescriptor? ActiveDescriptor => ActiveControlDescriptor.Value;

    public static bool IsRdpAvailable => ActiveControlDescriptor.Value is not null;

    public static string ActiveClassId => GetActiveRdpClassId();

    public static string ActiveVersionName => ActiveControlDescriptor.Value?.DisplayName ?? "Indisponível";

    public static int ActiveVersionNumber => ActiveControlDescriptor.Value?.VersionNumber ?? 0;

    public RdpClientHost() : base(GetActiveRdpClassId())
    {
        Dock = DockStyle.Fill;
        _inputWindowInterceptor = new RdpInputWindowInterceptor(OnNativeInputShortcutIntercepted);
        _stateTimer.Tick += (_, _) => PollState();
        _resizeTimer.Tick += (_, _) => ApplySessionSize();
    }

    internal static string GetActiveRdpClassId()
    {
        string? testOverride = Environment.GetEnvironmentVariable("PRDC_TEST_RDP_CLSID");
        if (!string.IsNullOrWhiteSpace(testOverride))
        {
            if (string.Equals(testOverride, "NONE", StringComparison.OrdinalIgnoreCase))
            {
                throw new COMException(
                    "Nenhuma versão compatível do controle ActiveX do cliente RDP da Microsoft (mstscax.dll) foi encontrada ou pôde ser inicializada neste sistema operacional.",
                    unchecked((int)0x80040111));
            }

            return testOverride.Trim();
        }

        RdpControlDescriptor? descriptor = ActiveControlDescriptor.Value;
        if (descriptor is null)
        {
            throw new COMException(
                "Nenhuma versão compatível do controle ActiveX do cliente RDP da Microsoft (mstscax.dll) foi encontrada ou pôde ser inicializada neste sistema operacional.",
                unchecked((int)0x80040111));
        }

        return descriptor.ClassId;
    }

    private static RdpControlDescriptor? DiscoverSupportedControl()
    {
        return ProbeControlInternal(null);
    }

    internal static RdpControlDescriptor? ProbeControlForTesting(string? excludeVersions = null)
    {
        return ProbeControlInternal(excludeVersions);
    }

    private static RdpControlDescriptor? ProbeControlInternal(string? excludeVersions)
    {
        string? envExclude = Environment.GetEnvironmentVariable("PRDC_TEST_RDP_EXCLUDE_VERSIONS");
        string? effectiveExclude = string.IsNullOrWhiteSpace(excludeVersions) ? envExclude : excludeVersions;

        HashSet<int> excludedVersions = [];
        if (!string.IsNullOrWhiteSpace(effectiveExclude))
        {
            foreach (string part in effectiveExclude.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (int.TryParse(part, out int verNum))
                {
                    excludedVersions.Add(verNum);
                }
            }
        }

        foreach (RdpControlDescriptor candidate in CandidateControls)
        {
            if (excludedVersions.Contains(candidate.VersionNumber))
            {
                continue;
            }

            if (TryProbeControl(candidate.ClassId))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool TryProbeControl(string classId)
    {
        if (!Guid.TryParse(classId, out Guid clsid))
        {
            return false;
        }

        Type? comType = Type.GetTypeFromCLSID(clsid, throwOnError: false);
        if (comType is null)
        {
            return false;
        }

        try
        {
            object? instance = Activator.CreateInstance(comType);
            if (instance is not null)
            {
                if (Marshal.IsComObject(instance))
                {
                    Marshal.ReleaseComObject(instance);
                }

                return true;
            }
        }
        catch (COMException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    public event EventHandler<RdpConnectionStateChangedEventArgs>? ConnectionStateChanged;

    internal event EventHandler<Keys>? LocalShortcutRequested;

    internal IntPtr AttachedInputWindowHandle => _inputWindowInterceptor.Handle;

    public RdpConnectionState ConnectionState { get; private set; }

    public bool IsLogOffPending => _logOffPending;

    public string Server { get; private set; } = string.Empty;

    public override bool PreProcessMessage(ref Message msg)
    {
        if (msg.Msg is WmKeyDown or WmSysKeyDown)
        {
            Keys keyData = ((Keys)(int)msg.WParam & Keys.KeyCode) | ModifierKeys;
            if (IsHostManagedShortcut(keyData) && ProcessCmdKey(ref msg, keyData))
            {
                return true;
            }
        }

        return base.PreProcessMessage(ref msg);
    }

    internal static bool IsHostManagedShortcut(Keys keyData)
    {
        return keyData == (Keys.Control | Keys.Shift | Keys.R)
            || keyData == (Keys.Control | Keys.Shift | Keys.D)
            || keyData == (Keys.Control | Keys.W)
            || keyData == (Keys.Control | Keys.P)
            || keyData == Keys.F11;
    }

    internal static bool IsNativeInputManagedShortcut(Keys keyData)
    {
        return keyData == (Keys.Control | Keys.Shift | Keys.R)
            || keyData == (Keys.Control | Keys.Shift | Keys.D);
    }

    internal bool EnsureInputWindowAttached()
    {
        if (_disposed || IsDisposed || !IsHandleCreated)
        {
            return false;
        }

        IntPtr current = _inputWindowInterceptor.Handle;
        if (current != IntPtr.Zero && IsWindow(current) && IsChild(Handle, current))
        {
            return true;
        }

        IntPtr inputHwnd = FindNativeInputWindowHandle(Handle);
        if (inputHwnd == IntPtr.Zero)
        {
            return false;
        }

        bool attached = _inputWindowInterceptor.Attach(inputHwnd);
        if (attached)
        {
            RecordSanitizedDiagnostic("InputWindowAttached");
        }

        return attached;
    }

    internal void DetachInputWindowInterceptor()
    {
        _inputWindowInterceptor.Detach();
    }

    internal bool AttachInputWindowForTesting(IntPtr hWnd)
    {
        return _inputWindowInterceptor.Attach(hWnd);
    }

    internal void SetModifierKeysProviderForTesting(Func<Keys>? provider)
    {
        _inputWindowInterceptor.SetModifierKeysProvider(provider);
    }

    private void OnNativeInputShortcutIntercepted(Keys keyData)
    {
        if (_disposed || Interlocked.CompareExchange(ref _localShortcutDispatchPending, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (IsDisposed || !IsHandleCreated)
            {
                Interlocked.Exchange(ref _localShortcutDispatchPending, 0);
                return;
            }

            BeginInvoke(new Action(() => DispatchLocalShortcutOnUiThread(keyData)));
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _localShortcutDispatchPending, 0);
        }
    }

    private void DispatchLocalShortcutOnUiThread(Keys keyData)
    {
        try
        {
            if (_disposed || IsDisposed || !Visible)
            {
                return;
            }

            RecordSanitizedDiagnostic($"LocalShortcutIntercepted({keyData})");
            LocalShortcutRequested?.Invoke(this, keyData);
        }
        finally
        {
            Interlocked.Exchange(ref _localShortcutDispatchPending, 0);
        }
    }

    private static IntPtr FindNativeInputWindowHandle(IntPtr rootHandle)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(
            rootHandle,
            (childHandle, _) =>
            {
                System.Text.StringBuilder className = new(64);
                int length = GetClassName(childHandle, className, className.Capacity);
                if (length > 0 && string.Equals(className.ToString(), NativeInputWindowClassName, StringComparison.OrdinalIgnoreCase))
                {
                    found = childHandle;
                    return false;
                }

                return true;
            },
            IntPtr.Zero);
        return found;
    }

    public RdpGatewaySettings GatewaySettings { get; private set; } = RdpGatewaySettings.Disabled;

    public RdpConnectionRoutingSettings RoutingSettings { get; private set; } = RdpConnectionRoutingSettings.None;

    public Bitmap? CaptureThumbnail(Size maximumSize)
    {
        if (ConnectionState is RdpConnectionState.Disconnected or RdpConnectionState.Connecting
            || !IsHandleCreated
            || ClientSize.Width <= 0
            || ClientSize.Height <= 0
            || maximumSize.Width <= 0
            || maximumSize.Height <= 0)
        {
            return null;
        }

        using Bitmap source = new(ClientSize.Width, ClientSize.Height);
        using (Graphics graphics = Graphics.FromImage(source))
        {
            IntPtr hdc = graphics.GetHdc();
            try
            {
                if (!PrintWindow(Handle, hdc, PrintWindowRenderFullContent))
                {
                    return null;
                }
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        Size thumbnailSize = FitInside(source.Size, maximumSize);
        Bitmap thumbnail = new(thumbnailSize.Width, thumbnailSize.Height);
        using Graphics target = Graphics.FromImage(thumbnail);
        target.DrawImage(source, new Rectangle(Point.Empty, thumbnailSize));
        return thumbnail;
    }

    public void ConnectTo(
        string server,
        RdpGatewaySettings? gatewaySettings = null,
        RdpConnectionRoutingSettings? routingSettings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);

        if (ConnectionState != RdpConnectionState.Disconnected)
        {
            throw new InvalidOperationException("Já existe uma conexão RDP ativa.");
        }

        RdpGatewaySettings effectiveGateway = gatewaySettings ?? RdpGatewaySettings.Disabled;
        if (effectiveGateway.Enabled && effectiveGateway.HasUnsupportedConfiguration)
        {
            throw new InvalidOperationException(
                effectiveGateway.UnsupportedReason ?? "Configuração de RD Gateway incompatível; conexão abortada para evitar fallback direto.");
        }

        RdpConnectionRoutingSettings effectiveRouting = routingSettings ?? RdpConnectionRoutingSettings.None;
        if (effectiveRouting.HasUnsupportedConfiguration)
        {
            throw new InvalidOperationException(
                effectiveRouting.UnsupportedReason ?? "Configuração de roteamento RD Connection Broker incompatível; conexão abortada.");
        }

        object client = EnsureClient();
        Server = server.Trim();
        GatewaySettings = effectiveGateway;
        RoutingSettings = effectiveRouting;
        Size sessionSize = GetSessionSize();

        ConfigureClientBeforeConnect(client, Server, sessionSize, effectiveGateway, effectiveRouting);

        _connectionRequested = true;
        _lastSessionSize = sessionSize;
        SetState(RdpConnectionState.Connecting, $"Conectando a {Server}...");

        try
        {
            RecordSanitizedDiagnostic(
                $"ConnectRequested(gw={effectiveGateway.Enabled},lbi={!string.IsNullOrEmpty(effectiveRouting.LoadBalanceInfo)},redir={effectiveRouting.UseRedirectionServerName})");
            InvokeMethod(client, "Connect");
            EnsureInputWindowAttached();
            _stateTimer.Start();
        }
        catch (Exception ex)
        {
            _connectionRequested = false;
            RecordSanitizedDiagnostic($"ConnectFailed(hr=0x{ex.HResult:X8},type={ex.GetType().Name})");
            SetState(RdpConnectionState.Disconnected, $"Falha ao iniciar a conexão com {Server}.");
            throw;
        }
    }

    internal static void ConfigureClientBeforeConnect(
        object client,
        string server,
        Size sessionSize,
        RdpGatewaySettings gatewaySettings,
        RdpConnectionRoutingSettings? routingSettings = null)
    {
        SetProperty(client, "Server", server);
        SetProperty(client, "DesktopWidth", sessionSize.Width);
        SetProperty(client, "DesktopHeight", sessionSize.Height);
        SetProperty(client, "ColorDepth", 32);
        SetOptionalProperty(client, "ConnectingText", $"Conectando a {server}...");
        SetOptionalProperty(client, "ConnectedStatusText", $"Conectado a {server}");
        SetOptionalProperty(client, "DisconnectedText", $"Desconectado de {server}");
        object? securedSettings = GetOptionalProperty(client, "SecuredSettings2")
            ?? GetOptionalProperty(client, "SecuredSettings");
        if (securedSettings is not null)
        {
            SetOptionalProperty(securedSettings, "KeyboardHookMode", 1);
        }

        object? advancedSettings = GetOptionalProperty(client, "AdvancedSettings9")
            ?? GetOptionalProperty(client, "AdvancedSettings8")
            ?? GetOptionalProperty(client, "AdvancedSettings7")
            ?? GetOptionalProperty(client, "AdvancedSettings6")
            ?? GetOptionalProperty(client, "AdvancedSettings");
        if (advancedSettings is not null)
        {
            SetOptionalProperty(advancedSettings, "SmartSizing", true);
            SetOptionalProperty(advancedSettings, "AuthenticationLevel", 2);
            SetOptionalProperty(advancedSettings, "EnableCredSspSupport", true);
            SetOptionalProperty(advancedSettings, "GrabFocusOnConnect", true);
            SetOptionalProperty(advancedSettings, "RedirectClipboard", true);
        }

        ConfigureTransportSettings(client, gatewaySettings);
        ConfigureRoutingSettings(client, advancedSettings, routingSettings ?? RdpConnectionRoutingSettings.None);
    }

    /// <summary>
    /// Configura LoadBalanceInfo (IMsRdpClientAdvancedSettings) e UseRedirectionServerName
    /// (IMsRdpPreferredRedirectionInfo) antes de Connect(), em modo estritamente fail-closed
    /// com read-back defensivo e reset explícito para conexões sem Broker/Redirecionamento.
    /// </summary>
    internal static void ConfigureRoutingSettings(
        object client,
        object? advancedSettings,
        RdpConnectionRoutingSettings routingSettings)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(routingSettings);

        if (routingSettings.HasUnsupportedConfiguration)
        {
            throw new InvalidOperationException(
                routingSettings.UnsupportedReason ?? "Configuração de roteamento RD Connection Broker incompatível; conexão abortada.");
        }

        if (!routingSettings.HasRouting)
        {
            // Isolamento explícito: limpa estado residual de Broker/Redirection em conexões diretas.
            if (advancedSettings is not null)
            {
                TryClearLoadBalanceInfo(advancedSettings);
            }

            if (client is IMsRdpPreferredRedirectionInfo prefReset)
            {
                try
                {
                    prefReset.UseRedirectionServerName = false;
                }
                catch (Exception exception) when (IsInteropFailure(exception))
                {
                    // Controle não exigia redirecionamento neste modo direto.
                }
            }

            return;
        }

        if (!string.IsNullOrEmpty(routingSettings.LoadBalanceInfo))
        {
            if (advancedSettings is null)
            {
                throw new InvalidOperationException(
                    "O controle ActiveX RDP instalado não expõe IMsRdpClientAdvancedSettings para configurar LoadBalanceInfo; conexão abortada.");
            }

            byte[] expectedBytes = RdpConnectionRoutingSettings.FormatLoadBalanceInfoBytesForCom(routingSettings.LoadBalanceInfo);
            SetAndVerifyLoadBalanceInfo(advancedSettings, expectedBytes, routingSettings.LoadBalanceInfo);
        }
        else if (advancedSettings is not null)
        {
            TryClearLoadBalanceInfo(advancedSettings);
        }

        if (routingSettings.UseRedirectionServerName)
        {
            if (client is not IMsRdpPreferredRedirectionInfo prefRedir)
            {
                throw new InvalidOperationException(
                    "O controle ActiveX RDP instalado não expõe IMsRdpPreferredRedirectionInfo para configurar UseRedirectionServerName; conexão abortada.");
            }

            prefRedir.UseRedirectionServerName = true;
            if (!prefRedir.UseRedirectionServerName)
            {
                throw new InvalidOperationException(
                    "Falha na confirmação de leitura (read-back) de UseRedirectionServerName no ActiveX; conexão abortada.");
            }
        }
        else if (client is IMsRdpPreferredRedirectionInfo prefDisable)
        {
            prefDisable.UseRedirectionServerName = false;
        }
    }

    /// <summary>
    /// Transmite LoadBalanceInfo como BSTR binário exato via SysAllocStringByteLen + IDispatch,
    /// preservando comprimentos UTF-8 ímpares sem adicionar espaços ou padding ao identificador da coleção,
    /// e confirma read-back byte a byte via SysStringByteLen.
    /// </summary>
    internal static void SetAndVerifyLoadBalanceInfo(object advancedSettings, byte[] expectedUtf8Bytes, string opaqueValue)
    {
        if (Marshal.IsComObject(advancedSettings))
        {
            if (advancedSettings is not IDispatchRaw dispatch)
            {
                throw new InvalidOperationException(
                    "O objeto AdvancedSettings COM não expõe IDispatch para configurar LoadBalanceInfo binário; conexão abortada.");
            }

            SetLoadBalanceInfoRawBstr(dispatch, expectedUtf8Bytes);
            byte[] readBackBytes = GetLoadBalanceInfoRawBstr(dispatch);
            if (!expectedUtf8Bytes.AsSpan().SequenceEqual(readBackBytes))
            {
                throw new InvalidOperationException(
                    $"Falha na confirmação de leitura binária (read-back) de LoadBalanceInfo no ActiveX (esperado {expectedUtf8Bytes.Length} bytes, lido {readBackBytes.Length} bytes); conexão abortada.");
            }

            return;
        }

        // Caminho determinístico para dublês gerenciados em testes unitários.
        string expectedText = RdpConnectionRoutingSettings.FormatLoadBalanceInfoForCom(opaqueValue);
        SetProperty(advancedSettings, "LoadBalanceInfo", expectedText);
        string? appliedText = Convert.ToString(GetProperty(advancedSettings, "LoadBalanceInfo"), CultureInfo.InvariantCulture);
        if (!string.Equals(appliedText, expectedText, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Falha na confirmação de leitura (read-back) de LoadBalanceInfo; conexão abortada para evitar roteamento incorreto.");
        }
    }

    internal static byte[] ReadLoadBalanceInfoRawBytesForTesting(object advancedSettings)
    {
        if (advancedSettings is IDispatchRaw dispatch)
        {
            return GetLoadBalanceInfoRawBstr(dispatch);
        }

        string? text = Convert.ToString(GetProperty(advancedSettings, "LoadBalanceInfo"), CultureInfo.InvariantCulture);
        return string.IsNullOrEmpty(text) ? [] : System.Text.Encoding.UTF8.GetBytes(text);
    }

    private static void TryClearLoadBalanceInfo(object advancedSettings)
    {
        try
        {
            if (Marshal.IsComObject(advancedSettings) && advancedSettings is IDispatchRaw dispatch)
            {
                SetLoadBalanceInfoRawBstr(dispatch, []);
                return;
            }

            SetOptionalProperty(advancedSettings, "LoadBalanceInfo", string.Empty);
        }
        catch (Exception exception) when (IsInteropFailure(exception))
        {
            // Controle não expõe LoadBalanceInfo neste modo direto.
        }
    }

    private static int ResolveLoadBalanceInfoDispId(IDispatchRaw dispatch)
    {
        Guid iidNull = Guid.Empty;
        int[] dispIds = new int[1];
        int hr = dispatch.GetIDsOfNames(ref iidNull, ["LoadBalanceInfo"], 1, 0, dispIds);
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        return dispIds[0];
    }

    private static void SetLoadBalanceInfoRawBstr(IDispatchRaw dispatch, byte[] utf8Bytes)
    {
        int dispId = ResolveLoadBalanceInfoDispId(dispatch);
        IntPtr bstr = utf8Bytes.Length == 0
            ? SysAllocStringByteLen(null, 0)
            : SysAllocStringByteLen(utf8Bytes, (uint)utf8Bytes.Length);
        if (bstr == IntPtr.Zero)
        {
            throw new OutOfMemoryException("Falha ao alocar BSTR binário para LoadBalanceInfo via SysAllocStringByteLen.");
        }

        int variantSize = Marshal.SizeOf<NativeVariant>();
        IntPtr pArg = Marshal.AllocCoTaskMem(variantSize);
        IntPtr pNamedDispId = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            for (int i = 0; i < variantSize; i++)
            {
                Marshal.WriteByte(pArg, i, 0);
            }

            NativeVariant arg = new() { Vt = VtBstr, PtrVal = bstr };
            Marshal.StructureToPtr(arg, pArg, fDeleteOld: false);
            Marshal.WriteInt32(pNamedDispId, DispidPropertyPut);

            DISPPARAMS dispParams = new()
            {
                rgvarg = pArg,
                rgdispidNamedArgs = pNamedDispId,
                cArgs = 1,
                cNamedArgs = 1
            };

            Guid iidNull = Guid.Empty;
            int hr = dispatch.Invoke(dispId, ref iidNull, 0, DispatchPropertyPut, ref dispParams, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pNamedDispId);
            Marshal.FreeCoTaskMem(pArg);
            SysFreeString(bstr);
        }
    }

    private static byte[] GetLoadBalanceInfoRawBstr(IDispatchRaw dispatch)
    {
        int dispId = ResolveLoadBalanceInfoDispId(dispatch);
        int variantSize = Marshal.SizeOf<NativeVariant>();
        IntPtr pResult = Marshal.AllocCoTaskMem(variantSize);
        try
        {
            for (int i = 0; i < variantSize; i++)
            {
                Marshal.WriteByte(pResult, i, 0);
            }

            DISPPARAMS dispParams = new();
            Guid iidNull = Guid.Empty;
            int hr = dispatch.Invoke(dispId, ref iidNull, 0, DispatchPropertyGet, ref dispParams, pResult, IntPtr.Zero, IntPtr.Zero);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            NativeVariant result = Marshal.PtrToStructure<NativeVariant>(pResult);
            if (result.Vt != VtBstr || result.PtrVal == IntPtr.Zero)
            {
                return [];
            }

            uint byteLen = SysStringByteLen(result.PtrVal);
            if (byteLen == 0)
            {
                return [];
            }

            byte[] buffer = new byte[byteLen];
            Marshal.Copy(result.PtrVal, buffer, 0, (int)byteLen);
            return buffer;
        }
        finally
        {
            _ = VariantClear(pResult);
            Marshal.FreeCoTaskMem(pResult);
        }
    }

    /// <summary>
    /// Configura IMsRdpClientTransportSettings / IMsRdpClientTransportSettings2 antes de Connect().
    /// Modo fail-closed: quando RD Gateway é obrigatório, qualquer ausência de interface, falta de suporte
    /// ou erro COM aborta com exceção antes de Connect(), impedindo fallback para conexão direta.
    /// </summary>
    internal static void ConfigureTransportSettings(object client, RdpGatewaySettings gatewaySettings)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(gatewaySettings);

        object? transportSettings = GetOptionalProperty(client, "TransportSettings4")
            ?? GetOptionalProperty(client, "TransportSettings3")
            ?? GetOptionalProperty(client, "TransportSettings2")
            ?? GetOptionalProperty(client, "TransportSettings");

        object? transportSettings2 = GetOptionalProperty(client, "TransportSettings4")
            ?? GetOptionalProperty(client, "TransportSettings3")
            ?? GetOptionalProperty(client, "TransportSettings2");

        if (!gatewaySettings.Enabled)
        {
            // Isolamento explícito: garante que uma sessão direta nunca herde estado residual de RD Gateway.
            if (transportSettings is not null)
            {
                SetOptionalProperty(transportSettings, "GatewayProfileUsageMethod", RdpGatewaySettings.ProfileModeDefault);
                SetOptionalProperty(transportSettings, "GatewayUsageMethod", RdpGatewaySettings.UsageModeNoneDirect);
                SetOptionalProperty(transportSettings, "GatewayHostname", string.Empty);
            }

            if (transportSettings2 is not null)
            {
                SetOptionalProperty(transportSettings2, "GatewayCredSharing", 0u);
            }

            return;
        }

        if (gatewaySettings.HasUnsupportedConfiguration)
        {
            throw new InvalidOperationException(
                gatewaySettings.UnsupportedReason ?? "Configuração de RD Gateway incompatível; conexão abortada.");
        }

        if (!RdpGatewaySettings.TryValidateGatewayHostname(gatewaySettings.HostName, out string validHost, out string? hostError))
        {
            throw new InvalidOperationException(hostError ?? "Hostname de RD Gateway inválido; conexão abortada.");
        }

        if (gatewaySettings.UsageMethod != RdpGatewaySettings.UsageModeDirect
            || gatewaySettings.ProfileUsageMethod != RdpGatewaySettings.ProfileModeExplicit
            || !RdpGatewaySettings.IsSupportedCredentialsSource(gatewaySettings.CredentialsSource))
        {
            throw new InvalidOperationException("Política de RD Gateway não suportada pelo modo obrigatório fail-closed.");
        }

        if (transportSettings is null)
        {
            throw new InvalidOperationException(
                "O controle ActiveX RDP instalado não expõe IMsRdpClientTransportSettings; conexão abortada para impedir fallback direto sem RD Gateway.");
        }

        int isSupported = Convert.ToInt32(GetProperty(transportSettings, "GatewayIsSupported"), CultureInfo.InvariantCulture);
        if (isSupported == 0)
        {
            throw new InvalidOperationException(
                "O controle ActiveX RDP instalado não suporta RD Gateway (GatewayIsSupported=0); conexão abortada para impedir fallback direto.");
        }

        // Escrita obrigatória (fail-closed: sem engolir exceções COM).
        SetProperty(transportSettings, "GatewayProfileUsageMethod", gatewaySettings.ProfileUsageMethod);
        SetProperty(transportSettings, "GatewayUsageMethod", gatewaySettings.UsageMethod);
        SetProperty(transportSettings, "GatewayHostname", validHost);
        SetProperty(transportSettings, "GatewayCredsSource", gatewaySettings.CredentialsSource);

        if (gatewaySettings.CredentialSharing)
        {
            if (transportSettings2 is null)
            {
                throw new InvalidOperationException(
                    "O controle ActiveX RDP instalado não expõe IMsRdpClientTransportSettings2 para configurar compartilhamento de credenciais de RD Gateway.");
            }

            SetProperty(transportSettings2, "GatewayCredSharing", 1u);
        }
        else if (transportSettings2 is not null)
        {
            SetProperty(transportSettings2, "GatewayCredSharing", 0u);
        }

        // Leitura defensiva (read-back) para confirmar aplicação efetiva antes de Connect().
        uint appliedUsage = Convert.ToUInt32(GetProperty(transportSettings, "GatewayUsageMethod"), CultureInfo.InvariantCulture);
        string? appliedHost = Convert.ToString(GetProperty(transportSettings, "GatewayHostname"), CultureInfo.InvariantCulture)?.Trim();
        if (appliedUsage != RdpGatewaySettings.UsageModeDirect
            || !string.Equals(appliedHost, validHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Falha na confirmação de leitura das propriedades obrigatórias de RD Gateway no ActiveX; conexão abortada.");
        }
    }

    public void DisconnectSession()
    {
        _stateTimer.Stop();
        _resizeTimer.Stop();
        DetachInputWindowInterceptor();

        if (_client is not null)
        {
            int nativeState = ReadNativeState();
            if (nativeState != 0)
            {
                InvokeMethod(_client, "Disconnect");
            }
        }

        _connectionRequested = false;
        _lastSessionSize = Size.Empty;
        SetState(RdpConnectionState.Disconnected, "Sessão RDP desconectada.");
    }

    public async Task LogOffSessionAsync()
    {
        if (ConnectionState != RdpConnectionState.LoggedIn || string.IsNullOrWhiteSpace(Server))
        {
            throw new InvalidOperationException("A sessão precisa estar autenticada para fazer logoff.");
        }

        if (_logOffPending)
        {
            throw new InvalidOperationException("Já existe uma solicitação de logoff em andamento.");
        }

        _logOffPending = true;

        try
        {
            Select();
            Focus();
            await Task.Delay(100);

            SendRemoteKeys(
                [0, 0, -1, -1],
                [
                    CreateKeyData(LeftWindowsScanCode, extended: true),
                    CreateKeyData(0x13, extended: false),
                    CreateKeyData(0x13, extended: false),
                    CreateKeyData(LeftWindowsScanCode, extended: true)
                ]);

            await Task.Delay(750);

            SendRemoteKeys(
                [0, -1, 0, -1, 0, -1, 0, -1, 0, -1, 0, -1, 0, -1],
                [
                    CreateKeyData(0x26, extended: false),
                    CreateKeyData(0x26, extended: false),
                    CreateKeyData(0x18, extended: false),
                    CreateKeyData(0x18, extended: false),
                    CreateKeyData(0x22, extended: false),
                    CreateKeyData(0x22, extended: false),
                    CreateKeyData(0x18, extended: false),
                    CreateKeyData(0x18, extended: false),
                    CreateKeyData(0x21, extended: false),
                    CreateKeyData(0x21, extended: false),
                    CreateKeyData(0x21, extended: false),
                    CreateKeyData(0x21, extended: false),
                    CreateKeyData(EnterScanCode, extended: false),
                    CreateKeyData(EnterScanCode, extended: false)
                ]);

            SetState(ConnectionState, $"Comando de logoff enviado para {Server}.");
        }
        finally
        {
            _logOffPending = false;
        }
    }

    private void SendRemoteKeys(short[] keyUp, int[] keyData)
    {
        if (keyUp.Length != keyData.Length)
        {
            throw new ArgumentException("Os vetores de estado e dados das teclas devem ter o mesmo tamanho.");
        }

        Select();
        Focus();
        if (!ContainsFocus)
        {
            throw new InvalidOperationException("Não foi possível direcionar o teclado para a sessão RDP.");
        }

        NativeInput[] inputs = new NativeInput[keyData.Length];
        for (int index = 0; index < keyData.Length; index++)
        {
            uint flags = KeyEventScanCode;
            if ((keyData[index] & (1 << 24)) != 0)
            {
                flags |= KeyEventExtendedKey;
            }

            if (keyUp[index] != 0)
            {
                flags |= KeyEventKeyUp;
            }

            inputs[index] = new NativeInput
            {
                Type = InputKeyboard,
                Data = new NativeInputUnion
                {
                    Keyboard = new NativeKeyboardInput
                    {
                        ScanCode = (ushort)((keyData[index] >> 16) & 0xFF),
                        Flags = flags
                    }
                }
            };
        }

        int inputSize = Marshal.SizeOf<NativeInput>();
        if (Environment.Is64BitProcess && inputSize != 40)
        {
            throw new InvalidOperationException($"Estrutura INPUT inválida: {inputSize} bytes; esperado: 40 bytes.");
        }

        uint sent = SendInput((uint)inputs.Length, inputs, inputSize);
        if (sent != inputs.Length)
        {
            int error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"O Windows enviou {sent} de {inputs.Length} eventos de teclado para a sessão RDP. Erro Win32: {error}.");
        }
    }

    private static int CreateKeyData(int scanCode, bool extended)
    {
        uint keyData = 1u | ((uint)scanCode << 16);
        if (extended)
        {
            keyData |= 1u << 24;
        }

        return unchecked((int)keyData);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);

        if (ConnectionState is RdpConnectionState.Connected or RdpConnectionState.LoggedIn)
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _stateTimer.Stop();
            _resizeTimer.Stop();
            _inputWindowInterceptor.Dispose();
            LocalShortcutRequested = null;

            if (ConnectionState != RdpConnectionState.Disconnected)
            {
                try
                {
                    DisconnectSession();
                }
                catch (Exception exception) when (IsInteropFailure(exception))
                {
                    // O controle pode já ter liberado o RCW durante o descarte.
                }
            }

            _client = null;
            _stateTimer.Dispose();
            _resizeTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void CreateSink()
    {
        base.CreateSink();
        _eventSink = new RdpClientEventSink(this);
        object client = GetOcx() ?? throw new InvalidOperationException(
            "Não foi possível associar os eventos do controle RDP do Windows.");
        _eventCookie = new ConnectionPointCookie(client, _eventSink, typeof(IRdpClientEvents));
    }

    protected override void DetachSink()
    {
        _eventCookie?.Disconnect();
        _eventCookie = null;
        _eventSink = null;
        base.DetachSink();
    }

    private object EnsureClient()
    {
        if (_client is not null)
        {
            return _client;
        }

        CreateControl();
        _client = GetOcx() ?? throw new InvalidOperationException(
            "Não foi possível inicializar o controle RDP do Windows.");
        return _client;
    }

    private void PollState()
    {
        try
        {
            int nativeState = ReadNativeState();
            RdpConnectionState state = nativeState switch
            {
                1 when ConnectionState == RdpConnectionState.LoggedIn => RdpConnectionState.LoggedIn,
                1 => RdpConnectionState.Connected,
                2 => RdpConnectionState.Connecting,
                _ => RdpConnectionState.Disconnected
            };

            if (state == ConnectionState)
            {
                if (state is RdpConnectionState.Connecting or RdpConnectionState.Connected or RdpConnectionState.LoggedIn)
                {
                    EnsureInputWindowAttached();
                }

                return;
            }

            string message = state switch
            {
                RdpConnectionState.LoggedIn => $"Login concluído em {Server}.",
                RdpConnectionState.Connected => $"Conectado a {Server}.",
                RdpConnectionState.Connecting => $"Conectando a {Server}...",
                _ when _connectionRequested => $"A conexão com {Server} foi encerrada.",
                _ => "Sessão RDP desconectada."
            };

            SetState(state, message);
            if (state == RdpConnectionState.Disconnected)
            {
                _connectionRequested = false;
                _stateTimer.Stop();
                DetachInputWindowInterceptor();
            }
            else
            {
                EnsureInputWindowAttached();
            }
        }
        catch (Exception exception) when (IsInteropFailure(exception))
        {
            _connectionRequested = false;
            _stateTimer.Stop();
            SetState(RdpConnectionState.Disconnected, $"Erro no controle RDP: {exception.Message}");
        }
    }

    private int ReadNativeState()
    {
        if (_client is null)
        {
            return 0;
        }

        object? value = GetProperty(_client, "Connected");
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private void SetState(RdpConnectionState state, string message)
    {
        if (ConnectionState == state && string.Equals(_lastStateMessage, message, StringComparison.Ordinal))
        {
            return;
        }

        ConnectionState = state;
        _lastStateMessage = message;
        ConnectionStateChanged?.Invoke(this, new RdpConnectionStateChangedEventArgs(state, message));
    }

    private void OnConnecting()
    {
        RecordSanitizedDiagnostic("OnConnecting");
        EnsureInputWindowAttached();
        SetState(RdpConnectionState.Connecting, $"Conectando a {Server}...");
    }

    private void OnConnected()
    {
        RecordSanitizedDiagnostic("OnConnected");
        EnsureInputWindowAttached();
        SetState(RdpConnectionState.Connected, $"Conectado a {Server}; aguardando login.");
        ScheduleSessionResize();
    }

    private void OnLoginComplete()
    {
        RecordSanitizedDiagnostic("OnLoginComplete");
        EnsureInputWindowAttached();
        SetState(RdpConnectionState.LoggedIn, $"Login concluído em {Server}.");
        ScheduleSessionResize();
    }

    private void OnDisconnected(int reason)
    {
        _connectionRequested = false;
        _stateTimer.Stop();
        _resizeTimer.Stop();
        DetachInputWindowInterceptor();

        int extendedReason = ReadExtendedDisconnectReason();
        string description = ReadErrorDescription(reason, extendedReason);
        LastDisconnectReason = reason;
        LastExtendedDisconnectReason = extendedReason;
        LastDisconnectDescription = description;

        RecordSanitizedDiagnostic($"OnDisconnected(reason={reason},ext={extendedReason})");

        string message = BuildDisconnectMessage(reason, extendedReason, description);
        SetState(RdpConnectionState.Disconnected, message);
    }

    private void OnFatalError(int errorCode)
    {
        _connectionRequested = false;
        _stateTimer.Stop();
        _resizeTimer.Stop();
        DetachInputWindowInterceptor();
        RecordSanitizedDiagnostic($"OnFatalError(code={errorCode})");
        SetState(RdpConnectionState.Disconnected, $"Erro fatal do controle RDP (código {errorCode}).");
    }

    private void OnLogonError(int errorCode)
    {
        RecordSanitizedDiagnostic($"OnLogonError(code={errorCode})");
        SetState(RdpConnectionState.Connected, $"Falha de login em {Server} (código {errorCode}).");
    }

    internal static string BuildDisconnectMessage(int reason, int extendedReason, string? description)
    {
        if (reason == 0 && extendedReason == 0)
        {
            return "Sessão RDP desconectada.";
        }

        string codePart = extendedReason != 0
            ? $"código {reason}, estendido {extendedReason}"
            : $"código {reason}";

        string cleanDesc = string.IsNullOrWhiteSpace(description)
            ? string.Empty
            : description.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();

        return cleanDesc.Length > 0
            ? $"Sessão RDP desconectada ({codePart}): {cleanDesc}"
            : $"Sessão RDP desconectada ({codePart}).";
    }

    private int ReadExtendedDisconnectReason()
    {
        if (_client is null)
        {
            return 0;
        }

        try
        {
            object? value = GetOptionalProperty(_client, "ExtendedDisconnectReason");
            return value is not null ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;
        }
        catch (Exception exception) when (IsInteropFailure(exception) || exception is FormatException or InvalidCastException)
        {
            return 0;
        }
    }

    private string ReadErrorDescription(int reason, int extendedReason)
    {
        if (_client is null || (reason == 0 && extendedReason == 0))
        {
            return string.Empty;
        }

        try
        {
            object? desc = _client.GetType().InvokeMember(
                "GetErrorDescription",
                BindingFlags.InvokeMethod,
                binder: null,
                _client,
                [unchecked((uint)reason), unchecked((uint)extendedReason)],
                CultureInfo.InvariantCulture);
            return Convert.ToString(desc, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        }
        catch (Exception exception) when (IsInteropFailure(exception))
        {
            return string.Empty;
        }
    }

    private void RecordSanitizedDiagnostic(string entry)
    {
        if (_sanitizedDiagnosticEvents.Count >= 64)
        {
            _sanitizedDiagnosticEvents.RemoveAt(0);
        }

        string stamped = $"{DateTime.UtcNow:HH:mm:ss.fff}Z {entry}";
        _sanitizedDiagnosticEvents.Add(stamped);
        System.Diagnostics.Trace.WriteLine($"[PRDC.RDP] {stamped}");
    }

    private void ScheduleSessionResize()
    {
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void ApplySessionSize()
    {
        _resizeTimer.Stop();

        if (_client is null
            || ConnectionState is not (RdpConnectionState.Connected or RdpConnectionState.LoggedIn))
        {
            return;
        }

        Size sessionSize = GetSessionSize();
        if (sessionSize == _lastSessionSize)
        {
            return;
        }

        uint physicalWidth = GetPhysicalDimension(sessionSize.Width);
        uint physicalHeight = GetPhysicalDimension(sessionSize.Height);

        try
        {
            InvokeMethod(
                _client,
                "UpdateSessionDisplaySettings",
                (uint)sessionSize.Width,
                (uint)sessionSize.Height,
                physicalWidth,
                physicalHeight,
                0u,
                100u,
                100u);
            _lastSessionSize = sessionSize;
        }
        catch (Exception exception) when (IsInteropFailure(exception))
        {
            // Servidores sem suporte mantêm o Smart Sizing configurado na conexão.
        }
    }

    private Size GetSessionSize()
    {
        return new Size(
            Math.Max(MinimumSessionDimension, ClientSize.Width),
            Math.Max(MinimumSessionDimension, ClientSize.Height));
    }

    private uint GetPhysicalDimension(int pixels)
    {
        return (uint)Math.Max(1, Math.Round(pixels * 25.4 / DeviceDpi));
    }

    private static Size FitInside(Size source, Size bounds)
    {
        double scale = Math.Min((double)bounds.Width / source.Width, (double)bounds.Height / source.Height);
        return new Size(
            Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)));
    }

    private static object? GetOptionalProperty(object target, string propertyName)
    {
        try
        {
            return GetProperty(target, propertyName);
        }
        catch (Exception exception) when (IsInteropFailure(exception))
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
        catch (Exception exception) when (IsInteropFailure(exception))
        {
            // Algumas propriedades variam entre versões do ActiveX.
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

    private static bool IsInteropFailure(Exception exception)
    {
        return exception is COMException
            or InvalidComObjectException
            or MissingMethodException
            or TargetInvocationException;
    }

    private const ushort VtBstr = 8;
    private const ushort DispatchPropertyGet = 2;
    private const ushort DispatchPropertyPut = 4;
    private const int DispidPropertyPut = -3;

    [DllImport("oleaut32.dll")]
    private static extern IntPtr SysAllocStringByteLen(byte[]? psz, uint len);

    [DllImport("oleaut32.dll")]
    private static extern uint SysStringByteLen(IntPtr bstr);

    [DllImport("oleaut32.dll")]
    private static extern void SysFreeString(IntPtr bstr);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr pvarg);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct NativeVariant
    {
        [FieldOffset(0)]
        public ushort Vt;

        [FieldOffset(8)]
        public IntPtr PtrVal;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr targetDeviceContext, uint flags);

    private delegate bool EnumChildWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static Keys ReadCurrentModifierKeys()
    {
        Keys modifiers = Control.ModifierKeys;
        if (modifiers != Keys.None)
        {
            return modifiers;
        }

        Keys asyncModifiers = Keys.None;
        if ((GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0)
        {
            asyncModifiers |= Keys.Control;
        }

        if ((GetAsyncKeyState((int)Keys.ShiftKey) & 0x8000) != 0)
        {
            asyncModifiers |= Keys.Shift;
        }

        if ((GetAsyncKeyState((int)Keys.Menu) & 0x8000) != 0)
        {
            asyncModifiers |= Keys.Alt;
        }

        return asyncModifiers;
    }

    /// <summary>
    /// Subclassifica exclusivamente o HWND nativo IHWindowClass criado pela mstscax.dll em thread dedicada
    /// de entrada (fora do message loop STA do WinForms), interceptando somente Ctrl+Shift+R e Ctrl+Shift+D
    /// sem hooks globais de teclado, sem polling e sem alterar KeyboardHookMode.
    /// </summary>
    private sealed class RdpInputWindowInterceptor : NativeWindow, IDisposable
    {
        private readonly object _sync = new();
        private readonly Action<Keys> _onShortcutIntercepted;
        private Func<Keys> _modifierKeysProvider;
        private volatile bool _disposed;

        public RdpInputWindowInterceptor(Action<Keys> onShortcutIntercepted, Func<Keys>? modifierKeysProvider = null)
        {
            _onShortcutIntercepted = onShortcutIntercepted;
            _modifierKeysProvider = modifierKeysProvider ?? ReadCurrentModifierKeys;
        }

        public void SetModifierKeysProvider(Func<Keys>? provider)
        {
            _modifierKeysProvider = provider ?? ReadCurrentModifierKeys;
        }

        public bool Attach(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || _disposed)
            {
                return false;
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                if (Handle == hWnd)
                {
                    return true;
                }

                DetachLocked();
                if (!IsWindow(hWnd))
                {
                    return false;
                }

                AssignHandle(hWnd);
                return Handle == hWnd;
            }
        }

        public void Detach()
        {
            lock (_sync)
            {
                DetachLocked();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            Detach();
        }

        private void DetachLocked()
        {
            if (Handle != IntPtr.Zero)
            {
                ReleaseHandle();
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (!_disposed && m.Msg is WmKeyDown or WmSysKeyDown)
            {
                Keys keyCode = (Keys)(int)m.WParam & Keys.KeyCode;
                if (keyCode is Keys.R or Keys.D)
                {
                    Keys modifiers = _modifierKeysProvider();
                    Keys keyData = keyCode | modifiers;
                    if (IsNativeInputManagedShortcut(keyData))
                    {
                        bool isAutoRepeat = (((long)m.LParam) & (1L << 30)) != 0;
                        if (!isAutoRepeat)
                        {
                            _onShortcutIntercepted(keyData);
                        }

                        return;
                    }
                }
            }

            base.WndProc(ref m);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(
        uint numberOfInputs,
        [In] NativeInput[] inputs,
        int sizeOfInput);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)]
        public NativeKeyboardInput Keyboard;

        [FieldOffset(0)]
        public NativeMouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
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

        [DispId(22)]
        void OnLogonError(int errorCode);

    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpClientEventSink(RdpClientHost owner) : StandardOleMarshalObject, IRdpClientEvents
    {
        public void OnConnecting() => owner.OnConnecting();

        public void OnConnected() => owner.OnConnected();

        public void OnLoginComplete() => owner.OnLoginComplete();

        public void OnDisconnected(int reason) => owner.OnDisconnected(reason);

        public void OnFatalError(int errorCode) => owner.OnFatalError(errorCode);

        public void OnLogonError(int errorCode) => owner.OnLogonError(errorCode);
    }
}

[ComImport]
[Guid("00020400-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDispatchRaw
{
    [PreserveSig]
    int GetTypeInfoCount(out uint pctinfo);

    [PreserveSig]
    int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);

    [PreserveSig]
    int GetIDsOfNames(
        ref Guid riid,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] rgszNames,
        uint cNames,
        uint lcid,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)][Out] int[] rgDispId);

    [PreserveSig]
    int Invoke(
        int dispIdMember,
        ref Guid riid,
        uint lcid,
        ushort wFlags,
        ref DISPPARAMS pDispParams,
        IntPtr pVarResult,
        IntPtr pExcepInfo,
        IntPtr puArgErr);
}

[ComImport]
[Guid("FDD029F9-9574-4DEF-8529-64B521CCCAA4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpPreferredRedirectionInfo
{
    bool UseRedirectionServerName
    {
        [param: MarshalAs(UnmanagedType.VariantBool)]
        set;
        [return: MarshalAs(UnmanagedType.VariantBool)]
        get;
    }
}
