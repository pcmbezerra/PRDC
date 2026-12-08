using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Integration;

[TestClass]
[TestCategory("WinForms")]
public sealed class MultiWindowIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(25_000, CooperativeCancellation = true)]
    public async Task DetachMoveAndReturn_RdpAndGuacamole_PreservesIdentityHandlesExclusivityAndAutoClosesEmptyWindows()
    {
        int baselineThemeSubscribers = WinFormsTestHelper.GetThemeChangedSubscriberCount();

        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource rdgFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "multi-win.rdg", doc =>
        {
            RdgNode db = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(db, "RDP-MW-01", "192.0.2.101");
        });

        Guid portalAId = Guid.NewGuid();
        Guid portalBId = Guid.NewGuid();
        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            portalAId,
            "Portal-MW-A",
            "https://mw-a.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("a1", "GUAC-MW-A1", "203.0.113.101"));
        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            portalBId,
            "Portal-MW-B",
            "https://mw-b.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("b1", "GUAC-MW-B1", "203.0.113.102"));

        using (MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env))
        {
            IConnectionSource? rdgSource = form.OpenDocument(rdgFile.Document.FilePath!);
            Assert.IsNotNull(rdgSource);
            form.RegisterOrReplaceGuacamoleSource(portalA);
            form.RegisterOrReplaceGuacamoleSource(portalB);

            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();

            RdpSession rdpSession = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(rdgSource.Document, "RDP-MW-01"))!);
            RdpSession guacA = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "GUAC-MW-A1"))!);
            RdpSession guacB = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portalB.Document, "GUAC-MW-B1"))!);

            EnsureHandlesCreated(form, rdpSession, guacA, guacB);

            IntPtr rdpContainerHwnd = rdpSession.Container.Handle;
            IntPtr rdpHostHwnd = rdpSession.RdpHost!.Handle;
            Guid rdpSessionId = rdpSession.Context!.SessionId;

            IntPtr guacAContainerHwnd = guacA.Container.Handle;
            IntPtr guacAHostHwnd = guacA.GuacamoleHost!.Handle;
            IntPtr guacAWebViewHwnd = guacA.GuacamoleHost.InnerWebView.Handle;
            Guid guacASessionId = guacA.Context!.SessionId;

            IntPtr guacBContainerHwnd = guacB.Container.Handle;
            IntPtr guacBHostHwnd = guacB.GuacamoleHost!.Handle;
            Guid guacBSessionId = guacB.Context!.SessionId;

            // 1) Destaca RDP para Secondary1 e GuacA para Secondary2.
            SessionWindowForm? sec1 = form.DetachSessionToNewWindow(rdpSession);
            SessionWindowForm? sec2 = form.DetachSessionToNewWindow(guacA);
            Assert.IsNotNull(sec1);
            Assert.IsNotNull(sec2);
            Assert.HasCount(2, form.WindowManager.SecondaryWindows);

            // Associação exclusiva 1:1.
            Assert.AreSame(sec1, form.WindowManager.GetWindowForSession(rdpSession));
            Assert.AreSame(sec2, form.WindowManager.GetWindowForSession(guacA));
            Assert.AreSame(form, form.WindowManager.GetWindowForSession(guacB));
            Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
            Assert.AreEqual(1, sec1.SessionTabs.TabPages.Count);
            Assert.AreEqual(1, sec2.SessionTabs.TabPages.Count);
            Assert.AreEqual(3, form.SessionManager.Count);

            // Menu de contexto na janela secundária inclui "Retornar para janela principal" e "Mover para janela".
            ContextMenuStrip sec1Menu = sec1.TabStripController.BuildContextMenuForTest(rdpSession);
            Assert.IsTrue(sec1Menu.Items.OfType<ToolStripMenuItem>().Any(i => i.Text!.Contains("Retornar", StringComparison.Ordinal)));
            ToolStripMenuItem? moveMenu = sec1Menu.Items.OfType<ToolStripMenuItem>()
                .FirstOrDefault(i => i.Text!.Contains("Mover para janela", StringComparison.Ordinal));
            Assert.IsNotNull(moveMenu);
            Assert.IsTrue(moveMenu.Enabled);
            Assert.AreEqual(2, moveMenu.DropDownItems.Count); // Primária + Secondary2

            // 2) Move GuacA de Secondary2 -> Secondary1: Secondary2 deve fechar automaticamente por ficar vazia.
            SessionTransferResult moveA = form.MoveSessionToWindow(guacA, sec1);
            Application.DoEvents();
            Assert.IsTrue(moveA.Succeeded);
            Assert.IsTrue(sec2.IsDisposed);
            Assert.HasCount(1, form.WindowManager.SecondaryWindows);
            Assert.AreEqual(2, sec1.SessionTabs.TabPages.Count);
            Assert.AreSame(sec1, form.WindowManager.GetWindowForSession(guacA));

            // 3) Move GuacB da Primária -> Secondary1 (todas as 3 sessões na secundária; primária exibe placeholder).
            SessionTransferResult moveB = form.MoveSessionToWindow(guacB, sec1);
            Application.DoEvents();
            Assert.IsTrue(moveB.Succeeded);
            Assert.AreEqual(0, form.SessionTabs.TabPages.Count);
            Assert.AreEqual(3, sec1.SessionTabs.TabPages.Count);

            // 4) Retorna todas para a Primária: última transferência deve fechar Secondary1 automaticamente.
            Assert.IsTrue(form.ReturnSessionToPrimaryWindow(rdpSession).Succeeded);
            Assert.IsTrue(form.ReturnSessionToPrimaryWindow(guacA).Succeeded);
            Assert.IsFalse(sec1.IsDisposed);
            Assert.IsTrue(form.ReturnSessionToPrimaryWindow(guacB).Succeeded);
            Application.DoEvents();

            Assert.IsTrue(sec1.IsDisposed);
            Assert.IsEmpty(form.WindowManager.SecondaryWindows);
            Assert.AreEqual(3, form.SessionTabs.TabPages.Count);
            Assert.AreEqual(3, form.SessionManager.Count);

            // Invariantes: identidade, PortalId isolado e handles nativos preservados integralmente.
            Assert.AreEqual(rdpSessionId, rdpSession.Context.SessionId);
            Assert.AreEqual(rdpContainerHwnd, rdpSession.Container.Handle);
            Assert.AreEqual(rdpHostHwnd, rdpSession.RdpHost.Handle);

            Assert.AreEqual(guacASessionId, guacA.Context.SessionId);
            Assert.AreEqual(portalAId, guacA.GuacamoleHost.PortalId);
            Assert.AreEqual(guacAContainerHwnd, guacA.Container.Handle);
            Assert.AreEqual(guacAHostHwnd, guacA.GuacamoleHost.Handle);
            Assert.AreEqual(guacAWebViewHwnd, guacA.GuacamoleHost.InnerWebView.Handle);

            Assert.AreEqual(guacBSessionId, guacB.Context.SessionId);
            Assert.AreEqual(portalBId, guacB.GuacamoleHost.PortalId);
            Assert.AreEqual(guacBContainerHwnd, guacB.Container.Handle);
            Assert.AreEqual(guacBHostHwnd, guacB.GuacamoleHost.Handle);

            form.Close();
            Application.DoEvents();
        }

        Assert.AreEqual(baselineThemeSubscribers, WinFormsTestHelper.GetThemeChangedSubscriberCount());
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task ReorderingInsideSecondaryWindow_PreservesHandlesIdentityAndActiveSource()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-SecReorder-A",
            "https://sec-a.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("a1", "SEC-A1", "203.0.113.11"),
            ("a2", "SEC-A2", "203.0.113.12"));
        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-SecReorder-B",
            "https://sec-b.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("b1", "SEC-B1", "203.0.113.13"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portalA);
        form.RegisterOrReplaceGuacamoleSource(portalB);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "SEC-A1"))!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalB.Document, "SEC-B1"))!);
        RdpSession s3 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "SEC-A2"))!);

        EnsureHandlesCreated(form, s1, s2, s3);

        SessionWindowForm? secondary = form.DetachSessionToNewWindow(s1);
        Assert.IsNotNull(secondary);
        Assert.IsTrue(form.MoveSessionToWindow(s2, secondary).Succeeded);
        Assert.IsTrue(form.MoveSessionToWindow(s3, secondary).Succeeded);

        IntPtr h1 = s1.Container.Handle;
        IntPtr h2 = s2.Container.Handle;
        IntPtr h3 = s3.Container.Handle;

        // Reordena dentro da janela secundária: [s1, s2, s3] -> mover s1 para 2 => [s2, s3, s1]
        Assert.IsTrue(form.TransferCoordinator.Reorder(s1, 2).Succeeded);
        CollectionAssert.AreEqual(
            new[] { s2, s3, s1 },
            secondary.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());
        Assert.AreSame(portalA, form.ActiveSource);

        // Reordena via TabStripController da secundária: mover s2 (0) para 1 => [s3, s2, s1]
        secondary.TabStripController.BeginDrag(s2, 0, new Point(10, 10));
        secondary.TabStripController.UpdateDrag(new Point(80, 10), explicitLocalTargetIndex: 1);
        Assert.IsTrue(secondary.TabStripController.CompleteDrag(new Point(80, 10), explicitLocalTargetIndex: 1));
        CollectionAssert.AreEqual(
            new[] { s3, s2, s1 },
            secondary.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());
        Assert.AreSame(portalB, form.ActiveSource);

        Assert.AreEqual(h1, s1.Container.Handle);
        Assert.AreEqual(h2, s2.Container.Handle);
        Assert.AreEqual(h3, s3.Container.Handle);
        Assert.AreEqual(3, form.SessionManager.Count);

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task TransferBlocking_InConnectingOrClosingState_PreventsUnsafeCrossWindowMove()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Block",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("k1", "BLK-01", "203.0.113.21"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);

        RdpSession session = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "BLK-01"))!);

        // Estado Connecting bloqueia destaque/transferência entre janelas sem criar janela secundária órfã.
        SetGuacamoleStateForTest(session.GuacamoleHost!, RdpConnectionState.Connecting);
        SessionWindowForm? blockedDetach = form.DetachSessionToNewWindow(session, showWindow: false);
        Assert.IsNull(blockedDetach);
        Assert.IsEmpty(form.WindowManager.SecondaryWindows);
        Assert.AreSame(form, form.WindowManager.GetWindowForSession(session));

        // Estado IsClosing bloqueia transferência e reordenação.
        SetGuacamoleStateForTest(session.GuacamoleHost!, RdpConnectionState.LoggedIn);
        session.IsClosing = true;
        SessionWindowForm? blockedClosing = form.DetachSessionToNewWindow(session, showWindow: false);
        Assert.IsNull(blockedClosing);
        Assert.IsEmpty(form.WindowManager.SecondaryWindows);

        // Após liberar estado, destaque funciona normalmente.
        session.IsClosing = false;
        SessionWindowForm? allowed = form.DetachSessionToNewWindow(session, showWindow: false);
        Assert.IsNotNull(allowed);
        Assert.AreSame(allowed, form.WindowManager.GetWindowForSession(session));
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task CrossWindowRollback_AndRollbackFailure_PreservesHostWithoutDisposingOrDisconnecting()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-CrossRollback",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("r1", "CRB-01", "203.0.113.31"),
            ("r2", "CRB-02", "203.0.113.32"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "CRB-01"))!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "CRB-02"))!);
        EnsureHandlesCreated(form, s1, s2);

        SessionWindowForm? secondary = form.DetachSessionToNewWindow(s2);
        Assert.IsNotNull(secondary);

        IntPtr s1ContainerHwnd = s1.Container.Handle;
        IntPtr s1HostHwnd = s1.GuacamoleHost!.Handle;
        TabPage s1OriginalPage = s1.Page;

        // Cenário 1: falha pós-reparenting com rollback bem-sucedido.
        SessionTransferResult rollbackResult = form.TransferCoordinator.Transfer(
            s1,
            secondary,
            injectFailureAfterReparent: true);

        Assert.IsFalse(rollbackResult.Succeeded);
        Assert.IsTrue(rollbackResult.RolledBack);
        Assert.IsFalse(rollbackResult.RollbackFailed);
        Assert.AreSame(form, form.WindowManager.GetWindowForSession(s1));
        Assert.AreSame(s1OriginalPage, s1.Page);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
        Assert.AreEqual(1, secondary.SessionTabs.TabPages.Count);
        Assert.IsFalse(s1.IsDisposed);
        Assert.IsFalse(s1.Container.IsHostDisposed);
        Assert.AreEqual(s1ContainerHwnd, s1.Container.Handle);
        Assert.AreEqual(s1HostHwnd, s1.GuacamoleHost.Handle);

        // Cenário 2: falha na transferência E falha no rollback deve preservar o host vivo sem descarte nem reconexão silenciosa.
        SetGuacamoleStateForTest(s1.GuacamoleHost, RdpConnectionState.LoggedIn);
        SessionTransferResult failedRollback = form.TransferCoordinator.Transfer(
            s1,
            secondary,
            injectFailureAfterReparent: true,
            injectRollbackFailure: true);

        Assert.IsFalse(failedRollback.Succeeded);
        Assert.IsFalse(failedRollback.RolledBack);
        Assert.IsTrue(failedRollback.RollbackFailed);
        Assert.IsNotNull(failedRollback.ErrorMessage);
        Assert.IsFalse(s1.IsDisposed);
        Assert.IsFalse(s1.Container.IsHostDisposed);
        Assert.IsFalse(s1.GuacamoleHost.IsDisposed);
        Assert.AreEqual(RdpConnectionState.LoggedIn, s1.ConnectionState);
        Assert.AreEqual(s1ContainerHwnd, s1.Container.Handle);
        Assert.AreEqual(s1HostHwnd, s1.GuacamoleHost.Handle);
        Assert.IsTrue(form.SessionManager.Contains(s1));
        Assert.IsNotNull(form.WindowManager.GetWindowForSession(s1));

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task SecondaryWindowClose_ReturnsAllSessionsToPrimary_AndCancelsCloseWhenTransferFails()
    {
        int baselineThemeSubscribers = WinFormsTestHelper.GetThemeChangedSubscriberCount();

        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-SafeClose",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("c1", "CLS-01", "203.0.113.41"),
            ("c2", "CLS-02", "203.0.113.42"));

        using (MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env))
        {
            form.RegisterOrReplaceGuacamoleSource(portal);
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();

            RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "CLS-01"))!);
            RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "CLS-02"))!);
            EnsureHandlesCreated(form, s1, s2);

            IntPtr h1 = s1.Container.Handle;
            IntPtr h2 = s2.Container.Handle;

            SessionWindowForm? secondary = form.DetachSessionToNewWindow(s1);
            Assert.IsNotNull(secondary);
            Assert.IsTrue(form.MoveSessionToWindow(s2, secondary).Succeeded);

            // 1) Se uma transferência necessária falhar no fechamento, o fechamento é cancelado.
            secondary.InjectReturnFailureOnCloseForTest = true;
            secondary.Close();
            Application.DoEvents();
            Assert.IsFalse(secondary.IsDisposed);
            Assert.AreEqual(2, secondary.SessionTabs.TabPages.Count);
            Assert.AreEqual(0, form.SessionTabs.TabPages.Count);

            // 2) Fechamento normal devolve todas as sessões intactas à janela principal e descarta a secundária.
            secondary.InjectReturnFailureOnCloseForTest = false;
            secondary.Close();
            Application.DoEvents();

            Assert.IsTrue(secondary.IsDisposed);
            Assert.IsEmpty(form.WindowManager.SecondaryWindows);
            Assert.AreEqual(2, form.SessionTabs.TabPages.Count);
            Assert.AreSame(form, form.WindowManager.GetWindowForSession(s1));
            Assert.AreSame(form, form.WindowManager.GetWindowForSession(s2));
            Assert.IsFalse(s1.IsDisposed);
            Assert.IsFalse(s2.IsDisposed);
            Assert.AreEqual(h1, s1.Container.Handle);
            Assert.AreEqual(h2, s2.Container.Handle);

            form.Close();
            Application.DoEvents();
        }

        Assert.AreEqual(baselineThemeSubscribers, WinFormsTestHelper.GetThemeChangedSubscriberCount());
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task CloseSessionsForSource_AcrossMultipleWindows_ClosesOnlyTargetSourceAndCleansEmptyWindows()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-SrcClose-A",
            "https://src-a.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("a1", "SRC-A1", "203.0.113.51"),
            ("a2", "SRC-A2", "203.0.113.52"));
        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-SrcClose-B",
            "https://src-b.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("b1", "SRC-B1", "203.0.113.53"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portalA);
        form.RegisterOrReplaceGuacamoleSource(portalB);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession a1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "SRC-A1"))!);
        RdpSession a2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "SRC-A2"))!);
        RdpSession b1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalB.Document, "SRC-B1"))!);

        // a1 fica na Primária; a2 vai para secOnlyA; b1 vai para secWithB.
        SessionWindowForm? secOnlyA = form.DetachSessionToNewWindow(a2);
        SessionWindowForm? secWithB = form.DetachSessionToNewWindow(b1);
        Assert.IsNotNull(secOnlyA);
        Assert.IsNotNull(secWithB);

        // Fecha seletivamente todas as sessões do Portal-A independentemente da janela.
        form.CloseSessionsForSource(portalA.Id);
        Application.DoEvents();

        Assert.IsTrue(a1.IsDisposed);
        Assert.IsTrue(a2.IsDisposed);
        Assert.IsTrue(secOnlyA.IsDisposed);
        Assert.IsFalse(b1.IsDisposed);
        Assert.IsFalse(secWithB.IsDisposed);
        Assert.AreEqual(1, form.SessionManager.Count);
        Assert.AreEqual(0, form.SessionTabs.TabPages.Count);
        Assert.AreEqual(1, secWithB.SessionTabs.TabPages.Count);
        Assert.AreSame(secWithB, form.WindowManager.GetWindowForSession(b1));

        // Fechar individualmente a última sessão da secWithB deve fechá-la automaticamente.
        form.CloseSession(b1);
        Application.DoEvents();
        Assert.IsTrue(b1.IsDisposed);
        Assert.IsTrue(secWithB.IsDisposed);
        Assert.AreEqual(0, form.SessionManager.Count);
        Assert.IsEmpty(form.WindowManager.SecondaryWindows);

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task QuickOpenAndFavorites_ForSessionInSecondaryWindow_ActivatesExistingWindowWithoutDuplicating()
    {
        using IsolatedTestEnvironment env = new();
        Guid portalId = Guid.NewGuid();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            portalId,
            "Portal-Activate",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("act1", "ACT-SRV-01", "203.0.113.61"),
            ("act2", "ACT-SRV-02", "203.0.113.62"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        XElement srv1Elem = SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "ACT-SRV-01");
        TreeNode? treeNode = WinFormsTestHelper.FindTreeNodeForServer(form.ConnectionTree.Nodes, srv1Elem);
        Assert.IsNotNull(treeNode);
        form.ConnectionTree.SelectedNode = treeNode;
        form.ToggleFavoriteForSelectedNode();
        FavoriteEntry fav = form.FavoriteManager.Favorites.Single();

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(srv1Elem)!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "ACT-SRV-02"))!);

        SessionWindowForm? secondary = form.DetachSessionToNewWindow(s1);
        Assert.IsNotNull(secondary);
        Assert.IsTrue(form.MoveSessionToWindow(s2, secondary).Succeeded);
        secondary.SelectSessionTab(s2.Page);
        Assert.AreSame(s2.Page, secondary.GetSelectedSessionTab());

        // Quick Open para ACT-SRV-01 deve reutilizar a sessão na janela secundária e selecionar sua aba sem duplicar.
        GlobalSearchEntry entry = form.SearchCatalog.Search("ACT-SRV-01").Single().Entry;
        RdpSession? fromQuickOpen = await form.ExecuteQuickOpenConnectAsync(entry, startHostConnection: false, showPromptOnError: false);
        Assert.AreSame(s1, fromQuickOpen);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s1));
        Assert.AreSame(s1.Page, secondary.GetSelectedSessionTab());
        Assert.AreEqual(0, form.SessionTabs.TabPages.Count);
        Assert.AreEqual(2, form.SessionManager.Count);

        // Favorito para ACT-SRV-01 também reutiliza e ativa a sessão na secundária sem duplicar.
        secondary.SelectSessionTab(s2.Page);
        RdpSession? fromFav = await form.ConnectFavoriteAsync(fav, startHostConnection: false, showPromptOnError: false);
        Assert.AreSame(s1, fromFav);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s1));
        Assert.AreSame(s1.Page, secondary.GetSelectedSessionTab());
        Assert.AreEqual(2, form.SessionManager.Count);

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task WebView2OwnerFormRebind_TracksCurrentFormAndReleasesMoveHandlersOnTransferAndDispose()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Rebind",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("rb1", "WV2-REBIND-01", "203.0.113.71"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession session = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "WV2-REBIND-01"))!);
        GuacamoleSessionHost host = session.GuacamoleHost!;
        EnsureHandlesCreated(form, session);

        FieldInfo? trackedFormField = typeof(GuacamoleSessionHost).GetField(
            "_trackedOwnerForm",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(trackedFormField);

        Assert.AreSame(form, trackedFormField.GetValue(host));

        SessionWindowForm? secondary = form.DetachSessionToNewWindow(session);
        Assert.IsNotNull(secondary);
        Assert.AreSame(secondary, trackedFormField.GetValue(host));
        Assert.AreSame(secondary, host.FindForm());

        // Mover a janela secundária não deve lançar exceção e o vínculo permanece na secundária.
        secondary.Location = new Point(secondary.Location.X + 40, secondary.Location.Y + 20);
        Application.DoEvents();
        Assert.AreSame(secondary, trackedFormField.GetValue(host));

        // Retornar à janela principal faz rebind limpo de volta ao MainForm.
        Assert.IsTrue(form.ReturnSessionToPrimaryWindow(session).Succeeded);
        Application.DoEvents();
        Assert.AreSame(form, trackedFormField.GetValue(host));
        Assert.AreSame(form, host.FindForm());

        // Fechar sessão desinscreve completamente _trackedOwnerForm (zero vazamento de evento no Form).
        form.CloseSession(session);
        Assert.IsNull(trackedFormField.GetValue(host));
        Assert.IsTrue(host.IsDisposed);

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task CrossWindowDragAndDrop_MoveBetweenWindowsTearOffAndCancel_WorksDeterministically()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-CrossDrag",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("cd1", "CDRAG-01", "203.0.113.81"),
            ("cd2", "CDRAG-02", "203.0.113.82"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Location = new Point(40, 40);
        form.Size = new Size(920, 620);
        form.Show();
        Application.DoEvents();

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "CDRAG-01"))!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "CDRAG-02"))!);

        // 1) Tear-off simulando soltura fora das janelas em coordenada válida do monitor primário.
        Screen primaryScreen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        Point outsidePoint = new(primaryScreen.WorkingArea.Right - 60, primaryScreen.WorkingArea.Bottom - 60);
        bool detached = form.TabStripController.CompleteDragAtScreenPoint(
            s1,
            sourceIndex: 0,
            screenPoint: outsidePoint,
            cachedHoverWindow: null,
            cachedTargetIndex: -1,
            explicitDetachOutside: true);
        Application.DoEvents();

        Assert.IsTrue(detached);
        Assert.HasCount(1, form.WindowManager.SecondaryWindows);
        SessionWindowForm secondary = form.WindowManager.SecondaryWindows[0];
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s1));

        // 2) Arraste de s2 da Primária para a janela secundária existente.
        bool movedToSec = form.TabStripController.CompleteDragAtScreenPoint(
            s2,
            sourceIndex: 0,
            screenPoint: secondary.Location,
            cachedHoverWindow: secondary,
            cachedTargetIndex: 1,
            explicitDetachOutside: false);
        Application.DoEvents();

        Assert.IsTrue(movedToSec);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s2));
        Assert.AreEqual(2, secondary.SessionTabs.TabPages.Count);

        // 3) Cancelamento via Esc/CancelDrag preserva estado sem mover abas.
        secondary.TabStripController.BeginDrag(s2, 1, new Point(10, 10));
        secondary.TabStripController.UpdateDrag(new Point(80, 10), explicitLocalTargetIndex: 0);
        Assert.IsTrue(secondary.TabStripController.IsDragging);
        secondary.TabStripController.CancelDrag();
        Assert.IsFalse(secondary.TabStripController.IsDragging);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s2));

        // 4) Soltura em destino já descartado é tratada com segurança sem exceção.
        SessionWindowForm tempDisposed = form.WindowManager.CreateSecondaryWindow(showWindow: false);
        tempDisposed.CloseAsEmpty();
        bool droppedOnClosed = secondary.TabStripController.CompleteDragAtScreenPoint(
            s2,
            sourceIndex: 1,
            screenPoint: new Point(10, 10),
            cachedHoverWindow: tempDisposed,
            cachedTargetIndex: 0,
            explicitDetachOutside: false);
        Assert.IsFalse(droppedOnClosed);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s2));

        // 5) Aba única em janela secundária solta no vazio não cria nova janela redundante.
        Assert.IsTrue(form.ReturnSessionToPrimaryWindow(s1).Succeeded);
        Assert.AreEqual(1, secondary.SessionTabs.TabPages.Count);
        bool singleTabDetach = secondary.TabStripController.CompleteDragAtScreenPoint(
            s2,
            sourceIndex: 0,
            screenPoint: outsidePoint,
            cachedHoverWindow: null,
            cachedTargetIndex: -1,
            explicitDetachOutside: null);
        Assert.IsFalse(singleTabDetach);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(s2));

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task GlobalShutdown_WithMultipleSecondaryWindows_DisposesEverythingCleanlyWithoutLeaks()
    {
        int baselineThemeSubscribers = WinFormsTestHelper.GetThemeChangedSubscriberCount();

        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-GlobalClose",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("g1", "GLB-01", "203.0.113.91"),
            ("g2", "GLB-02", "203.0.113.92"),
            ("g3", "GLB-03", "203.0.113.93"));

        SessionWindowForm? sec1;
        SessionWindowForm? sec2;
        RdpSession s1;
        RdpSession s2;
        RdpSession s3;

        MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        try
        {
            form.RegisterOrReplaceGuacamoleSource(portal);
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();

            s1 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GLB-01"))!);
            s2 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GLB-02"))!);
            s3 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GLB-03"))!);

            sec1 = form.DetachSessionToNewWindow(s1);
            sec2 = form.DetachSessionToNewWindow(s2);
            Assert.IsNotNull(sec1);
            Assert.IsNotNull(sec2);
            Assert.HasCount(2, form.WindowManager.SecondaryWindows);

            form.Close();
            Application.DoEvents();
        }
        finally
        {
            form.Dispose();
        }

        Assert.IsTrue(form.IsDisposed);
        Assert.IsTrue(sec1.IsDisposed);
        Assert.IsTrue(sec2.IsDisposed);
        Assert.IsTrue(s1.IsDisposed);
        Assert.IsTrue(s2.IsDisposed);
        Assert.IsTrue(s3.IsDisposed);
        Assert.AreEqual(0, form.SessionManager.Count);
        Assert.AreEqual(0, form.WindowManager.TrackedSessionCount);
        Assert.AreEqual(baselineThemeSubscribers, WinFormsTestHelper.GetThemeChangedSubscriberCount());
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task MultiWindowStress_100CrossWindowTransfers_PreservesHandlesAndControlsResourceGrowth()
    {
        int baselineThemeSubscribers = WinFormsTestHelper.GetThemeChangedSubscriberCount();

        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource rdgFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "stress.rdg", doc =>
        {
            RdgNode db = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(db, "RDP-STRESS", "192.0.2.201");
        });

        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-MWStress",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("st1", "GUAC-STRESS", "203.0.113.201"),
            ("st2", "GUAC-ANCHOR", "203.0.113.202"));

        using (MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env))
        {
            IConnectionSource? rdgSource = form.OpenDocument(rdgFile.Document.FilePath!);
            Assert.IsNotNull(rdgSource);
            form.RegisterOrReplaceGuacamoleSource(portal);
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();

            RdpSession rdp = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(rdgSource.Document, "RDP-STRESS"))!);
            RdpSession guac = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GUAC-STRESS"))!);
            RdpSession anchor = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GUAC-ANCHOR"))!);

            EnsureHandlesCreated(form, rdp, guac, anchor);

            SessionWindowForm? secondary = form.DetachSessionToNewWindow(anchor);
            Assert.IsNotNull(secondary);

            IntPtr rdpContainerHwnd = rdp.Container.Handle;
            IntPtr rdpHostHwnd = rdp.RdpHost!.Handle;
            IntPtr guacContainerHwnd = guac.Container.Handle;
            IntPtr guacHostHwnd = guac.GuacamoleHost!.Handle;
            IntPtr guacWebViewHwnd = guac.GuacamoleHost.InnerWebView.Handle;

            Application.DoEvents();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Application.DoEvents();

            using Process proc = Process.GetCurrentProcess();
            uint gdiBefore = GetGuiResources(proc.Handle, 0);
            uint userBefore = GetGuiResources(proc.Handle, 1);

            ISessionWindowHost rdpTarget = secondary;
            ISessionWindowHost guacTarget = secondary;

            // 50 transferências cross-window RDP + 50 transferências cross-window Guacamole = 100 transferências.
            for (int i = 0; i < 50; i++)
            {
                SessionTransferResult r1 = form.TransferCoordinator.Transfer(rdp, rdpTarget, activateTargetWindow: false);
                Assert.IsTrue(r1.Succeeded, $"RDP transfer #{i + 1} failed: {r1.ErrorMessage}");
                Assert.AreEqual(rdpContainerHwnd, rdp.Container.Handle);
                Assert.AreEqual(rdpHostHwnd, rdp.RdpHost.Handle);
                rdpTarget = ReferenceEquals(rdpTarget, secondary) ? form : secondary;

                SessionTransferResult r2 = form.TransferCoordinator.Transfer(guac, guacTarget, activateTargetWindow: false);
                Assert.IsTrue(r2.Succeeded, $"Guac transfer #{i + 1} failed: {r2.ErrorMessage}");
                Assert.AreEqual(guacContainerHwnd, guac.Container.Handle);
                Assert.AreEqual(guacHostHwnd, guac.GuacamoleHost.Handle);
                Assert.AreEqual(guacWebViewHwnd, guac.GuacamoleHost.InnerWebView.Handle);
                guacTarget = ReferenceEquals(guacTarget, secondary) ? form : secondary;

                if (i % 10 == 0)
                {
                    Application.DoEvents();
                }
            }

            Application.DoEvents();
            uint gdiAfter = GetGuiResources(proc.Handle, 0);
            uint userAfter = GetGuiResources(proc.Handle, 1);

            Assert.AreEqual(3, form.SessionManager.Count);
            Assert.AreEqual(3, form.WindowManager.TrackedSessionCount);
            Assert.IsLessThan(40, Math.Abs((int)gdiAfter - (int)gdiBefore), $"Crescimento inesperado de GDI objects: {gdiBefore} -> {gdiAfter}");
            Assert.IsLessThan(40, Math.Abs((int)userAfter - (int)userBefore), $"Crescimento inesperado de USER objects: {userBefore} -> {userAfter}");

            form.Close();
            Application.DoEvents();
        }

        Assert.AreEqual(baselineThemeSubscribers, WinFormsTestHelper.GetThemeChangedSubscriberCount());
    }

    private static void EnsureHandlesCreated(MainForm form, params RdpSession[] sessions)
    {
        foreach (RdpSession session in sessions)
        {
            form.SessionTabs.SelectedTab = session.Page;
            if (!session.Page.IsHandleCreated)
            {
                session.Page.CreateControl();
            }

            if (!session.Container.IsHandleCreated)
            {
                session.Container.CreateControl();
            }

            if (!session.Container.HostControl.IsHandleCreated)
            {
                session.Container.HostControl.CreateControl();
            }

            if (session.GuacamoleHost is not null && !session.GuacamoleHost.InnerWebView.IsHandleCreated)
            {
                session.GuacamoleHost.InnerWebView.CreateControl();
            }
        }

        Application.DoEvents();
    }

    private static void SetGuacamoleStateForTest(GuacamoleSessionHost host, RdpConnectionState state)
    {
        PropertyInfo? prop = typeof(GuacamoleSessionHost).GetProperty(
            nameof(GuacamoleSessionHost.ConnectionState),
            BindingFlags.Instance | BindingFlags.Public);
        Assert.IsNotNull(prop);
        prop.SetValue(host, state);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
}
