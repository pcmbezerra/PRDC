using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using System.Xml.Linq;

namespace PRDC;

internal sealed record SessionTabStripCallbacks(
    Func<XElement, Color> GetServerStatusColor,
    Action<RdpSession, Form> RequestCloseSession,
    Action<RdpSession> RequestReconnectSession,
    Action<RdpSession> RequestDisconnectSession,
    Action<RdpSession> RequestLogOffSession,
    Func<RdpSession, bool> CanReconnectSession,
    Func<RdpSession, Point?, bool, SessionWindowForm?> DetachSessionToNewWindow,
    Action<RdpSession, ISessionWindowHost, int?> MoveSessionToWindow,
    Action<RdpSession> ReturnSessionToPrimary);

/// <summary>
/// Controlador compartilhado para abas de sessão em <see cref="MainForm"/> e <see cref="SessionWindowForm"/>:
/// renderização owner-draw, botão fechar, menu de contexto multi-window e drag-and-drop intra/inter-janelas.
/// </summary>
internal sealed class SessionTabStripController : IDisposable
{
    private const int DefaultSessionTabWidth = 110;
    private const int MinimumSessionTabWidth = 76;
    private const int SessionTabCloseButtonSize = 16;
    private const int SessionTabHorizontalChrome = 58;
    private const int StatusCircleDiameter = 10;
    private const int StatusCircleSpacing = 6;
    private static readonly Color DisconnectedStatusColor = Color.FromArgb(220, 53, 69);

    private readonly ISessionWindowHost _ownerWindow;
    private readonly TabControl _tabControl;
    private readonly WindowManager _windowManager;
    private readonly SessionTransferCoordinator _transferCoordinator;
    private readonly SessionTabStripCallbacks _callbacks;
    private readonly ContextMenuStrip _contextMenu = new();

    private RdpSession? _contextMenuSession;
    private RdpSession? _pendingDragSession;
    private int _pendingDragSourceIndex = -1;
    private Point _dragStartPoint;
    private bool _isDragging;
    private ISessionWindowHost? _dragHoverWindow;
    private int _dragHoverTargetIndex = -1;
    private bool _dragHoverDetachOutside;

    private int _externalDropIndicatorIndex = -1;
    private bool _externalDropInsertBefore = true;
    private bool _updatingTabSizes;
    private bool _disposed;

