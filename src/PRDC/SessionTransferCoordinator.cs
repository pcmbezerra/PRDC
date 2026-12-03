using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace PRDC;

internal sealed record SessionTransferResult(
    bool Succeeded,
    bool RolledBack,
    bool RollbackFailed,
    bool BlockedByState,
    string? ErrorMessage)
{
    public static SessionTransferResult Success() =>
        new(Succeeded: true, RolledBack: false, RollbackFailed: false, BlockedByState: false, ErrorMessage: null);

    public static SessionTransferResult Blocked(string message) =>
        new(Succeeded: false, RolledBack: false, RollbackFailed: false, BlockedByState: true, ErrorMessage: message);

    public static SessionTransferResult FailedWithRollback(string message) =>
        new(Succeeded: false, RolledBack: true, RollbackFailed: false, BlockedByState: false, ErrorMessage: message);

    public static SessionTransferResult FailedWithoutRollback(string message) =>
        new(Succeeded: false, RolledBack: false, RollbackFailed: true, BlockedByState: false, ErrorMessage: message);
}

/// <summary>
/// Coordena de forma transacional a reordenação intra-janela e a transferência entre janelas
/// de um <see cref="SessionHostContainer"/> estável, garantindo preservação de handles,
/// rebind do WebView2, proteção contra reentrância e rollback atômico.
/// </summary>
internal sealed class SessionTransferCoordinator
{
    private readonly SessionManager _sessionManager;
    private readonly WindowManager _windowManager;
    private readonly HashSet<Guid> _inFlightSessionIds = [];
    private readonly Action<string>? _statusReporter;

