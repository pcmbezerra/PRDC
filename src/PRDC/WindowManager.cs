using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PRDC;

/// <summary>
/// Contrato mínimo comum para janelas capazes de hospedar abas de sessão na thread STA
/// (<see cref="MainForm"/> e <see cref="SessionWindowForm"/>).
/// </summary>
internal interface ISessionWindowHost
{
    Guid WindowId { get; }

    string WindowTitle { get; }

    bool IsPrimaryWindow { get; }

    Form HostForm { get; }

    TabControl SessionTabs { get; }

    bool IsDisposed { get; }

    TabPage? GetSelectedSessionTab();

    void SelectSessionTab(TabPage page);

    void SuppressTabSelectionEvents(bool suppress);

    void EnsureSessionTabsVisible();

    void OnSessionTabLayoutChanged();

    void ActivateWindow();

    void ShowExternalDropIndicator(int targetIndex, bool insertBefore);

    void ClearDropIndicator();

    void CancelActiveTabDrag();
}

/// <summary>
/// Gerencia a janela principal, janelas secundárias na mesma thread STA e a associação exclusiva 1:1
/// entre cada sessão registrada e sua única janela visual hospedeira.
/// </summary>
internal sealed class WindowManager : IDisposable
{
    private const uint GaRoot = 2;

    private readonly ISessionWindowHost _primaryWindow;
    private readonly Func<int, SessionWindowForm> _secondaryWindowFactory;
    private readonly List<SessionWindowForm> _secondaryWindows = [];
    private readonly Dictionary<Guid, ISessionWindowHost> _windowBySessionId = new();
    private int _nextSecondaryNumber = 1;
    private bool _isGlobalShutdown;
    private bool _disposed;

    public WindowManager(
        ISessionWindowHost primaryWindow,
        Func<int, SessionWindowForm> secondaryWindowFactory)
    {
        _primaryWindow = primaryWindow ?? throw new ArgumentNullException(nameof(primaryWindow));
        _secondaryWindowFactory = secondaryWindowFactory ?? throw new ArgumentNullException(nameof(secondaryWindowFactory));
    }

    public ISessionWindowHost PrimaryWindow => _primaryWindow;

    public bool IsGlobalShutdown => _isGlobalShutdown;

    public IReadOnlyList<SessionWindowForm> SecondaryWindows =>
        _secondaryWindows.Where(w => !w.IsDisposed).ToArray();

    public IReadOnlyList<ISessionWindowHost> AllWindows
    {
        get
        {
            List<ISessionWindowHost> windows = new(1 + _secondaryWindows.Count);
            if (!_primaryWindow.IsDisposed)
            {
                windows.Add(_primaryWindow);
            }

            foreach (SessionWindowForm secondary in _secondaryWindows)
            {
                if (!secondary.IsDisposed)
                {
                    windows.Add(secondary);
                }
            }

            return windows;
        }
    }

    public int TrackedSessionCount => _windowBySessionId.Count;

    public void RegisterSessionLocation(RdpSession session, ISessionWindowHost window)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(window);

        if (session.Context is null)
        {
            throw new InvalidOperationException("A sessão precisa possuir SessionContext antes de ser associada a uma janela.");
        }

        if (!IsRegisteredWindow(window))
        {
            throw new InvalidOperationException($"A janela '{window.WindowTitle}' não está registrada no WindowManager.");
        }