    public SessionTabStripController(
        ISessionWindowHost ownerWindow,
        WindowManager windowManager,
        SessionTransferCoordinator transferCoordinator,
        SessionTabStripCallbacks callbacks)
    {
        _ownerWindow = ownerWindow ?? throw new ArgumentNullException(nameof(ownerWindow));
        _tabControl = ownerWindow.SessionTabs;
        _windowManager = windowManager ?? throw new ArgumentNullException(nameof(windowManager));
        _transferCoordinator = transferCoordinator ?? throw new ArgumentNullException(nameof(transferCoordinator));
        _callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));

        _tabControl.DrawItem += OnDrawItem;
        _tabControl.MouseDown += OnMouseDown;
        _tabControl.MouseMove += OnMouseMove;
        _tabControl.MouseUp += OnMouseUp;
        _tabControl.MouseCaptureChanged += OnMouseCaptureChanged;
        _tabControl.SizeChanged += OnSizeChanged;
        _ownerWindow.HostForm.Deactivate += OnOwnerFormDeactivate;
    }

    public bool IsDragging => _isDragging;

    public bool HasPendingOrActiveDrag => _isDragging || _pendingDragSession is not null;

    public void UpdateTabSizes()
    {
        if (_disposed || _tabControl.IsDisposed || _updatingTabSizes)
        {
            return;
        }

        int tabCount = _tabControl.TabPages.Count;
        if (tabCount == 0)
        {
            return;
        }

        _updatingTabSizes = true;
        try
        {
            Font font = _ownerWindow.HostForm.Font;
            int maxTextWidth = 0;
            foreach (TabPage page in _tabControl.TabPages)
            {
                int textWidth = TextRenderer.MeasureText(
                    page.Text,
                    font,
                    Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
                if (textWidth > maxTextWidth)
                {
                    maxTextWidth = textWidth;
                }
            }

            int fullTabWidth = Math.Max(DefaultSessionTabWidth, maxTextWidth + SessionTabHorizontalChrome);
            int availableWidth = _tabControl.ClientSize.Width > 12
                ? _tabControl.ClientSize.Width - 8
                : (_tabControl.Parent?.ClientSize.Width ?? 0) - 8;
            int targetWidth = availableWidth > 0 && (fullTabWidth * tabCount) > availableWidth
                ? Math.Max(MinimumSessionTabWidth, availableWidth / tabCount)
                : fullTabWidth;
            int targetHeight = Math.Max(26, font.Height + 10);
            Size targetSize = new(targetWidth, targetHeight);
            if (_tabControl.ItemSize != targetSize)
            {
                _tabControl.ItemSize = targetSize;
            }
        }
        finally
        {
            _updatingTabSizes = false;
        }
    }

    public void InvalidateTabHeaders()
    {
        if (_disposed || _tabControl.IsDisposed || !_tabControl.IsHandleCreated || _tabControl.TabPages.Count == 0)
        {
            return;
        }

        for (int index = 0; index < _tabControl.TabPages.Count; index++)
        {
            _tabControl.Invalidate(_tabControl.GetTabRect(index));
        }
    }

    public void ShowExternalDropIndicator(int targetIndex, bool insertBefore)
    {
        if (_disposed || _tabControl.IsDisposed)
        {
            return;
        }

        if (_externalDropIndicatorIndex == targetIndex && _externalDropInsertBefore == insertBefore)
        {
            return;
        }

        _externalDropIndicatorIndex = targetIndex;
        _externalDropInsertBefore = insertBefore;
        InvalidateTabHeaders();
    }

    public void ClearDropIndicator()
    {
        if (_externalDropIndicatorIndex < 0)
        {
            return;
        }

        _externalDropIndicatorIndex = -1;
        InvalidateTabHeaders();
    }

    public void BeginDrag(RdpSession session, int sourceIndex, Point startPoint)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (sourceIndex < 0 || sourceIndex >= _tabControl.TabPages.Count)
        {
            return;
        }

        _pendingDragSession = session;
        _pendingDragSourceIndex = sourceIndex;
        _dragStartPoint = startPoint;
        _isDragging = false;
        _dragHoverWindow = null;
        _dragHoverTargetIndex = -1;
        _dragHoverDetachOutside = false;
    }

    public void UpdateDrag(Point clientLocation, int? explicitLocalTargetIndex = null)
    {
        if (_pendingDragSession is null)
        {
            return;
        }

        if (!_isDragging)
        {
            int thresholdX = Math.Max(4, SystemInformation.DragSize.Width / 2);
            int thresholdY = Math.Max(4, SystemInformation.DragSize.Height / 2);
            if (Math.Abs(clientLocation.X - _dragStartPoint.X) < thresholdX
                && Math.Abs(clientLocation.Y - _dragStartPoint.Y) < thresholdY)
            {
                return;
            }

            _isDragging = true;
            _tabControl.Cursor = Cursors.SizeWE;
        }

        if (explicitLocalTargetIndex.HasValue)
        {
            _dragHoverWindow = _ownerWindow;
            _dragHoverDetachOutside = false;
            int idx = explicitLocalTargetIndex.Value;
            if (idx != _dragHoverTargetIndex)
            {
                _dragHoverTargetIndex = idx;
                InvalidateTabHeaders();
            }

            return;
        }

        if (!_tabControl.IsHandleCreated)
        {
            return;
        }

        Point screenPoint = _tabControl.PointToScreen(clientLocation);
        UpdateDragAtScreenPoint(screenPoint, clientLocation);
    }

    internal void UpdateDragAtScreenPoint(Point screenPoint, Point? localClientPoint = null)
    {
        if (_pendingDragSession is null || !_isDragging)
        {
            return;
        }

        ISessionWindowHost? hoveredWindow = _windowManager.FindWindowAtScreenPoint(screenPoint);
        _windowManager.ClearAllDropIndicators();

        if (ReferenceEquals(hoveredWindow, _ownerWindow))
        {
            Point localPoint = localClientPoint ?? _tabControl.PointToClient(screenPoint);
            int localIndex = ResolveLocalDropTargetIndex(_tabControl, localPoint);
            _dragHoverWindow = _ownerWindow;
            _dragHoverDetachOutside = false;
            _dragHoverTargetIndex = localIndex;
            _tabControl.Cursor = localIndex >= 0 ? Cursors.SizeWE : Cursors.Default;
            InvalidateTabHeaders();
            return;
        }

        if (hoveredWindow is not null && !hoveredWindow.IsDisposed)
        {
            _dragHoverWindow = hoveredWindow;
            _dragHoverDetachOutside = false;

            TabControl targetTabs = hoveredWindow.SessionTabs;
            int targetIdx = targetTabs.TabPages.Count;
            if (targetTabs.IsHandleCreated && targetTabs.TabPages.Count > 0)
            {
                Point targetLocal = targetTabs.PointToClient(screenPoint);
                int stripIdx = ResolveLocalDropTargetIndex(targetTabs, targetLocal);
                if (stripIdx >= 0)
                {
                    targetIdx = stripIdx;
                    hoveredWindow.ShowExternalDropIndicator(stripIdx, insertBefore: true);
                }
                else
                {
                    hoveredWindow.ShowExternalDropIndicator(targetTabs.TabPages.Count - 1, insertBefore: false);
                }
            }

            _dragHoverTargetIndex = targetIdx;
            _tabControl.Cursor = Cursors.Hand;
            InvalidateTabHeaders();
            return;
        }

        // Fora de todas as janelas PRDC: permite destacar se houver tela válida e se não for aba única em secundária.
        bool canDetachOutside = WindowManager.IsPointOnAnyMonitor(screenPoint)
            && (_ownerWindow.IsPrimaryWindow || _tabControl.TabPages.Count > 1);
        _dragHoverWindow = null;
        _dragHoverTargetIndex = -1;
        _dragHoverDetachOutside = canDetachOutside;
        _tabControl.Cursor = canDetachOutside ? Cursors.SizeAll : Cursors.No;
        InvalidateTabHeaders();
    }

    public bool CompleteDrag(Point clientLocation, int? explicitLocalTargetIndex = null)
    {
        if (_pendingDragSession is null)
        {
            return false;
        }

        RdpSession session = _pendingDragSession;
        int sourceIndex = _pendingDragSourceIndex;
        bool wasDragging = _isDragging;
        ISessionWindowHost? hoverWindow = _dragHoverWindow;
        int hoverTargetIndex = _dragHoverTargetIndex;
        bool detachOutside = _dragHoverDetachOutside;

        Point? screenPoint = _tabControl.IsHandleCreated
            ? _tabControl.PointToScreen(clientLocation)
            : null;

        CancelDrag();

        if (!wasDragging)
        {
            return false;
        }

        if (explicitLocalTargetIndex.HasValue)
        {
            int target = explicitLocalTargetIndex.Value;
            if (target < 0 || target == sourceIndex)
            {
                return false;
            }

            return _transferCoordinator.Reorder(session, target).Succeeded;
        }

        if (screenPoint is Point pt)
        {
            return CompleteDragAtScreenPoint(session, sourceIndex, pt, hoverWindow, hoverTargetIndex, detachOutside);
        }

        return false;
    }

    internal bool CompleteDragAtScreenPoint(
        RdpSession session,
        int sourceIndex,
        Point screenPoint,
        ISessionWindowHost? cachedHoverWindow = null,
        int cachedTargetIndex = -1,
        bool? explicitDetachOutside = null)
    {
        ISessionWindowHost? targetWindow = cachedHoverWindow ?? _windowManager.FindWindowAtScreenPoint(screenPoint);
        if (targetWindow is not null && targetWindow.IsDisposed)
        {
            return false;
        }

        if (ReferenceEquals(targetWindow, _ownerWindow))
        {
            int targetIndex = cachedTargetIndex >= 0
                ? cachedTargetIndex
                : (_tabControl.IsHandleCreated
                    ? ResolveLocalDropTargetIndex(_tabControl, _tabControl.PointToClient(screenPoint))
                    : -1);
            if (targetIndex < 0 || targetIndex == sourceIndex)
            {
                return false;
            }

            return _transferCoordinator.Reorder(session, targetIndex).Succeeded;
        }

        if (targetWindow is not null)
        {
            int? insertIdx = cachedTargetIndex >= 0 ? cachedTargetIndex : null;
            return _transferCoordinator.Transfer(session, _ownerWindow, targetWindow, insertIdx).Succeeded;
        }

        bool shouldDetach = explicitDetachOutside
            ?? (WindowManager.IsPointOnAnyMonitor(screenPoint)
                && (_ownerWindow.IsPrimaryWindow || _tabControl.TabPages.Count > 1));

        if (!shouldDetach)
        {
            return false;
        }

        Point dropLocation = new(Math.Max(0, screenPoint.X - 120), Math.Max(0, screenPoint.Y - 16));
        SessionWindowForm? created = _callbacks.DetachSessionToNewWindow(session, dropLocation, true);
        return created is not null;
    }

    public void CancelDrag()
    {
        bool hadState = _isDragging || _dragHoverTargetIndex >= 0 || _dragHoverWindow is not null || _dragHoverDetachOutside;
        _pendingDragSession = null;
        _pendingDragSourceIndex = -1;
        _isDragging = false;
        _dragHoverWindow = null;
        _dragHoverTargetIndex = -1;
        _dragHoverDetachOutside = false;

        if (!_tabControl.IsDisposed && _tabControl.Cursor != Cursors.Default)
        {
            _tabControl.Cursor = Cursors.Default;
        }

        _windowManager.ClearAllDropIndicators();
        if (hadState)
        {
            InvalidateTabHeaders();
        }
    }

    public void CancelDragIfForSession(RdpSession session)
    {
        if (ReferenceEquals(_pendingDragSession, session))
        {
            CancelDrag();
        }
    }

    public void ApplyTheme()
    {
        if (_disposed || _contextMenu.IsDisposed)
        {
            return;
        }

        bool isDark = ThemeManager.IsDark;
        _contextMenu.Renderer = isDark ? ThemeManager.DarkRenderer : ThemeManager.LightRenderer;
        _contextMenu.BackColor = ThemeManager.SurfaceBackground;
        _contextMenu.ForeColor = ThemeManager.TextPrimary;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelDrag();

        _tabControl.DrawItem -= OnDrawItem;
        _tabControl.MouseDown -= OnMouseDown;
        _tabControl.MouseMove -= OnMouseMove;
        _tabControl.MouseUp -= OnMouseUp;
        _tabControl.MouseCaptureChanged -= OnMouseCaptureChanged;
        _tabControl.SizeChanged -= OnSizeChanged;
        _ownerWindow.HostForm.Deactivate -= OnOwnerFormDeactivate;

        _contextMenu.Dispose();
    }

    private void OnDrawItem(object? sender, DrawItemEventArgs eventArgs)
    {
        if (eventArgs.Index < 0 || eventArgs.Index >= _tabControl.TabPages.Count)
        {
            return;
        }

        TabPage page = _tabControl.TabPages[eventArgs.Index];
        bool isDark = ThemeManager.IsDark;
        bool selected = (eventArgs.State & DrawItemState.Selected) == DrawItemState.Selected;
        Color background = isDark
            ? (selected ? ThemeManager.ControlBackground : ThemeManager.SurfaceBackground)
            : (selected ? SystemColors.Window : SystemColors.Control);
        Color textColor = isDark ? ThemeManager.TextPrimary : SystemColors.ControlText;

        using (SolidBrush backgroundBrush = new(background))
        {
            eventArgs.Graphics.FillRectangle(backgroundBrush, eventArgs.Bounds);
        }

        Rectangle circleBounds = new(
            eventArgs.Bounds.Left + 7,
            eventArgs.Bounds.Top + ((eventArgs.Bounds.Height - StatusCircleDiameter) / 2),
            StatusCircleDiameter,
            StatusCircleDiameter);
        Color statusColor = page.Tag is RdpSession session
            ? _callbacks.GetServerStatusColor(session.ServerElement)
            : DisconnectedStatusColor;
        DrawStatusCircle(eventArgs.Graphics, circleBounds, statusColor);

        Rectangle closeButton = GetCloseButtonBounds(eventArgs.Bounds);
        Rectangle textBounds = Rectangle.FromLTRB(
            circleBounds.Right + StatusCircleSpacing,
            eventArgs.Bounds.Top,
            closeButton.Left - 4,
            eventArgs.Bounds.Bottom);
        TextRenderer.DrawText(
            eventArgs.Graphics,
            page.Text,
            _ownerWindow.HostForm.Font,
            textBounds,
            textColor,
            TextFormatFlags.Left
                | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine
                | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix);

        const int glyphInset = 4;
        using Pen closePen = new(textColor, 1.5F);
        eventArgs.Graphics.DrawLine(
            closePen,
            closeButton.Left + glyphInset,
            closeButton.Top + glyphInset,
            closeButton.Right - glyphInset - 1,
            closeButton.Bottom - glyphInset - 1);
        eventArgs.Graphics.DrawLine(
            closePen,
            closeButton.Right - glyphInset - 1,
            closeButton.Top + glyphInset,
            closeButton.Left + glyphInset,
            closeButton.Bottom - glyphInset - 1);

        if (selected && !isDark)
        {
            ControlPaint.DrawFocusRectangle(eventArgs.Graphics, eventArgs.Bounds);
        }

        // Indicador visual de inserção (reordenação local ou arraste vindo de outra janela).
        bool drawLocalIndicator = _isDragging
            && ReferenceEquals(_dragHoverWindow, _ownerWindow)
            && _dragHoverTargetIndex == eventArgs.Index
            && _pendingDragSourceIndex >= 0
            && _dragHoverTargetIndex != _pendingDragSourceIndex;

        bool drawExternalIndicator = _externalDropIndicatorIndex == eventArgs.Index;

        if (drawLocalIndicator || drawExternalIndicator)
        {
            const int indicatorWidth = 3;
            bool insertLeft = drawLocalIndicator
                ? _dragHoverTargetIndex < _pendingDragSourceIndex
                : _externalDropInsertBefore;
            int indicatorX = insertLeft
                ? eventArgs.Bounds.Left
                : Math.Max(eventArgs.Bounds.Left, eventArgs.Bounds.Right - indicatorWidth);
            Rectangle indicatorBounds = new(
                indicatorX,
                eventArgs.Bounds.Top + 2,
                indicatorWidth,
                Math.Max(1, eventArgs.Bounds.Height - 4));
            using SolidBrush indicatorBrush = new(ThemeManager.AccentColor);
            eventArgs.Graphics.FillRectangle(indicatorBrush, indicatorBounds);
        }
    }

    private void OnMouseDown(object? sender, MouseEventArgs eventArgs)
    {
        if (eventArgs.Button == MouseButtons.Right)
        {
            if (HasPendingOrActiveDrag)
            {
                CancelDrag();
                return;
            }

            ShowContextMenuForPoint(eventArgs.Location);
            return;
        }

        if (eventArgs.Button != MouseButtons.Left)
        {
            if (HasPendingOrActiveDrag)
            {
                CancelDrag();
            }

            return;
        }

        for (int index = 0; index < _tabControl.TabPages.Count; index++)
        {
            Rectangle tabBounds = _tabControl.GetTabRect(index);
            if (!tabBounds.Contains(eventArgs.Location))
            {
                continue;
            }

            if (GetCloseButtonBounds(tabBounds).Contains(eventArgs.Location))
            {
                CancelDrag();
                _tabControl.SelectedIndex = index;
                if (_tabControl.TabPages[index].Tag is RdpSession closingSession)
                {
                    _callbacks.RequestCloseSession(closingSession, _ownerWindow.HostForm);
                }

                return;
            }

            if (_tabControl.TabPages[index].Tag is RdpSession session)
            {
                BeginDrag(session, index, eventArgs.Location);
            }

            return;
        }

        CancelDrag();
    }

    private void OnMouseMove(object? sender, MouseEventArgs eventArgs)
    {
        if (_pendingDragSession is null)
        {
            return;
        }

        if ((eventArgs.Button & MouseButtons.Left) == 0)
        {
            CancelDrag();
            return;
        }

        UpdateDrag(eventArgs.Location);
    }

    private void OnMouseUp(object? sender, MouseEventArgs eventArgs)
    {
        if (_pendingDragSession is null)
        {
            return;
        }

        if (eventArgs.Button != MouseButtons.Left)
        {
            CancelDrag();
            return;
        }

        CompleteDrag(eventArgs.Location);
    }

    private void OnMouseCaptureChanged(object? sender, EventArgs e)
    {
        CancelDrag();
    }

    private void OnOwnerFormDeactivate(object? sender, EventArgs e)
    {
        CancelDrag();
    }

    private void OnSizeChanged(object? sender, EventArgs e)
    {
        UpdateTabSizes();
    }

    private void ShowContextMenuForPoint(Point location)
    {
        int tabIndex = -1;
        for (int index = 0; index < _tabControl.TabPages.Count; index++)
        {
            if (_tabControl.GetTabRect(index).Contains(location))
            {
                tabIndex = index;
                break;
            }
        }

        if (tabIndex < 0 || _tabControl.TabPages[tabIndex].Tag is not RdpSession session)
        {
            return;
        }

        _tabControl.SelectedIndex = tabIndex;
        _contextMenuSession = session;
        BuildContextMenu(session);
        ApplyTheme();
        _contextMenu.Show(_tabControl, location);
    }

    internal ContextMenuStrip BuildContextMenuForTest(RdpSession session)
    {
        _contextMenuSession = session;
        BuildContextMenu(session);
        return _contextMenu;
    }

    private void BuildContextMenu(RdpSession session)
    {
        _contextMenu.Items.Clear();

        bool canMoveCrossWindow = _transferCoordinator.CanTransferSession(session, isCrossWindow: true, out _);
        bool canDetachNewWindow = canMoveCrossWindow
            && (_ownerWindow.IsPrimaryWindow || _tabControl.TabPages.Count > 1);

        ToolStripMenuItem detachItem = new("Destacar para &nova janela")
        {
            Enabled = canDetachNewWindow
        };
        detachItem.Click += (_, _) =>
        {
            if (_contextMenuSession is not null)
            {
                _callbacks.DetachSessionToNewWindow(_contextMenuSession, null, true);
            }
        };
        _contextMenu.Items.Add(detachItem);

        IReadOnlyList<ISessionWindowHost> otherWindows = _windowManager.AllWindows
            .Where(w => !ReferenceEquals(w, _ownerWindow))
            .ToArray();

        ToolStripMenuItem moveToWindowItem = new("&Mover para janela")
        {
            Enabled = canMoveCrossWindow && otherWindows.Count > 0
        };
        foreach (ISessionWindowHost target in otherWindows)
        {
            ISessionWindowHost capturedTarget = target;
            ToolStripMenuItem targetItem = new(capturedTarget.WindowTitle);
            targetItem.Click += (_, _) =>
            {
                if (_contextMenuSession is not null)
                {
                    _callbacks.MoveSessionToWindow(_contextMenuSession, capturedTarget, null);
                }
            };
            moveToWindowItem.DropDownItems.Add(targetItem);
        }

        _contextMenu.Items.Add(moveToWindowItem);

        if (!_ownerWindow.IsPrimaryWindow)
        {
            ToolStripMenuItem returnItem = new("&Retornar para janela principal")
            {
                Enabled = canMoveCrossWindow
            };
            returnItem.Click += (_, _) =>
            {
                if (_contextMenuSession is not null)
                {
                    _callbacks.ReturnSessionToPrimary(_contextMenuSession);
                }
            };
            _contextMenu.Items.Add(returnItem);
        }

        _contextMenu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem reconnectItem = new("Re&conectar")
        {
            Enabled = _callbacks.CanReconnectSession(session)
        };
        reconnectItem.Click += (_, _) =>
        {
            if (_contextMenuSession is not null)
            {
                _callbacks.RequestReconnectSession(_contextMenuSession);
            }
        };
        _contextMenu.Items.Add(reconnectItem);

        ToolStripMenuItem disconnectItem = new("&Desconectar")
        {
            Enabled = SessionManager.IsSessionActive(session)
        };
        disconnectItem.Click += (_, _) =>
        {
            if (_contextMenuSession is not null)
            {
                _callbacks.RequestDisconnectSession(_contextMenuSession);
            }
        };
        _contextMenu.Items.Add(disconnectItem);

        if (session.SupportsLogOff)
        {
            ToolStripMenuItem logOffItem = new("Fazer &logoff")
            {
                Enabled = session.ConnectionState == RdpConnectionState.LoggedIn && !session.IsLogOffPending
            };
            logOffItem.Click += (_, _) =>
            {
                if (_contextMenuSession is not null)
                {
                    _callbacks.RequestLogOffSession(_contextMenuSession);
                }
            };
            _contextMenu.Items.Add(logOffItem);
        }

        _contextMenu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem closeItem = new("&Fechar aba");
        closeItem.Click += (_, _) =>
        {
            if (_contextMenuSession is not null)
            {
                _callbacks.RequestCloseSession(_contextMenuSession, _ownerWindow.HostForm);
            }
        };
        _contextMenu.Items.Add(closeItem);
    }

    private static int ResolveLocalDropTargetIndex(TabControl tabs, Point location)
    {
        int count = tabs.TabPages.Count;
        if (count == 0 || !tabs.IsHandleCreated)
        {
            return -1;
        }

        Rectangle firstBounds = tabs.GetTabRect(0);
        Rectangle lastBounds = tabs.GetTabRect(count - 1);
        int stripTop = Math.Min(firstBounds.Top, lastBounds.Top) - 24;
        int stripBottom = Math.Max(firstBounds.Bottom, lastBounds.Bottom) + 24;
        int stripLeft = firstBounds.Left - 24;
        int stripRight = Math.Max(lastBounds.Right, tabs.ClientSize.Width) + 24;

        if (location.Y < stripTop || location.Y > stripBottom || location.X < stripLeft || location.X > stripRight)
        {
            return -1;
        }

        for (int index = 0; index < count; index++)
        {
            Rectangle tabBounds = tabs.GetTabRect(index);
            if (location.X >= tabBounds.Left && location.X <= tabBounds.Right)
            {
                return index;
            }
        }

        if (location.X < firstBounds.Left)
        {
            return 0;
        }

        if (location.X > lastBounds.Right)
        {
            return count - 1;
        }

        return -1;
    }

    private static Rectangle GetCloseButtonBounds(Rectangle tabBounds)
    {
        return new Rectangle(
            tabBounds.Right - SessionTabCloseButtonSize - 4,
            tabBounds.Top + ((tabBounds.Height - SessionTabCloseButtonSize) / 2),
            SessionTabCloseButtonSize,
            SessionTabCloseButtonSize);
    }

    private static void DrawStatusCircle(Graphics graphics, Rectangle bounds, Color color)
    {
        SmoothingMode previousMode = graphics.SmoothingMode;
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using SolidBrush brush = new(color);
            graphics.FillEllipse(brush, bounds);
        }
        finally
        {
            graphics.SmoothingMode = previousMode;
        }
    }
}
