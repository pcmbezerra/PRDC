using System.ComponentModel;

namespace PRDC.MultiWindowPoC;

internal sealed class SessionWindowForm : Form
{
    private readonly SessionTransferCoordinator _coordinator;
    private readonly SessionWindowForm? _primaryWindow;
    private readonly List<string> _dpiEvents = [];

    public SessionWindowForm(
        string windowId,
        bool isPrimary,
        SessionTransferCoordinator coordinator,
        SessionWindowForm? primaryWindow = null,
        Size? initialSize = null)
    {
        WindowId = windowId;
        IsPrimary = isPrimary;
        _coordinator = coordinator;
        _primaryWindow = primaryWindow;

        Text = isPrimary
            ? $"PRDC RFC-007 PoC — Janela Primária ({windowId})"
            : $"PRDC RFC-007 PoC — Janela Secundária ({windowId})";
        StartPosition = FormStartPosition.Manual;
        Size = initialSize ?? (isPrimary ? new Size(920, 620) : new Size(1060, 700));
        BackColor = Color.FromArgb(24, 28, 36);

        SessionTabs = new TabControl
        {
            Dock = DockStyle.Fill
        };

        Controls.Add(SessionTabs);
    }

    public string WindowId { get; }
    public bool IsPrimary { get; }
    public TabControl SessionTabs { get; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool AllowDisposeHostedSessionsOnClose { get; set; }
    public IReadOnlyList<string> DpiEvents => _dpiEvents;
    public IReadOnlyList<TransferResult> LastCloseReturnResults { get; private set; } = [];

    public event Action<string>? DiagnosticEvent;

    public TabPage AttachNewSession(SessionContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        if (!IsHandleCreated)
        {
            CreateControl();
        }

        if (!SessionTabs.IsHandleCreated)
        {
            SessionTabs.CreateControl();
        }

        TabPage tab = new(container.Title)
        {
            Tag = container,
            BackColor = Color.FromArgb(16, 20, 26)
        };

        SessionTabs.TabPages.Add(tab);
        SessionTabs.SelectedTab = tab;
        if (!tab.IsHandleCreated)
        {
            tab.CreateControl();
        }

        tab.Controls.Add(container);
        container.Dock = DockStyle.Fill;
        container.NotifyReparented(this);
        return tab;
    }

    public TabPage? FindTabPage(SessionContainer container)
    {
        foreach (TabPage tab in SessionTabs.TabPages)
        {
            if (ReferenceEquals(tab.Tag, container) || tab.Controls.Contains(container))
            {
                return tab;
            }
        }

        return null;
    }

    public SessionContainer? GetSelectedSession()
    {
        return SessionTabs.SelectedTab?.Tag as SessionContainer;
    }

    public IReadOnlyList<SessionContainer> GetHostedSessions()
    {
        List<SessionContainer> result = [];
        foreach (TabPage tab in SessionTabs.TabPages)
        {
            if (tab.Tag is SessionContainer container)
            {
                result.Add(container);
            }
        }

        return result;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        string msg = $"[{DateTime.Now:HH:mm:ss.fff}] [DPI:{WindowId}] {e.DeviceDpiOld} -> {e.DeviceDpiNew}";
        _dpiEvents.Add(msg);
        DiagnosticEvent?.Invoke(msg);

        foreach (SessionContainer session in GetHostedSessions())
        {
            session.NotifyReparented(this);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!IsPrimary && !AllowDisposeHostedSessionsOnClose && _primaryWindow is not null && !_primaryWindow.IsDisposed)
        {
            IReadOnlyList<SessionContainer> remaining = GetHostedSessions();
            if (remaining.Count > 0)
            {
                IReadOnlyList<TransferResult> results = _coordinator.ReturnAllSessions(this, _primaryWindow);
                LastCloseReturnResults = results;

                if (results.Any(r => !r.Succeeded) || GetHostedSessions().Count > 0)
                {
                    DiagnosticEvent?.Invoke($"[CLOSE:{WindowId}] Falha ao devolver sessões para a janela primária; fechamento cancelado.");
                    e.Cancel = true;
                    return;
                }

                DiagnosticEvent?.Invoke($"[CLOSE:{WindowId}] {results.Count} sessão(ões) devolvida(s) com segurança à janela primária.");
            }
        }

        base.OnFormClosing(e);
    }
}