    public SessionTransferCoordinator(
        SessionManager sessionManager,
        WindowManager windowManager,
        Action<string>? statusReporter = null)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _windowManager = windowManager ?? throw new ArgumentNullException(nameof(windowManager));
        _statusReporter = statusReporter;
    }

    public bool IsTransferInFlight(RdpSession session)
    {
        return session.Context is not null && _inFlightSessionIds.Contains(session.Context.SessionId);
    }

    public bool CanTransferSession(
        RdpSession session,
        bool isCrossWindow,
        out string? blockedReason)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (_windowManager.IsGlobalShutdown)
        {
            blockedReason = "O PRDC está em encerramento; movimentação de abas bloqueada.";
            return false;
        }

        if (!_sessionManager.Contains(session) || session.IsDisposed || session.Container.IsHostDisposed)
        {
            blockedReason = "A sessão não está mais ativa ou já foi encerrada.";
            return false;
        }

        if (session.IsClosing)
        {
            blockedReason = $"A sessão '{session.DisplayName}' está sendo encerrada e não pode ser movida.";
            return false;
        }

        if (session.IsLogOffPending)
        {
            blockedReason = $"A sessão '{session.DisplayName}' está em processo de logoff e não pode ser movida agora.";
            return false;
        }

        if (isCrossWindow && session.ConnectionState == RdpConnectionState.Connecting)
        {
            blockedReason = $"Aguarde a conclusão da conexão de '{session.DisplayName}' antes de mover para outra janela.";
            return false;
        }

        if (IsTransferInFlight(session))
        {
            blockedReason = $"Já existe uma transferência em andamento para '{session.DisplayName}'.";
            return false;
        }

        blockedReason = null;
        return true;
    }

    public SessionTransferResult Reorder(
        RdpSession session,
        int targetIndex,
        bool injectFailureAfterReparent = false,
        bool injectRollbackFailure = false)
    {
        ArgumentNullException.ThrowIfNull(session);

        ISessionWindowHost? hostWindow = _windowManager.GetWindowForSession(session);
        if (hostWindow is null)
        {
            return SessionTransferResult.Blocked("Janela hospedeira da sessão não encontrada.");
        }

        return Transfer(
            session,
            hostWindow,
            hostWindow,
            targetIndex,
            activateTargetWindow: false,
            suppressAutoCloseEmptySource: true,
            injectFailureAfterReparent: injectFailureAfterReparent,
            injectRollbackFailure: injectRollbackFailure);
    }

    public SessionTransferResult Transfer(
        RdpSession session,
        ISessionWindowHost targetWindow,
        int? targetIndex = null,
        bool activateTargetWindow = true,
        bool suppressAutoCloseEmptySource = false,
        bool injectFailureAfterReparent = false,
        bool injectRollbackFailure = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(targetWindow);

        ISessionWindowHost? sourceWindow = _windowManager.GetWindowForSession(session);
        if (sourceWindow is null)
        {
            return SessionTransferResult.Blocked("A sessão não está associada a nenhuma janela ativa.");
        }

        return Transfer(
            session,
            sourceWindow,
            targetWindow,
            targetIndex,
            activateTargetWindow,
            suppressAutoCloseEmptySource,
            injectFailureAfterReparent,
            injectRollbackFailure);
    }

    public SessionTransferResult Transfer(
        RdpSession session,
        ISessionWindowHost sourceWindow,
        ISessionWindowHost targetWindow,
        int? targetIndex = null,
        bool activateTargetWindow = true,
        bool suppressAutoCloseEmptySource = false,
        bool injectFailureAfterReparent = false,
        bool injectRollbackFailure = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sourceWindow);
        ArgumentNullException.ThrowIfNull(targetWindow);

        bool isCrossWindow = !ReferenceEquals(sourceWindow, targetWindow);
        if (!CanTransferSession(session, isCrossWindow, out string? blockedReason))
        {
            if (!string.IsNullOrWhiteSpace(blockedReason))
            {
                _statusReporter?.Invoke(blockedReason);
            }

            return SessionTransferResult.Blocked(blockedReason ?? "Transferência bloqueada pelo estado atual da sessão.");
        }

        if (!_windowManager.IsRegisteredWindow(sourceWindow) || !_windowManager.IsRegisteredWindow(targetWindow))
        {
            return SessionTransferResult.Blocked("Janela de origem ou destino indisponível.");
        }

        if (!ReferenceEquals(_windowManager.GetWindowForSession(session), sourceWindow))
        {
            return SessionTransferResult.Blocked("A sessão não pertence mais à janela de origem informada.");
        }

        TabPage sourcePage = session.Page;
        TabControl sourceTabs = sourceWindow.SessionTabs;
        TabControl targetTabs = targetWindow.SessionTabs;
        int sourceIndex = sourceTabs.TabPages.IndexOf(sourcePage);
        if (sourceIndex < 0)
        {
            return SessionTransferResult.Blocked("Aba visual da sessão não localizada na janela de origem.");
        }

        int resolvedTargetIndex;
        if (!isCrossWindow)
        {
            if (targetIndex is null || targetIndex.Value < 0 || targetIndex.Value >= sourceTabs.TabPages.Count)
            {
                return SessionTransferResult.Blocked("Índice de destino inválido para reordenação.");
            }

            resolvedTargetIndex = targetIndex.Value;
            if (resolvedTargetIndex == sourceIndex)
            {
                return SessionTransferResult.Blocked("A aba já está na posição solicitada.");
            }
        }
        else
        {
            int count = targetTabs.TabPages.Count;
            resolvedTargetIndex = targetIndex is int requested
                ? Math.Clamp(requested, 0, count)
                : count;
        }

        Guid sessionId = session.Context!.SessionId;
        if (!_inFlightSessionIds.Add(sessionId))
        {
            return SessionTransferResult.Blocked($"Já existe uma transferência em andamento para '{session.DisplayName}'.");
        }

        _windowManager.CancelAllActiveTabDrags();

        TabPage? targetPage = null;
        bool sourceWasSelected = ReferenceEquals(sourceWindow.GetSelectedSessionTab(), sourcePage);

        sourceWindow.SuppressTabSelectionEvents(true);
        if (isCrossWindow)
        {
            targetWindow.SuppressTabSelectionEvents(true);
        }

        sourceTabs.SuspendLayout();
        if (isCrossWindow)
        {
            targetTabs.SuspendLayout();
        }

        try
        {
            if (isCrossWindow)
            {
                targetWindow.EnsureSessionTabsVisible();
            }

            bool ensureHandles = sourceTabs.IsHandleCreated
                || targetTabs.IsHandleCreated
                || targetWindow.HostForm.IsHandleCreated;

            if (ensureHandles)
            {
                if (!targetWindow.HostForm.IsHandleCreated)
                {
                    targetWindow.HostForm.CreateControl();
                }

                if (!targetTabs.IsHandleCreated)
                {
                    targetTabs.CreateControl();
                }
            }

            targetPage = session.CreateVisualTabPage(sourcePage.Text);

            if (!isCrossWindow)
            {
                int insertIndex = resolvedTargetIndex > sourceIndex
                    ? resolvedTargetIndex + 1
                    : resolvedTargetIndex;
                if (insertIndex >= targetTabs.TabPages.Count)
                {
                    targetTabs.TabPages.Add(targetPage);
                }
                else
                {
                    targetTabs.TabPages.Insert(insertIndex, targetPage);
                }
            }
            else if (resolvedTargetIndex >= targetTabs.TabPages.Count)
            {
                targetTabs.TabPages.Add(targetPage);
            }
            else
            {
                targetTabs.TabPages.Insert(resolvedTargetIndex, targetPage);
            }

            // Garante handle criado na TabPage de destino ANTES de reparentar o contêiner estável,
            // evitando trânsito pelo Application.ParkingWindow.
            if (targetTabs.IsHandleCreated)
            {
                targetTabs.SelectedTab = targetPage;
                if (!targetPage.IsHandleCreated)
                {
                    targetPage.CreateControl();
                }
            }

            session.AttachToPage(targetPage);
            _windowManager.RegisterSessionLocation(session, targetWindow);

            if (injectFailureAfterReparent)
            {
                throw new InvalidOperationException("Falha controlada injetada pós-reparenting.");
            }

            if (sourcePage.Controls.Count > 0)
            {
                throw new InvalidOperationException(
                    "Invariante violada: a aba visual anterior ainda contém controles após o reparenting.");
            }

            sourceTabs.TabPages.Remove(sourcePage);
            NormalizeSelectedIndex(sourceTabs);
            SessionHostContainer.DisposeDetachedTabPage(sourcePage);

            if (isCrossWindow)
            {
                targetTabs.ResumeLayout(performLayout: true);
            }

            sourceTabs.ResumeLayout(performLayout: true);

            targetWindow.SelectSessionTab(targetPage);

            if (isCrossWindow)
            {
                targetWindow.SuppressTabSelectionEvents(false);
            }

            sourceWindow.SuppressTabSelectionEvents(false);

            targetPage.PerformLayout();
            session.Container.PerformLayout();
            session.NotifyReparented(targetWindow.HostForm);

            sourceWindow.OnSessionTabLayoutChanged();
            if (isCrossWindow)
            {
                targetWindow.OnSessionTabLayoutChanged();
                if (activateTargetWindow)
                {
                    targetWindow.ActivateWindow();
                    session.Container.FocusHost();
                }

                if (!suppressAutoCloseEmptySource)
                {
                    _windowManager.CloseEmptySecondaryWindowIfNeeded(sourceWindow);
                }
            }

            return SessionTransferResult.Success();
        }
        catch (Exception transferEx)
        {
            bool rolledBack = false;
            string? rollbackError = null;

            try
            {
                if (injectRollbackFailure)
                {
                    throw new InvalidOperationException("Falha controlada injetada durante o rollback.");
                }

                if (!sourcePage.IsDisposed && !sourceWindow.IsDisposed)
                {
                    if (!sourceTabs.TabPages.Contains(sourcePage))
                    {
                        int restoreIndex = Math.Clamp(sourceIndex, 0, sourceTabs.TabPages.Count);
                        sourceTabs.TabPages.Insert(restoreIndex, sourcePage);
                    }

                    if (sourceTabs.IsHandleCreated)
                    {
                        sourceTabs.SelectedTab = sourcePage;
                        if (!sourcePage.IsHandleCreated)
                        {
                            sourcePage.CreateControl();
                        }
                    }

                    session.AttachToPage(sourcePage);
                    _windowManager.RegisterSessionLocation(session, sourceWindow);
                }

                if (targetPage is not null && !targetPage.IsDisposed && targetPage.Controls.Count == 0)
                {
                    if (!targetWindow.IsDisposed && targetTabs.TabPages.Contains(targetPage))
                    {
                        targetTabs.TabPages.Remove(targetPage);
                        NormalizeSelectedIndex(targetTabs);
                    }

                    SessionHostContainer.DisposeDetachedTabPage(targetPage);
                }

                rolledBack = ReferenceEquals(session.Container.Parent, sourcePage)
                    && ReferenceEquals(session.Page, sourcePage)
                    && ReferenceEquals(_windowManager.GetWindowForSession(session), sourceWindow)
                    && !session.IsDisposed
                    && !session.Container.IsHostDisposed;
            }
            catch (Exception ex)
            {
                rolledBack = false;
                rollbackError = ex.Message;

                // Preserva o host sem descarte nem reconexão silenciosa e garante consistência do mapeamento
                // com a janela onde o contêiner efetivamente permaneceu.
                ISessionWindowHost actualWindow = ResolveActualHostingWindow(session, sourceWindow, targetWindow);
                if (_windowManager.IsRegisteredWindow(actualWindow))
                {
                    _windowManager.RegisterSessionLocation(session, actualWindow);
                }
            }
            finally
            {
                if (isCrossWindow && !targetTabs.IsDisposed)
                {
                    targetTabs.ResumeLayout(performLayout: true);
                }

                if (!sourceTabs.IsDisposed)
                {
                    sourceTabs.ResumeLayout(performLayout: true);
                }

                if (isCrossWindow)
                {
                    targetWindow.SuppressTabSelectionEvents(false);
                }

                sourceWindow.SuppressTabSelectionEvents(false);

                if (rolledBack && !sourcePage.IsDisposed && sourceTabs.TabPages.Contains(sourcePage))
                {
                    if (sourceWasSelected)
                    {
                        sourceWindow.SelectSessionTab(sourcePage);
                    }

                    session.NotifyReparented(sourceWindow.HostForm);
                }
                else if (!session.IsDisposed && !session.Container.IsHostDisposed)
                {
                    ISessionWindowHost actualWindow = ResolveActualHostingWindow(session, sourceWindow, targetWindow);
                    session.NotifyReparented(actualWindow.HostForm);
                }

                if (!sourceWindow.IsDisposed)
                {
                    sourceWindow.OnSessionTabLayoutChanged();
                }

                if (isCrossWindow && !targetWindow.IsDisposed)
                {
                    targetWindow.OnSessionTabLayoutChanged();
                }
            }

            if (rolledBack)
            {
                string message = $"Falha ao mover '{session.DisplayName}'; sessão preservada na origem ({transferEx.Message}).";
                _statusReporter?.Invoke(message);
                return SessionTransferResult.FailedWithRollback(message);
            }

            string criticalMessage =
                $"Falha ao mover '{session.DisplayName}' e no rollback ({rollbackError ?? transferEx.Message}); host preservado sem desconexão.";
            _statusReporter?.Invoke(criticalMessage);
            return SessionTransferResult.FailedWithoutRollback(criticalMessage);
        }
        finally
        {
            _inFlightSessionIds.Remove(sessionId);
        }
    }

    public IReadOnlyList<SessionTransferResult> ReturnAllSessionsToPrimary(
        ISessionWindowHost secondaryWindow,
        bool injectFailureOnFirst = false)
    {
        ArgumentNullException.ThrowIfNull(secondaryWindow);
        if (secondaryWindow.IsPrimaryWindow)
        {
            return [];
        }

        IReadOnlyList<RdpSession> sessions = _windowManager.GetSessionsInWindow(secondaryWindow, _sessionManager);
        List<SessionTransferResult> results = new(sessions.Count);

        for (int index = 0; index < sessions.Count; index++)
        {
            RdpSession session = sessions[index];
            SessionTransferResult result = Transfer(
                session,
                secondaryWindow,
                _windowManager.PrimaryWindow,
                targetIndex: null,
                activateTargetWindow: false,
                suppressAutoCloseEmptySource: true,
                injectFailureAfterReparent: injectFailureOnFirst && index == 0);
            results.Add(result);
            if (!result.Succeeded)
            {
                break;
            }
        }

        return results;
    }

    private static ISessionWindowHost ResolveActualHostingWindow(
        RdpSession session,
        ISessionWindowHost sourceWindow,
        ISessionWindowHost targetWindow)
    {
        if (session.Container.CurrentTabPage is TabPage currentPage)
        {
            if (!targetWindow.IsDisposed && targetWindow.SessionTabs.TabPages.Contains(currentPage))
            {
                return targetWindow;
            }

            if (!sourceWindow.IsDisposed && sourceWindow.SessionTabs.TabPages.Contains(currentPage))
            {
                return sourceWindow;
            }
        }

        return sourceWindow;
    }

    private static void NormalizeSelectedIndex(TabControl tabs)
    {
        if (tabs.TabCount == 0)
        {
            tabs.SelectedIndex = -1;
        }
        else if (tabs.SelectedIndex < 0 || tabs.SelectedIndex >= tabs.TabCount)
        {
            tabs.SelectedIndex = tabs.TabCount - 1;
        }
    }
}
