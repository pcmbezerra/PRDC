using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Integration;

[TestClass]
[TestCategory("WinForms")]
public sealed class SessionContextAndLifecycleIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task SessionContext_HomonymousServersAcrossDistinctSources_MaintainsIsolatedIdentityAndTabSelection()
    {
        using IsolatedTestEnvironment env = new();

        Guid prodPortalId = Guid.NewGuid();
        Guid homolPortalId = Guid.NewGuid();

        GuacamoleInventorySource prodPortal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            prodPortalId,
            "Portal-Prod",
            "https://prod.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("srv-1", "SQL-SHARED-01", "203.0.113.100"));

        GuacamoleInventorySource homolPortal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            homolPortalId,
            "Portal-Homol",
            "https://homol.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("srv-1", "SQL-SHARED-01", "203.0.113.200"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(prodPortal);
        form.RegisterOrReplaceGuacamoleSource(homolPortal);

        XElement prodServerElement = SyntheticDataFactory.FindServerElementByDisplayName(prodPortal.Document, "SQL-SHARED-01");
        XElement homolServerElement = SyntheticDataFactory.FindServerElementByDisplayName(homolPortal.Document, "SQL-SHARED-01");
        RdgNode prodServerNode = RdgNode.Create(prodServerElement)!;
        RdgNode homolServerNode = RdgNode.Create(homolServerElement)!;

        RdpSession prodSession = form.GetOrCreateSession(prodServerNode);
        RdpSession homolSession = form.GetOrCreateSession(homolServerNode);

        Assert.AreNotSame(prodSession, homolSession);
        Assert.AreEqual(2, form.SessionTabs.TabPages.Count);

        Assert.IsNotNull(prodSession.Context);
        Assert.IsNotNull(homolSession.Context);
        Assert.AreNotEqual(Guid.Empty, prodSession.Context.SessionId);
        Assert.AreNotEqual(Guid.Empty, homolSession.Context.SessionId);
        Assert.AreNotEqual(prodSession.Context.SessionId, homolSession.Context.SessionId);

        Assert.AreEqual(prodPortalId, prodSession.Context.SourceId);
        Assert.AreEqual("Portal-Prod", prodSession.Context.SourceDisplayName);
        Assert.AreSame(prodServerElement, prodSession.Context.ServerElement);
        Assert.AreSame(prodSession, prodSession.Context.Session);

        Assert.AreEqual(homolPortalId, homolSession.Context.SourceId);
        Assert.AreEqual("Portal-Homol", homolSession.Context.SourceDisplayName);
        Assert.AreSame(homolServerElement, homolSession.Context.ServerElement);
        Assert.AreSame(homolSession, homolSession.Context.Session);

        // Reuso de sessão mantém mesma instância, mesmo SessionId e não duplica aba.
        Guid originalProdSessionId = prodSession.Context.SessionId;
        RdpSession reusedProdSession = form.GetOrCreateSession(prodServerNode);
        Assert.AreSame(prodSession, reusedProdSession);
        Assert.AreEqual(originalProdSessionId, reusedProdSession.Context!.SessionId);
        Assert.AreEqual(2, form.SessionTabs.TabPages.Count);

        // Seleção de aba com a página de sessões visível atualiza ActiveSource para a origem da sessão selecionada.
        GlobalSearchEntry prodEntry = form.SearchCatalog.Search("SQL-SHARED-01")
            .Single(r => r.Entry.SourceId == prodPortalId).Entry;
        RdpSession? ensuredProd = await form.ExecuteQuickOpenConnectAsync(
            prodEntry,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.AreSame(prodSession, ensuredProd);

        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        form.SessionTabs.SelectedTab = homolSession.Page;
        Assert.AreSame(homolSession.Page, form.SessionTabs.SelectedTab);
        Assert.AreSame(homolPortal, form.ActiveSource);

        form.SessionTabs.SelectedTab = prodSession.Page;
        Assert.AreSame(prodSession.Page, form.SessionTabs.SelectedTab);
        Assert.AreSame(prodPortal, form.ActiveSource);

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task SessionLifecycle_CloseSessionAndCloseSessionsForSource_DisposesStrictlyScopedSessions()
    {
        using IsolatedTestEnvironment env = new();

        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Alpha",
            "https://alpha.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("a1", "DB-A-01", "203.0.113.1"),
            ("a2", "DB-A-02", "203.0.113.2"));

        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Beta",
            "https://beta.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("b1", "DB-B-01", "203.0.113.3"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portalA);
        form.RegisterOrReplaceGuacamoleSource(portalB);

        RdpSession sessionA1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "DB-A-01"))!);
        RdpSession sessionA2 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalA.Document, "DB-A-02"))!);
        RdpSession sessionB1 = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portalB.Document, "DB-B-01"))!);

        Assert.AreEqual(3, form.SessionTabs.TabPages.Count);

        // Fecha apenas uma sessão individual.
        form.CloseSession(sessionA1);
        Assert.IsTrue(sessionA1.Page.IsDisposed);
        Assert.IsTrue(sessionA1.GuacamoleHost!.IsDisposed);
        Assert.IsFalse(sessionA2.Page.IsDisposed);
        Assert.IsFalse(sessionB1.Page.IsDisposed);
        Assert.AreEqual(2, form.SessionTabs.TabPages.Count);

        // Fecha todas as sessões restantes do Portal-Alpha sem afetar Portal-Beta.
        form.CloseSessionsForSource(portalA.Id);
        Assert.IsTrue(sessionA2.Page.IsDisposed);
        Assert.IsTrue(sessionA2.GuacamoleHost!.IsDisposed);
        Assert.IsFalse(sessionB1.Page.IsDisposed);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
        Assert.AreSame(sessionB1.Page, form.SessionTabs.TabPages[0]);

        // Fecha sessões do Portal-Beta e confirma esvaziamento total.
        form.CloseSessionsForSource(portalB.Id);
        Assert.IsTrue(sessionB1.Page.IsDisposed);
        Assert.IsTrue(sessionB1.GuacamoleHost!.IsDisposed);
        Assert.AreEqual(0, form.SessionTabs.TabPages.Count);
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task FormAndOverlayDisposal_DirectDisposeAndShowClose_ReleasesThemeHandlersTimersAndSessions()
    {
        int baselineSubscribers = WinFormsTestHelper.GetThemeChangedSubscriberCount();

        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Lifecycle",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("l1", "GUAC-LIFE-01", "203.0.113.90"));

        // Cenário 1: Dispose() direto sem Show()/Close() não deve vazar ThemeManager.ThemeChanged, sessões ou overlay.
        RdpSession createdSession;
        QuickOpenOverlayForm createdOverlay;
        MainForm directForm = WinFormsTestHelper.CreateIsolatedMainForm(env);
        try
        {
            directForm.RegisterOrReplaceGuacamoleSource(portal);
            createdSession = directForm.GetOrCreateSession(RdgNode.Create(
                SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GUAC-LIFE-01"))!);
            createdOverlay = new QuickOpenOverlayForm(directForm.SearchCatalog, directForm);

            Assert.IsGreaterThan(baselineSubscribers, WinFormsTestHelper.GetThemeChangedSubscriberCount());
        }
        finally
        {
            directForm.Dispose();
        }

        createdOverlay.Dispose();

        Assert.IsTrue(directForm.IsDisposed);
        Assert.IsTrue(createdOverlay.IsDisposed);
        Assert.IsTrue(createdSession.Page.IsDisposed);
        Assert.IsTrue(createdSession.GuacamoleHost!.IsDisposed);
        Assert.IsEmpty(directForm.Sources);
        Assert.AreEqual(
            baselineSubscribers,
            WinFormsTestHelper.GetThemeChangedSubscriberCount(),
            "Dispose() direto de MainForm/QuickOpenOverlayForm deixou assinaturas residuais em ThemeManager.ThemeChanged.");

        // Cenário 2: Ciclo completo Show() + Close() + Dispose() com origens limpas e sem prompts modais.
        using (MainForm shownForm = WinFormsTestHelper.CreateIsolatedMainForm(env))
        {
            shownForm.Opacity = 0;
            shownForm.ShowInTaskbar = false;
            shownForm.Show();
            Application.DoEvents();
            await Task.Delay(25, TestContext.CancellationToken);

            Assert.IsTrue(shownForm.IsHandleCreated);
            shownForm.Close();
            Application.DoEvents();

            Assert.IsTrue(shownForm.IsDisposed);
        }

        Assert.IsTrue(File.Exists(env.WorkspaceFilePath));
        Assert.AreEqual(
            baselineSubscribers,
            WinFormsTestHelper.GetThemeChangedSubscriberCount(),
            "Show()/Close()/Dispose() de MainForm deixou assinaturas residuais em ThemeManager.ThemeChanged.");
    }
}
