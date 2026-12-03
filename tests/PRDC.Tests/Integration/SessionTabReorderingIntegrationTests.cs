using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Integration;

[TestClass]
[TestCategory("WinForms")]
public sealed class SessionTabReorderingIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task ReorderSessionTab_LeftAndRight_PreservesIdentityNativeHandlesActiveSourceAndNoDuplicates()
    {
        int baselineThemeSubscribers = WinFormsTestHelper.GetThemeChangedSubscriberCount();

        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource rdgFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "infra.rdg", doc =>
        {
            RdgNode db = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(db, "RDP-01", "192.0.2.10");
            doc.AddServer(db, "RDP-02", "192.0.2.11");
        });

        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-A",
            "https://portal-a.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("a1", "GUAC-A-01", "203.0.113.10"));

        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-B",
            "https://portal-b.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("b1", "GUAC-B-01", "203.0.113.20"));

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

            RdpSession s0 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(rdgSource.Document, "RDP-01"))!);
            RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "GUAC-A-01"))!);
            RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(rdgSource.Document, "RDP-02"))!);
            RdpSession s3 = form.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portalB.Document, "GUAC-B-01"))!);

            // Garante handles reais criados para validar preservação de HWND durante a reordenação.
            foreach (RdpSession session in new[] { s0, s1, s2, s3 })
            {
                form.SessionTabs.SelectedTab = session.Page;
                if (!session.Container.IsHandleCreated)
                {
                    session.Container.CreateControl();
                }

                if (!session.Container.HostControl.IsHandleCreated)
                {
                    session.Container.HostControl.CreateControl();
                }
            }

            Application.DoEvents();

            var snapshots = new[] { s0, s1, s2, s3 }.ToDictionary(
                s => s.Context!.SessionId,
                s => (
                    Session: s,
                    Context: s.Context!,
                    Container: s.Container,
                    Host: s.Container.HostControl,
                    ContainerHandle: s.Container.Handle,
                    HostHandle: s.Container.HostControl.Handle,
                    WebView: s.GuacamoleHost?.InnerWebView,
                    WebViewHandle: s.GuacamoleHost is not null && s.GuacamoleHost.InnerWebView.IsHandleCreated
                        ? s.GuacamoleHost.InnerWebView.Handle
                        : IntPtr.Zero
                ));

            int unexpectedStateChanges = 0;
            void TrackStateChange(object? sender, RdpConnectionStateChangedEventArgs e) => unexpectedStateChanges++;
            foreach (RdpSession session in new[] { s0, s1, s2, s3 })
            {
                session.AttachStateChanged(TrackStateChange);
            }

            // Ordem inicial: [s0, s1, s2, s3]
            CollectionAssert.AreEqual(
                new[] { s0, s1, s2, s3 },
                form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

            // 1) Mover para a direita: s0 (0 -> 2) => [s1, s2, s0, s3]
            TabPage oldPageS0 = s0.Page;
            Assert.IsTrue(form.ReorderSessionTab(s0, 2));
            Assert.IsTrue(oldPageS0.IsDisposed);
            Assert.AreNotSame(oldPageS0, s0.Page);
            Assert.AreSame(s0.Page, form.SessionTabs.SelectedTab);
            Assert.AreSame(rdgSource, form.ActiveSource);
            CollectionAssert.AreEqual(
                new[] { s1, s2, s0, s3 },
                form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

            // 2) Mover para a esquerda (início): s3 (3 -> 0) => [s3, s1, s2, s0]
            Assert.IsTrue(form.ReorderSessionTab(s3, 0));
            Assert.AreSame(s3.Page, form.SessionTabs.SelectedTab);
            Assert.AreSame(portalB, form.ActiveSource);
            CollectionAssert.AreEqual(
                new[] { s3, s1, s2, s0 },
                form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

            // 3) Mover para o final: s1 (1 -> 3) => [s3, s2, s0, s1]
            Assert.IsTrue(form.ReorderSessionTab(s1, 3));
            Assert.AreSame(s1.Page, form.SessionTabs.SelectedTab);
            Assert.AreSame(portalA, form.ActiveSource);
            CollectionAssert.AreEqual(
                new[] { s3, s2, s0, s1 },
                form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

            // 4) Mover 1 posição à esquerda: s0 (2 -> 1) => [s3, s0, s2, s1]
            Assert.IsTrue(form.ReorderSessionTab(s0, 1));
            Assert.AreSame(s0.Page, form.SessionTabs.SelectedTab);
            Assert.AreSame(rdgSource, form.ActiveSource);
            CollectionAssert.AreEqual(
                new[] { s3, s0, s2, s1 },
                form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

            // Invariantes após todas as movimentações: identidade, handles, contagem, zero desconexões.
            Assert.AreEqual(4, form.SessionManager.Count);
            Assert.AreEqual(4, form.SessionTabs.TabPages.Count);
            Assert.AreEqual(0, unexpectedStateChanges);

            foreach (var entry in snapshots.Values)
            {
                Assert.IsFalse(entry.Session.IsDisposed);
                Assert.IsFalse(entry.Container.IsDisposed);
                Assert.IsFalse(entry.Host.IsDisposed);
                Assert.AreSame(entry.Context, entry.Session.Context);
                Assert.AreSame(entry.Container, entry.Session.Container);
                Assert.AreSame(entry.Host, entry.Session.Container.HostControl);
                Assert.AreEqual(entry.ContainerHandle, entry.Container.Handle);
                Assert.AreEqual(entry.HostHandle, entry.Host.Handle);
                if (entry.WebView is not null)
                {
                    Assert.AreSame(entry.WebView, entry.Session.GuacamoleHost!.InnerWebView);
                    if (entry.WebViewHandle != IntPtr.Zero)
                    {
                        Assert.AreEqual(entry.WebViewHandle, entry.WebView.Handle);
                    }
                }
            }

            foreach (RdpSession session in new[] { s0, s1, s2, s3 })
            {
                session.DetachStateChanged(TrackStateChange);
            }

            // Reordenação para o mesmo índice ou índice inválido é no-op seguro.
            Assert.IsFalse(form.ReorderSessionTab(s0, 1));
            Assert.IsFalse(form.ReorderSessionTab(s0, -1));
            Assert.IsFalse(form.ReorderSessionTab(s0, 99));

            form.Close();
            Application.DoEvents();
        }

        Assert.AreEqual(baselineThemeSubscribers, WinFormsTestHelper.GetThemeChangedSubscriberCount());
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task ReorderSessionTab_SimulatedFailureRollback_RestoresOriginalTabOrderWithoutDisposingSession()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Rollback",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("r1", "SRV-RB-1", "203.0.113.31"),
            ("r2", "SRV-RB-2", "203.0.113.32"),
            ("r3", "SRV-RB-3", "203.0.113.33"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "SRV-RB-1"))!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "SRV-RB-2"))!);
        RdpSession s3 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "SRV-RB-3"))!);

        form.SessionTabs.SelectedTab = s1.Page;
        IntPtr containerHandleBefore = s1.Container.Handle;
        IntPtr hostHandleBefore = s1.GuacamoleHost!.Handle;
        Guid sessionIdBefore = s1.Context!.SessionId;
        TabPage originalPageS1 = s1.Page;

        // Falha injetada após reparenting deve reverter completamente para a aba original.
        bool moved = form.ReorderSessionTab(s1, 2, injectFailureForRollbackTest: true);
        Assert.IsFalse(moved);

        Assert.AreEqual(3, form.SessionManager.Count);
        Assert.AreEqual(3, form.SessionTabs.TabPages.Count);
        Assert.AreSame(originalPageS1, s1.Page);
        Assert.IsFalse(originalPageS1.IsDisposed);
        Assert.IsFalse(s1.IsDisposed);
        Assert.IsFalse(s1.Container.IsHostDisposed);
        Assert.AreEqual(sessionIdBefore, s1.Context!.SessionId);
        Assert.AreEqual(containerHandleBefore, s1.Container.Handle);
        Assert.AreEqual(hostHandleBefore, s1.GuacamoleHost.Handle);
        Assert.AreSame(originalPageS1, s1.Container.Parent);

        CollectionAssert.AreEqual(
            new[] { s1, s2, s3 },
            form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

        // Após rollback, uma reordenação legítima subsequente continua funcionando normalmente.
        Assert.IsTrue(form.ReorderSessionTab(s1, 2));
        CollectionAssert.AreEqual(
            new[] { s2, s3, s1 },
            form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());
        Assert.AreEqual(containerHandleBefore, s1.Container.Handle);
        Assert.AreEqual(hostHandleBefore, s1.GuacamoleHost.Handle);

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task DragInteraction_ThresholdCancelOutOfBoundsAndCommit_BehavesDeterministically()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Drag",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("d1", "DRAG-01", "203.0.113.41"),
            ("d2", "DRAG-02", "203.0.113.42"),
            ("d3", "DRAG-03", "203.0.113.43"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "DRAG-01"))!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "DRAG-02"))!);
        RdpSession s3 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "DRAG-03"))!);

        // 1) Movimento menor que o limiar de drag (clique simples) não inicia arraste nem reordena.
        form.BeginSessionTabDrag(s1, 0, new Point(10, 10));
        form.UpdateSessionTabDrag(new Point(11, 10), explicitTargetIndex: 2);
        Assert.IsFalse(form.IsDraggingSessionTab);
        Assert.IsFalse(form.CompleteSessionTabDrag(new Point(11, 10), explicitTargetIndex: 2));
        CollectionAssert.AreEqual(
            new[] { s1, s2, s3 },
            form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

        // 2) Cancelamento explícito (Esc / captura perdida / botão direito) preserva ordem e restaura cursor.
        form.BeginSessionTabDrag(s1, 0, new Point(10, 10));
        form.UpdateSessionTabDrag(new Point(60, 10), explicitTargetIndex: 2);
        Assert.IsTrue(form.IsDraggingSessionTab);
        Assert.AreEqual(Cursors.SizeWE, form.SessionTabs.Cursor);

        form.CancelSessionTabDrag();
        Assert.IsFalse(form.IsDraggingSessionTab);
        Assert.AreEqual(Cursors.Default, form.SessionTabs.Cursor);
        Assert.IsFalse(form.CompleteSessionTabDrag(new Point(60, 10), explicitTargetIndex: 2));
        CollectionAssert.AreEqual(
            new[] { s1, s2, s3 },
            form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

        // 3) Soltar fora da faixa de abas (target = -1) cancela sem reordenar.
        form.BeginSessionTabDrag(s1, 0, new Point(10, 10));
        form.UpdateSessionTabDrag(new Point(80, 10), explicitTargetIndex: -1);
        Assert.IsFalse(form.CompleteSessionTabDrag(new Point(80, 300), explicitTargetIndex: -1));
        CollectionAssert.AreEqual(
            new[] { s1, s2, s3 },
            form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());

        // 4) Arraste completo acima do limiar até o índice 2 confirma reordenação.
        form.BeginSessionTabDrag(s1, 0, new Point(10, 10));
        form.UpdateSessionTabDrag(new Point(90, 10), explicitTargetIndex: 2);
        Assert.IsTrue(form.IsDraggingSessionTab);
        Assert.IsTrue(form.CompleteSessionTabDrag(new Point(90, 10), explicitTargetIndex: 2));
        Assert.IsFalse(form.IsDraggingSessionTab);
        Assert.AreEqual(Cursors.Default, form.SessionTabs.Cursor);
        CollectionAssert.AreEqual(
            new[] { s2, s3, s1 },
            form.SessionTabs.TabPages.Cast<TabPage>().Select(p => (RdpSession)p.Tag!).ToArray());
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task ReorderSessionTab_AcrossConnectionStatesAndSubsequentClosures_PreservesStatesAndScopedDisposal()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-States-A",
            "https://states-a.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("s1", "ST-CONN", "203.0.113.51"),
            ("s2", "ST-LIVE", "203.0.113.52"));

        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-States-B",
            "https://states-b.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("s3", "ST-DISC", "203.0.113.53"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portalA);
        form.RegisterOrReplaceGuacamoleSource(portalB);

        RdpSession connecting = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "ST-CONN"))!);
        RdpSession loggedIn = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "ST-LIVE"))!);
        RdpSession disconnected = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalB.Document, "ST-DISC"))!);

        // Simula estados distintos diretamente no host offline sem disparar rede.
        SetGuacamoleStateForTest(connecting.GuacamoleHost!, RdpConnectionState.Connecting);
        SetGuacamoleStateForTest(loggedIn.GuacamoleHost!, RdpConnectionState.LoggedIn);
        Assert.AreEqual(RdpConnectionState.Connecting, connecting.ConnectionState);
        Assert.AreEqual(RdpConnectionState.LoggedIn, loggedIn.ConnectionState);
        Assert.AreEqual(RdpConnectionState.Disconnected, disconnected.ConnectionState);

        // Reordena sessões nos três estados e verifica preservação dos estados e títulos.
        Assert.IsTrue(form.ReorderSessionTab(connecting, 2));
        Assert.IsTrue(form.ReorderSessionTab(loggedIn, 1));
        Assert.IsTrue(form.ReorderSessionTab(disconnected, 2));

        Assert.AreEqual(RdpConnectionState.Connecting, connecting.ConnectionState);
        Assert.AreEqual(RdpConnectionState.LoggedIn, loggedIn.ConnectionState);
        Assert.AreEqual(RdpConnectionState.Disconnected, disconnected.ConnectionState);

        // Fecha individualmente uma sessão reordenada e depois por origem.
        form.CloseSession(connecting);
        Assert.IsTrue(connecting.IsDisposed);
        Assert.AreEqual(2, form.SessionManager.Count);
        Assert.AreEqual(2, form.SessionTabs.TabPages.Count);

        form.CloseSessionsForSource(portalA.Id);
        Assert.IsTrue(loggedIn.IsDisposed);
        Assert.IsFalse(disconnected.IsDisposed);
        Assert.AreEqual(1, form.SessionManager.Count);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
        Assert.AreSame(disconnected.Page, form.SessionTabs.TabPages[0]);
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task ReorderSessionTab_RepeatedStress50Moves_PreservesHandlesAndAvoidsLeaks()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Stress",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("k1", "STRESS-1", "203.0.113.61"),
            ("k2", "STRESS-2", "203.0.113.62"),
            ("k3", "STRESS-3", "203.0.113.63"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession s1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "STRESS-1"))!);
        RdpSession s2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "STRESS-2"))!);
        RdpSession s3 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "STRESS-3"))!);

        form.SessionTabs.SelectedTab = s1.Page;
        IntPtr containerHandle = s1.Container.Handle;
        IntPtr hostHandle = s1.GuacamoleHost!.Handle;
        Guid sessionId = s1.Context!.SessionId;

        for (int i = 0; i < 50; i++)
        {
            int target = (i % 2 == 0) ? 2 : 0;
            Assert.IsTrue(form.ReorderSessionTab(s1, target));
            Assert.AreEqual(containerHandle, s1.Container.Handle);
            Assert.AreEqual(hostHandle, s1.GuacamoleHost.Handle);
            Assert.AreEqual(sessionId, s1.Context.SessionId);
            Assert.AreEqual(3, form.SessionManager.Count);
            Assert.AreEqual(3, form.SessionTabs.TabPages.Count);
        }

        Assert.IsFalse(s2.IsDisposed);
        Assert.IsFalse(s3.IsDisposed);

        form.Close();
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
}
