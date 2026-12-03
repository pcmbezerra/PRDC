using System.Diagnostics;

namespace PRDC.MultiWindowPoC;

internal enum ReparentStrategy
{
    DirectAddToTargetTab,
    RemoveThenAddToTargetTab
}

internal sealed class SessionTransferCoordinator
{
    public TransferResult Transfer(
        SessionContainer container,
        SessionWindowForm sourceForm,
        SessionWindowForm targetForm,
        ReparentStrategy strategy = ReparentStrategy.DirectAddToTargetTab,
        bool injectFailureAfterReparent = false,
        bool focusTarget = true)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(sourceForm);
        ArgumentNullException.ThrowIfNull(targetForm);

        if (ReferenceEquals(sourceForm, targetForm))
        {
            throw new InvalidOperationException("Origem e destino da transferência devem ser janelas distintas.");
        }

        if (container.IsDisposed)
        {
            throw new ObjectDisposedException(nameof(SessionContainer));
        }

        TabPage sourceTab = sourceForm.FindTabPage(container)
            ?? throw new InvalidOperationException($"Sessão {container.SessionId} não pertence à janela '{sourceForm.WindowId}'.");

        int originalSourceTabIndex = sourceForm.SessionTabs.TabPages.IndexOf(sourceTab);
        HandleIdentitySnapshot before = container.CaptureIdentitySnapshot();
        Stopwatch sw = Stopwatch.StartNew();

        TabPage? targetTab = null;

