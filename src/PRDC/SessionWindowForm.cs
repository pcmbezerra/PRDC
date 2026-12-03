using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PRDC;

/// <summary>
/// Janela secundária leve na mesma thread STA para hospedar abas de sessão destacadas,
/// reutilizando <see cref="TabControl"/> nativo e <see cref="SessionTabStripController"/>.
/// </summary>
internal sealed class SessionWindowForm : Form, ISessionWindowHost
{
    private readonly int _windowNumber;
    private readonly WindowManager _windowManager;
    private readonly SessionTransferCoordinator _transferCoordinator;
    private readonly Action<SessionWindowForm, RdpSession?> _onSelectionOrActivationChanged;
    private readonly Action _onQuickOpenRequested;
    private readonly Action<RdpSession, Form> _onCloseSessionRequested;
    private readonly Action<RdpSession> _onReconnectRequested;
    private readonly Action<RdpSession> _onDisconnectRequested;

    private readonly TabControl _sessionTabs = new()
    {
        Dock = DockStyle.Fill,
        DrawMode = TabDrawMode.OwnerDrawFixed,
        SizeMode = TabSizeMode.Fixed,
        ItemSize = new Size(110, 26)
    };

    private readonly SessionTabStripController _tabStripController;
    private bool _suppressSelectionEvents;
    private bool _closingAsEmpty;
    private bool _closingForGlobalShutdown;
    private bool _cleanedUp;
    private bool _applyingTheme;

    public SessionWindowForm(
        int windowNumber,
        Icon? icon,
        WindowManager windowManager,
        SessionTransferCoordinator transferCoordinator,
        SessionTabStripCallbacks tabCallbacks,
        Action<SessionWindowForm, RdpSession?> onSelectionOrActivationChanged,
        Action onQuickOpenRequested)
    {
        _windowNumber = windowNumber;
        _windowManager = windowManager ?? throw new ArgumentNullException(nameof(windowManager));
        _transferCoordinator = transferCoordinator ?? throw new ArgumentNullException(nameof(transferCoordinator));
        _onSelectionOrActivationChanged = onSelectionOrActivationChanged ?? throw new ArgumentNullException(nameof(onSelectionOrActivationChanged));
        _onQuickOpenRequested = onQuickOpenRequested ?? throw new ArgumentNullException(nameof(onQuickOpenRequested));
        _onCloseSessionRequested = tabCallbacks.RequestCloseSession;
        _onReconnectRequested = tabCallbacks.RequestReconnectSession;
        _onDisconnectRequested = tabCallbacks.RequestDisconnectSession;

        WindowId = Guid.NewGuid();
        WindowTitle = $"Janela secundária {windowNumber}";
        Text = $"PRDC — {WindowTitle}";
        Icon = icon;
        MinimumSize = new Size(640, 420);
        Padding = new Padding(3);

        Controls.Add(_sessionTabs);

        _tabStripController = new SessionTabStripController(
            this,
            windowManager,
            transferCoordinator,
            tabCallbacks);

        _sessionTabs.SelectedIndexChanged += OnSelectedIndexChanged;
        Activated += OnWindowActivated;
        ThemeManager.ThemeChanged += ApplyCurrentTheme;

        ApplyCurrentTheme();
    }

    public Guid WindowId { get; }

    public string WindowTitle { get; }

    public bool IsPrimaryWindow => false;

    public Form HostForm => this;

    public TabControl SessionTabs => _sessionTabs;

    internal SessionTabStripController TabStripController => _tabStripController;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool InjectReturnFailureOnCloseForTest { get; set; }

    internal IReadOnlyList<SessionTransferResult> LastCloseReturnResults { get; private set; } = [];

    public TabPage? GetSelectedSessionTab()
    {
        if (_sessionTabs.IsDisposed)
        {
            return null;
        }

        int index = _sessionTabs.SelectedIndex;
        if (index < 0 || index >= _sessionTabs.TabCount)
        {
            return null;
        }

        return _sessionTabs.TabPages[index];
    }

    public void SelectSessionTab(TabPage page)
    {
        int index = _sessionTabs.TabPages.IndexOf(page);
        if (index < 0)
        {
            return;
        }

        _sessionTabs.SelectedTab = page;
        if (_sessionTabs.SelectedIndex != index)
        {
            _sessionTabs.SelectedIndex = index;
        }

        UpdateWindowTitle();
    }

