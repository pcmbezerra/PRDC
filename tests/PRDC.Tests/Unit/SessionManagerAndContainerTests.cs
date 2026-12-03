using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("WinForms")]
public sealed class SessionManagerAndContainerTests
{
    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void SessionManager_GetOrCreate_EnforcesUniquenessReusesInstanceAndIsolatesHomonymousSources()
    {
        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        using RdgFileSource sourceA = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "alpha.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Alpha");
            RdgNode group = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(group, "SQL-SHARED-01", "192.0.2.10");
        });

        using RdgFileSource sourceB = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "beta.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Beta");
            RdgNode group = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(group, "SQL-SHARED-01", "198.51.100.10");
        });

        XElement elemA = SyntheticDataFactory.FindServerElementByDisplayName(sourceA.Document, "SQL-SHARED-01");
        XElement elemB = SyntheticDataFactory.FindServerElementByDisplayName(sourceB.Document, "SQL-SHARED-01");
        RdgNode nodeA = RdgNode.Create(elemA)!;
        RdgNode nodeB = RdgNode.Create(elemB)!;

        using SessionManager manager = new();

        RdpSession sessionA = manager.GetOrCreate(sourceA, nodeA, out bool createdA);
        Assert.IsTrue(createdA);
        Assert.AreEqual(1, manager.Count);
        Assert.IsNotNull(sessionA.Context);
        Assert.AreEqual(sourceA.Id, sessionA.Context.SourceId);
        Assert.AreSame(elemA, sessionA.Context.ServerElement);

        // Reutilização retorna exatamente a mesma instância e o mesmo SessionId sem duplicar.
        Guid originalSessionIdA = sessionA.Context.SessionId;
        RdpSession reusedA = manager.GetOrCreate(sourceA, nodeA, out bool createdAgain);
        Assert.IsFalse(createdAgain);
        Assert.AreSame(sessionA, reusedA);
        Assert.AreEqual(originalSessionIdA, reusedA.Context!.SessionId);
        Assert.AreEqual(1, manager.Count);

        // Servidor homônimo em origem diferente deve ser isolado.
        RdpSession sessionB = manager.GetOrCreate(sourceB, nodeB, out bool createdB);
        Assert.IsTrue(createdB);
        Assert.AreNotSame(sessionA, sessionB);
        Assert.AreNotEqual(sessionA.Context.SessionId, sessionB.Context!.SessionId);
        Assert.AreEqual(sourceB.Id, sessionB.Context.SourceId);
        Assert.AreEqual(2, manager.Count);

        // Localização lógica por servidor, SessionId, host e origem.
        Assert.IsTrue(manager.TryGetByServer(elemA, out RdpSession? byServerA));
        Assert.AreSame(sessionA, byServerA);
        Assert.IsTrue(manager.TryGetById(sessionB.Context.SessionId, out RdpSession? byIdB));
        Assert.AreSame(sessionB, byIdB);
        Assert.AreSame(sessionA, manager.FindByHost(sessionA.RdpHost));
        Assert.AreSame(sessionB, manager.FindByHost(sessionB.RdpHost));
        Assert.HasCount(1, manager.GetBySource(sourceA.Id));
        Assert.HasCount(1, manager.GetBySource(sourceB.Id));
    }

    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void SessionManager_CloseSessionCloseForSourceAndDispose_AreIdempotentAndStrictlyScoped()
    {
        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        using RdgFileSource sourceA = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "srcA.rdg", doc =>
        {
            RdgNode group = doc.AddGroup(doc.Roots[0], "Cluster");
            doc.AddServer(group, "SRV-A1", "192.0.2.1");
            doc.AddServer(group, "SRV-A2", "192.0.2.2");
        });

        using RdgFileSource sourceB = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "srcB.rdg", doc =>
        {
            RdgNode group = doc.AddGroup(doc.Roots[0], "Cluster");
            doc.AddServer(group, "SRV-B1", "198.51.100.1");
        });

        RdgNode nodeA1 = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(sourceA.Document, "SRV-A1"))!;
        RdgNode nodeA2 = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(sourceA.Document, "SRV-A2"))!;
        RdgNode nodeB1 = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(sourceB.Document, "SRV-B1"))!;

        SessionManager manager = new();
        RdpSession sessionA1 = manager.GetOrCreate(sourceA, nodeA1, out _);
        RdpSession sessionA2 = manager.GetOrCreate(sourceA, nodeA2, out _);
        RdpSession sessionB1 = manager.GetOrCreate(sourceB, nodeB1, out _);

        int beforeDisposeCalls = 0;
        Assert.IsTrue(manager.CloseSession(sessionA1, beforeDispose: _ => beforeDisposeCalls++));
        Assert.AreEqual(1, beforeDisposeCalls);
        Assert.IsTrue(sessionA1.IsDisposed);
        Assert.IsTrue(sessionA1.Container.IsHostDisposed);
        Assert.IsTrue(sessionA1.Page.IsDisposed);
        Assert.IsFalse(manager.Contains(sessionA1));
        Assert.IsFalse(manager.TryGetById(sessionA1.Context!.SessionId, out _));

        // Fechamento repetido é idempotente.
        Assert.IsFalse(manager.CloseSession(sessionA1, beforeDispose: _ => beforeDisposeCalls++));
        Assert.AreEqual(1, beforeDisposeCalls);

        // Fechamento por origem encerra apenas sourceA.
        var closedA = manager.CloseSessionsForSource(sourceA.Id);
        Assert.HasCount(1, closedA);
        Assert.AreSame(sessionA2, closedA[0]);
        Assert.IsTrue(sessionA2.IsDisposed);
        Assert.IsFalse(sessionB1.IsDisposed);
        Assert.AreEqual(1, manager.Count);

        // Dispose do manager encerra sessões remanescentes e é idempotente.
        manager.Dispose();
        manager.Dispose();
        Assert.AreEqual(0, manager.Count);
        Assert.IsTrue(sessionB1.IsDisposed);
        Assert.IsTrue(sessionB1.Container.IsHostDisposed);
    }

    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void SessionHostContainer_DecouplesHostLifetimeFromDisposableTabPage_AndPreservesNativeHandle()
    {
        using Form hostForm = new() { Opacity = 0, ShowInTaskbar = false, Size = new Size(400, 300) };
        using TabControl tabs = new() { Dock = DockStyle.Fill };
        hostForm.Controls.Add(tabs);
        hostForm.Show();
        Application.DoEvents();

        XElement serverElement = new("server", new XElement("properties", new XElement("name", "192.0.2.50")));
        using RdpSession session = new(serverElement, "SRV-HANDLE");
        TabPage originalPage = session.Page;
        tabs.TabPages.Add(originalPage);
        tabs.SelectedTab = originalPage;
        if (!originalPage.IsHandleCreated)
        {
            originalPage.CreateControl();
        }

        if (!session.Container.IsHandleCreated)
        {
            session.Container.CreateControl();
        }

        if (!session.RdpHost!.IsHandleCreated)
        {
            session.RdpHost.CreateControl();
        }

        IntPtr containerHandleBefore = session.Container.Handle;
        IntPtr rdpHandleBefore = session.RdpHost.Handle;
        RdpClientHost hostInstanceBefore = session.RdpHost;

        // Tentar descartar TabPage que ainda hospeda o contêiner deve ser bloqueado pela invariante.
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            SessionHostContainer.DisposeDetachedTabPage(originalPage));
        Assert.IsFalse(originalPage.IsDisposed);
        Assert.IsFalse(session.Container.IsHostDisposed);

        // Move SessionHostContainer para nova TabPage visual e descarta a antiga vazia.
        TabPage replacementPage = session.CreateVisualTabPage("SRV-HANDLE");
        tabs.TabPages.Add(replacementPage);
        tabs.SelectedTab = replacementPage;
        if (!replacementPage.IsHandleCreated)
        {
            replacementPage.CreateControl();
        }

        session.AttachToPage(replacementPage);
        tabs.TabPages.Remove(originalPage);
        SessionHostContainer.DisposeDetachedTabPage(originalPage);

        Assert.IsTrue(originalPage.IsDisposed);
        Assert.AreSame(replacementPage, session.Page);
        Assert.IsFalse(session.IsDisposed);
        Assert.IsFalse(session.Container.IsDisposed);
        Assert.IsFalse(session.Container.IsHostDisposed);
        Assert.AreSame(hostInstanceBefore, session.RdpHost);
        Assert.AreEqual(containerHandleBefore, session.Container.Handle);
        Assert.AreEqual(rdpHandleBefore, session.RdpHost.Handle);

        hostForm.Close();
        Application.DoEvents();
    }

    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void SessionHostContainer_GuacamoleHost_PreservesWebViewInstanceAcrossTabPageReplacement()
    {
        GuacamoleConnectionReference reference = new(
            new Uri(SyntheticDataFactory.DefaultGuacamoleBaseUrl),
            "postgresql",
            "conn-1",
            "GUAC-SRV-01",
            "rdp",
            Guid.NewGuid());
        XElement serverElement = new("server", new XElement("properties", new XElement("name", "203.0.113.50")));

        using RdpSession session = new(serverElement, "GUAC-SRV-01", reference, reference.PortalId);
        GuacamoleSessionHost originalHost = session.GuacamoleHost!;
        var originalWebView = originalHost.InnerWebView;
        TabPage firstPage = session.Page;

        TabPage secondPage = session.CreateVisualTabPage("GUAC-SRV-01");
        session.AttachToPage(secondPage);
        SessionHostContainer.DisposeDetachedTabPage(firstPage);

        Assert.IsTrue(firstPage.IsDisposed);
        Assert.AreSame(secondPage, session.Page);
        Assert.AreSame(originalHost, session.GuacamoleHost);
        Assert.AreSame(originalWebView, session.GuacamoleHost!.InnerWebView);
        Assert.IsFalse(originalHost.IsDisposed);
        Assert.IsFalse(originalWebView.IsDisposed);
        Assert.AreSame(secondPage, session.Container.Parent);

        // Descarte explícito da sessão deve ser idempotente e descartar contêiner, host e página atual.
        session.Dispose();
        session.Dispose();
        Assert.IsTrue(session.IsDisposed);
        Assert.IsTrue(session.Container.IsDisposed);
        Assert.IsTrue(originalHost.IsDisposed);
        Assert.IsTrue(secondPage.IsDisposed);
    }

    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void SessionHostContainer_ReplaceRdpHost_PreservesStableContainerAndDisposesPreviousHost()
    {
        XElement serverElement = new("server", new XElement("properties", new XElement("name", "192.0.2.77")));
        using RdpSession session = new(serverElement, "SRV-RECONNECT");
        SessionHostContainer originalContainer = session.Container;
        RdpClientHost originalHost = session.RdpHost!;
        TabPage originalPage = session.Page;

        session.ReplaceNativeHost();

        Assert.AreSame(originalContainer, session.Container);
        Assert.AreSame(originalPage, session.Page);
        Assert.IsTrue(originalHost.IsDisposed);
        Assert.IsNotNull(session.RdpHost);
        Assert.AreNotSame(originalHost, session.RdpHost);
        Assert.IsFalse(session.RdpHost.IsDisposed);
        Assert.AreSame(originalContainer, session.RdpHost.Parent);
    }
}