        sourceForm.SessionTabs.SuspendLayout();
        targetForm.SessionTabs.SuspendLayout();
        try
        {
            if (!targetForm.IsHandleCreated)
            {
                targetForm.CreateControl();
            }

            if (!targetForm.SessionTabs.IsHandleCreated)
            {
                targetForm.SessionTabs.CreateControl();
            }

            targetTab = new TabPage(container.Title)
            {
                Tag = container,
                BackColor = Color.FromArgb(16, 20, 26)
            };

            targetForm.SessionTabs.TabPages.Add(targetTab);
            // Selecionar antes do reparent garante Handle criado na TabPage de destino,
            // evitando trânsito desnecessário pelo Application.ParkingWindow.
            targetForm.SessionTabs.SelectedTab = targetTab;
            if (!targetTab.IsHandleCreated)
            {
                targetTab.CreateControl();
            }

            if (strategy == ReparentStrategy.RemoveThenAddToTargetTab)
            {
                sourceTab.Controls.Remove(container);
                targetTab.Controls.Add(container);
            }
            else
            {
                targetTab.Controls.Add(container);
            }

            container.Dock = DockStyle.Fill;

            if (injectFailureAfterReparent)
            {
                throw new InvalidOperationException("Falha controlada injetada pós-reparenting para validação de rollback.");
            }

            // Só remove e descarta a aba de origem quando está garantidamente vazia.
            if (sourceTab.Controls.Count == 0)
            {
                sourceTab.Tag = null;
                sourceForm.SessionTabs.TabPages.Remove(sourceTab);
                sourceTab.Dispose();
            }
            else
            {
                throw new InvalidOperationException("Invariante violada: aba de origem ainda contém controles após reparenting.");
            }

            container.TransferCount++;
            targetForm.SessionTabs.ResumeLayout(performLayout: true);
            sourceForm.SessionTabs.ResumeLayout(performLayout: true);

            targetTab.PerformLayout();
            container.PerformLayout();
            container.NotifyReparented(targetForm);

            if (focusTarget && targetForm.Visible)
            {
                targetForm.SessionTabs.SelectedTab = targetTab;
                container.FocusSessionHost();
            }

            sw.Stop();
            HandleIdentitySnapshot after = container.CaptureIdentitySnapshot();

            bool containerPreserved = before.ContainerHandle != 0
                && before.ContainerHandle == after.ContainerHandle
                && after.ContainerHandleDestroyedCount == before.ContainerHandleDestroyedCount;

            bool nativePreserved = before.NativeHostHandle != 0
                && before.NativeHostHandle == after.NativeHostHandle
                && after.NativeHostHandleDestroyedCount == before.NativeHostHandleDestroyedCount;

            bool childrenPreserved = CompareChildHandles(before.NativeChildWindows, after.NativeChildWindows);
            bool browserPreserved = before.WebView2BrowserProcessId == after.WebView2BrowserProcessId;
            bool sinkPreserved = before.RdpCreateSinkCount == after.RdpCreateSinkCount
                && before.RdpDetachSinkCount == after.RdpDetachSinkCount;

            return new TransferResult(
                Succeeded: true,
                RolledBack: false,
                SourceWindowId: sourceForm.WindowId,
                TargetWindowId: targetForm.WindowId,
                ElapsedMilliseconds: Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                Before: before,
                After: after,
                ContainerHandlePreserved: containerPreserved,
                NativeHostHandlePreserved: nativePreserved,
                NativeChildHandlesPreserved: childrenPreserved,
                BrowserProcessPreserved: browserPreserved,
                SinkPreserved: sinkPreserved,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            // Rollback atômico: restaura o SessionContainer na aba/janela original sem descartá-lo.
            bool rolledBack = false;
            try
            {
                if (!sourceTab.IsDisposed)
                {
                    if (!sourceForm.SessionTabs.TabPages.Contains(sourceTab))
                    {
                        int insertIndex = Math.Clamp(originalSourceTabIndex, 0, sourceForm.SessionTabs.TabPages.Count);
                        sourceForm.SessionTabs.TabPages.Insert(insertIndex, sourceTab);
                    }

                    sourceForm.SessionTabs.SelectedTab = sourceTab;
                    if (!sourceTab.IsHandleCreated)
                    {
                        sourceTab.CreateControl();
                    }

                    if (!ReferenceEquals(container.Parent, sourceTab))
                    {
                        sourceTab.Controls.Add(container);
                    }

                    container.Dock = DockStyle.Fill;
                    sourceTab.Tag = container;
                }

                if (targetTab is not null && !targetTab.IsDisposed)
                {
                    if (targetTab.Controls.Count == 0)
                    {
                        targetTab.Tag = null;
                        targetForm.SessionTabs.TabPages.Remove(targetTab);
                        targetTab.Dispose();
                    }
                }

                container.NotifyReparented(sourceForm);
                rolledBack = ReferenceEquals(container.Parent, sourceTab)
                    && sourceForm.SessionTabs.TabPages.Contains(sourceTab)
                    && !container.IsDisposed;
            }
            catch
            {
                rolledBack = false;
            }
            finally
            {
                targetForm.SessionTabs.ResumeLayout(performLayout: true);
                sourceForm.SessionTabs.ResumeLayout(performLayout: true);
            }

            sw.Stop();
            HandleIdentitySnapshot after = container.CaptureIdentitySnapshot();

            return new TransferResult(
                Succeeded: false,
                RolledBack: rolledBack,
                SourceWindowId: sourceForm.WindowId,
                TargetWindowId: targetForm.WindowId,
                ElapsedMilliseconds: Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                Before: before,
                After: after,
                ContainerHandlePreserved: before.ContainerHandle == after.ContainerHandle
                    && after.ContainerHandleDestroyedCount == before.ContainerHandleDestroyedCount,
                NativeHostHandlePreserved: before.NativeHostHandle == after.NativeHostHandle
                    && after.NativeHostHandleDestroyedCount == before.NativeHostHandleDestroyedCount,
                NativeChildHandlesPreserved: CompareChildHandles(before.NativeChildWindows, after.NativeChildWindows),
                BrowserProcessPreserved: before.WebView2BrowserProcessId == after.WebView2BrowserProcessId,
                SinkPreserved: before.RdpCreateSinkCount == after.RdpCreateSinkCount
                    && before.RdpDetachSinkCount == after.RdpDetachSinkCount,
                ErrorMessage: ex.Message);
        }
    }

    public IReadOnlyList<TransferResult> ReturnAllSessions(
        SessionWindowForm secondaryForm,
        SessionWindowForm primaryForm)
    {
        List<SessionContainer> sessions = [.. secondaryForm.GetHostedSessions()];
        List<TransferResult> results = new(sessions.Count);

        foreach (SessionContainer container in sessions)
        {
            TransferResult result = Transfer(container, secondaryForm, primaryForm, focusTarget: false);
            results.Add(result);
        }

        return results;
    }

    private static bool CompareChildHandles(
        IReadOnlyList<ChildWindowSnapshot> before,
        IReadOnlyList<ChildWindowSnapshot> after)
    {
        if (before.Count != after.Count)
        {
            return false;
        }

        HashSet<long> beforeSet = before.Select(x => x.Handle).ToHashSet();
        HashSet<long> afterSet = after.Select(x => x.Handle).ToHashSet();
        return beforeSet.SetEquals(afterSet);
    }
}