    public void SuppressTabSelectionEvents(bool suppress)
    {
        _suppressSelectionEvents = suppress;
    }

    public void EnsureSessionTabsVisible()
    {
        if (!_sessionTabs.IsDisposed && !_sessionTabs.Visible)
        {
            _sessionTabs.Visible = true;
        }
    }

    public void OnSessionTabLayoutChanged()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _tabStripController.UpdateTabSizes();
        _tabStripController.InvalidateTabHeaders();
        UpdateWindowTitle();
        _onSelectionOrActivationChanged(this, GetSelectedSessionTab()?.Tag as RdpSession);
    }

    public void ActivateWindow()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        if (!Visible)
        {
            Show();
        }

        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        BringToFront();
        Activate();
    }

    public void ShowExternalDropIndicator(int targetIndex, bool insertBefore)
    {
        _tabStripController.ShowExternalDropIndicator(targetIndex, insertBefore);
    }

    public void ClearDropIndicator()
    {
        _tabStripController.ClearDropIndicator();
    }

    public void CancelActiveTabDrag()
    {
        _tabStripController.CancelDrag();
    }

    public void UpdateWindowTitle()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        TabPage? selected = GetSelectedSessionTab();
        string desired = selected is not null && !string.IsNullOrWhiteSpace(selected.Text)
            ? $"{selected.Text} — PRDC ({WindowTitle})"
            : $"PRDC — {WindowTitle}";
        if (!string.Equals(Text, desired, StringComparison.Ordinal))
        {
            Text = desired;
        }
    }

    internal void CloseAsEmpty()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _closingAsEmpty = true;
        Close();
    }

    internal void CloseForGlobalShutdown()
    {
        if (IsDisposed || Disposing)
        {
            return;
        }

        _closingForGlobalShutdown = true;
        Close();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && _tabStripController.HasPendingOrActiveDrag)
        {
            _tabStripController.CancelDrag();
            return true;
        }

        if (keyData == (Keys.Control | Keys.P))
        {
            _onQuickOpenRequested();
            return true;
        }

        if (GetSelectedSessionTab()?.Tag is RdpSession session)
        {
            if (keyData == (Keys.Control | Keys.W))
            {
                _onCloseSessionRequested(session, this);
                return true;
            }

            if (keyData == (Keys.Control | Keys.Shift | Keys.R))
            {
                _onReconnectRequested(session);
                return true;
            }

            if (keyData == (Keys.Control | Keys.Shift | Keys.D))
            {
                _onDisconnectRequested(session);
                return true;
            }
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _tabStripController.CancelDrag();

        if (!_closingForGlobalShutdown && !_closingAsEmpty && !_windowManager.IsGlobalShutdown)
        {
            if (_sessionTabs.TabPages.Count > 0)
            {
                IReadOnlyList<SessionTransferResult> results = _transferCoordinator.ReturnAllSessionsToPrimary(
                    this,
                    injectFailureOnFirst: InjectReturnFailureOnCloseForTest);
                LastCloseReturnResults = results;

                if (results.Any(r => !r.Succeeded) || _sessionTabs.TabPages.Count > 0)
                {
                    e.Cancel = true;
                    return;
                }
            }
        }

        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        CleanupOwnedResources();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CleanupOwnedResources();
        }

        base.Dispose(disposing);
    }

    private void OnSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressSelectionEvents)
        {
            return;
        }

        _tabStripController.InvalidateTabHeaders();
        UpdateWindowTitle();
        _onSelectionOrActivationChanged(this, GetSelectedSessionTab()?.Tag as RdpSession);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_suppressSelectionEvents || IsDisposed)
        {
            return;
        }

        _onSelectionOrActivationChanged(this, GetSelectedSessionTab()?.Tag as RdpSession);
    }

    private void ApplyCurrentTheme()
    {
        if (_applyingTheme || IsDisposed || Disposing)
        {
            return;
        }

        try
        {
            _applyingTheme = true;
            ThemeManager.ApplyTheme(this);
            _tabStripController.ApplyTheme();
            _sessionTabs.Invalidate();
        }
        finally
        {
            _applyingTheme = false;
        }
    }

    private void CleanupOwnedResources()
    {
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;
        ThemeManager.ThemeChanged -= ApplyCurrentTheme;
        Activated -= OnWindowActivated;
        _sessionTabs.SelectedIndexChanged -= OnSelectedIndexChanged;
        _tabStripController.Dispose();
    }
}