        _windowBySessionId[session.Context.SessionId] = window;
    }

    public bool UnregisterSessionLocation(RdpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Context is null)
        {
            return false;
        }

        return _windowBySessionId.Remove(session.Context.SessionId);
    }

    public ISessionWindowHost? GetWindowForSession(RdpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Context is null ? null : GetWindowForSessionId(session.Context.SessionId);
    }

    public ISessionWindowHost? GetWindowForSessionId(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
        {
            return null;
        }

        return _windowBySessionId.TryGetValue(sessionId, out ISessionWindowHost? window) && !window.IsDisposed
            ? window
            : null;
    }

    public bool IsRegisteredWindow(ISessionWindowHost? window)
    {
        if (window is null || window.IsDisposed)
        {
            return false;
        }

        if (ReferenceEquals(window, _primaryWindow))
        {
            return true;
        }

        return window is SessionWindowForm secondary && _secondaryWindows.Contains(secondary);
    }

    public int GetSessionCountInWindow(ISessionWindowHost window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return _windowBySessionId.Values.Count(w => ReferenceEquals(w, window));
    }

    public IReadOnlyList<RdpSession> GetSessionsInWindow(ISessionWindowHost window, SessionManager sessionManager)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(sessionManager);

        List<RdpSession> ordered = [];
        HashSet<Guid> seen = [];

        if (!window.IsDisposed)
        {
            foreach (TabPage page in window.SessionTabs.TabPages)
            {
                if (page.Tag is RdpSession session
                    && session.Context is not null
                    && ReferenceEquals(GetWindowForSession(session), window)
                    && sessionManager.Contains(session)
                    && seen.Add(session.Context.SessionId))
                {
                    ordered.Add(session);
                }
            }
        }

        foreach (KeyValuePair<Guid, ISessionWindowHost> entry in _windowBySessionId)
        {
            if (ReferenceEquals(entry.Value, window)
                && seen.Add(entry.Key)
                && sessionManager.TryGetById(entry.Key, out RdpSession? session)
                && session is not null)
            {
                ordered.Add(session);
            }
        }

        return ordered;
    }

    public SessionWindowForm CreateSecondaryWindow(
        Point? initialLocation = null,
        Size? initialSize = null,
        bool showWindow = true)
    {
        ObjectDisposedException.ThrowIf(_disposed || _isGlobalShutdown, this);

        int number = _nextSecondaryNumber++;
        SessionWindowForm window = _secondaryWindowFactory(number);

        Form primaryForm = _primaryWindow.HostForm;
        bool stealthHost = !primaryForm.ShowInTaskbar && primaryForm.Opacity == 0;
        if (stealthHost)
        {
            window.Opacity = 0;
            window.ShowInTaskbar = false;
        }

        Size size = initialSize ?? CalculateDefaultSecondarySize(primaryForm);
        Point location = initialLocation is Point requested
            ? ClampLocationToVisibleScreen(requested, size)
            : CalculateDefaultSecondaryLocation(primaryForm, size, _secondaryWindows.Count);

        window.StartPosition = FormStartPosition.Manual;
        window.Size = size;
        window.Location = location;

        _secondaryWindows.Add(window);
        window.FormClosed += OnSecondaryWindowClosed;

        if (showWindow)
        {
            window.Show();
        }

        return window;
    }

    public void CloseEmptySecondaryWindowIfNeeded(ISessionWindowHost window)
    {
        if (window.IsPrimaryWindow
            || _isGlobalShutdown
            || window is not SessionWindowForm secondary
            || secondary.IsDisposed
            || secondary.Disposing)
        {
            return;
        }

        if (secondary.SessionTabs.TabPages.Count == 0 && GetSessionCountInWindow(secondary) == 0)
        {
            secondary.CloseAsEmpty();
        }
    }

    public bool ActivateSession(RdpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ISessionWindowHost? window = GetWindowForSession(session);
        if (window is null || window.IsDisposed)
        {
            return false;
        }

        window.EnsureSessionTabsVisible();
        window.SelectSessionTab(session.Page);
        window.ActivateWindow();
        session.Container.FocusHost();
        return true;
    }

    public ISessionWindowHost? FindWindowAtScreenPoint(Point screenPoint)
    {
        IReadOnlyList<ISessionWindowHost> candidates = AllWindows;
        if (candidates.Count == 0)
        {
            return null;
        }

        // Prioriza a janela efetivamente no topo do Z-order via Win32 WindowFromPoint.
        IntPtr hwndAtPoint = WindowFromPoint(new NativePoint { X = screenPoint.X, Y = screenPoint.Y });
        if (hwndAtPoint != IntPtr.Zero)
        {
            IntPtr rootHwnd = GetAncestor(hwndAtPoint, GaRoot);
            if (rootHwnd == IntPtr.Zero)
            {
                rootHwnd = hwndAtPoint;
            }

            foreach (ISessionWindowHost window in candidates)
            {
                Form form = window.HostForm;
                if (!form.IsDisposed && form.Visible && form.IsHandleCreated && form.Handle == rootHwnd)
                {
                    return window;
                }
            }
        }

        // Fallback determinístico por bounds visíveis (ex.: cenários de teste sem composição de janela).
        for (int index = candidates.Count - 1; index >= 0; index--)
        {
            ISessionWindowHost window = candidates[index];
            Form form = window.HostForm;
            if (!form.IsDisposed
                && form.Visible
                && form.WindowState != FormWindowState.Minimized
                && form.Bounds.Contains(screenPoint))
            {
                return window;
            }
        }

        return null;
    }

    public static bool IsPointOnAnyMonitor(Point screenPoint)
    {
        foreach (Screen screen in Screen.AllScreens)
        {
            if (screen.Bounds.Contains(screenPoint))
            {
                return true;
            }
        }

        return false;
    }

    public void CancelAllActiveTabDrags()
    {
        foreach (ISessionWindowHost window in AllWindows)
        {
            window.CancelActiveTabDrag();
        }
    }

    public void ClearAllDropIndicators()
    {
        foreach (ISessionWindowHost window in AllWindows)
        {
            window.ClearDropIndicator();
        }
    }

    public void BeginGlobalShutdown()
    {
        _isGlobalShutdown = true;
    }

    public void CloseAllSecondaryWindowsForShutdown()
    {
        _isGlobalShutdown = true;
        SessionWindowForm[] snapshot = _secondaryWindows.ToArray();
        _secondaryWindows.Clear();

        foreach (SessionWindowForm secondary in snapshot)
        {
            secondary.FormClosed -= OnSecondaryWindowClosed;
            if (!secondary.IsDisposed)
            {
                secondary.CloseForGlobalShutdown();
                if (!secondary.IsDisposed)
                {
                    secondary.Dispose();
                }
            }
        }

        _windowBySessionId.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseAllSecondaryWindowsForShutdown();
    }

    private void OnSecondaryWindowClosed(object? sender, FormClosedEventArgs e)
    {
        if (sender is SessionWindowForm secondary)
        {
            secondary.FormClosed -= OnSecondaryWindowClosed;
            _secondaryWindows.Remove(secondary);

            // Segurança defensiva: remove eventual referência residual dessa janela.
            Guid[] staleIds = _windowBySessionId
                .Where(kv => ReferenceEquals(kv.Value, secondary))
                .Select(kv => kv.Key)
                .ToArray();
            foreach (Guid id in staleIds)
            {
                _windowBySessionId.Remove(id);
            }
        }
    }

    private static Size CalculateDefaultSecondarySize(Form primaryForm)
    {
        int width = Math.Clamp(primaryForm.Width - 180, 820, 1280);
        int height = Math.Clamp(primaryForm.Height - 60, 560, 900);
        return new Size(width, height);
    }

    private static Point CalculateDefaultSecondaryLocation(Form primaryForm, Size size, int existingCount)
    {
        int offset = 36 * (existingCount + 1);
        Point desired = new(primaryForm.Location.X + offset, primaryForm.Location.Y + offset);
        return ClampLocationToVisibleScreen(desired, size);
    }

    private static Point ClampLocationToVisibleScreen(Point desiredLocation, Size size)
    {
        Screen targetScreen = Screen.FromPoint(desiredLocation);
        Rectangle area = targetScreen.WorkingArea;
        int maxX = Math.Max(area.Left, area.Right - Math.Min(size.Width, area.Width));
        int maxY = Math.Max(area.Top, area.Bottom - Math.Min(size.Height, area.Height));
        int x = Math.Clamp(desiredLocation.X, area.Left, maxX);
        int y = Math.Clamp(desiredLocation.Y, area.Top, maxY);
        return new Point(x, y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
}
