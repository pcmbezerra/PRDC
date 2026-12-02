using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Integration;

[TestClass]
[TestCategory("WinForms")]
public sealed class MainFormWorkspaceIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void OpenDocument_MultipleRdgSources_DeduplicatesSwitchesAndIsolatesSources()
    {
        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource alphaFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "alpha.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Alpha-Root");
            RdgNode db = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(db, "SQL-ALPHA-01", "192.0.2.10");
            doc.AddServer(db, "SQL-SHARED", "192.0.2.99");
        });
        RdgFileSource betaFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "beta.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Beta-Root");
            RdgNode db = doc.AddGroup(doc.Roots[0], "DB");
            doc.AddServer(db, "SQL-BETA-01", "198.51.100.10");
            doc.AddServer(db, "SQL-SHARED", "198.51.100.99");
        });

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);

        IConnectionSource? openedAlpha = form.OpenDocument(alphaFile.Document.FilePath!);
        Assert.IsNotNull(openedAlpha);
        Assert.HasCount(1, form.Sources);
        Assert.AreSame(openedAlpha, form.ActiveSource);

        IConnectionSource? openedBeta = form.OpenDocument(betaFile.Document.FilePath!);
        Assert.IsNotNull(openedBeta);
        Assert.HasCount(2, form.Sources);
        Assert.AreSame(openedBeta, form.ActiveSource);

        // Reabrir o mesmo arquivo (com segmento relativo equivalente) deve deduplicar e apenas focar.
        string equivalentAlphaPath = Path.Combine(rdgDir, ".", "alpha.rdg");
        IConnectionSource? reopenedAlpha = form.OpenDocument(equivalentAlphaPath);
        Assert.AreSame(openedAlpha, reopenedAlpha);
        Assert.HasCount(2, form.Sources);
        Assert.AreSame(openedAlpha, form.ActiveSource);

        // Alternância de origem ativa.
        form.SetActiveSource(openedBeta);
        Assert.AreSame(openedBeta, form.ActiveSource);

        // Isolamento entre origens com servidores homônimos.
        XElement alphaShared = SyntheticDataFactory.FindServerElementByDisplayName(openedAlpha.Document, "SQL-SHARED");
        XElement betaShared = SyntheticDataFactory.FindServerElementByDisplayName(openedBeta.Document, "SQL-SHARED");
        Assert.AreNotSame(alphaShared, betaShared);
        Assert.AreSame(openedAlpha, form.GetSourceForNode(RdgNode.Create(alphaShared)));
        Assert.AreSame(openedBeta, form.GetSourceForNode(RdgNode.Create(betaShared)));

        var searchShared = form.SearchCatalog.Search("SQL-SHARED", limit: 10);
        Assert.HasCount(2, searchShared);
        CollectionAssert.AreEquivalent(
            new[] { openedAlpha.Id, openedBeta.Id },
            searchShared.Select(r => r.Entry.SourceId).ToArray());
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task WorkspaceSnapshotAndRestore_MultiSourceAndFavorites_RestoresStateInNewMainForm()
    {
        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource prodFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "prod.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Prod");
            RdgNode db = doc.AddGroup(doc.Roots[0], "SQL");
            doc.AddServer(db, "SQL-PROD-01", "192.0.2.10");
        });
        RdgFileSource homolFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "homol.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Homol");
            RdgNode db = doc.AddGroup(doc.Roots[0], "SQL");
            doc.AddServer(db, "SQL-HOMOL-01", "198.51.100.10");
        });

        Guid portalId = Guid.NewGuid();
        GuacamoleInventorySource portalSource = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            portalId,
            "Portal-Corp",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("c1", "GUAC-CORP-01", "203.0.113.10"));

        Guid expectedActiveSourceId;
        Guid expectedWorkspaceId;

        using (MainForm form1 = WinFormsTestHelper.CreateIsolatedMainForm(env))
        {
            IConnectionSource? prod = form1.OpenDocument(prodFile.Document.FilePath!);
            IConnectionSource? homol = form1.OpenDocument(homolFile.Document.FilePath!);
            Assert.IsNotNull(prod);
            Assert.IsNotNull(homol);

            form1.RegisterOrReplaceGuacamoleSource(portalSource);
            Assert.HasCount(3, form1.Sources);

            XElement prodServer = SyntheticDataFactory.FindServerElementByDisplayName(prod.Document, "SQL-PROD-01");
            TreeNode? prodTreeNode = WinFormsTestHelper.FindTreeNodeForServer(form1.ConnectionTree.Nodes, prodServer);
            Assert.IsNotNull(prodTreeNode);
            form1.ConnectionTree.SelectedNode = prodTreeNode;
            form1.ToggleFavoriteForSelectedNode();
            Assert.HasCount(1, form1.FavoriteManager.Favorites);

            form1.SetActiveSource(homol);
            expectedActiveSourceId = homol.Id;

            WorkspaceDocument snapshot = form1.CreateWorkspaceSnapshot();
            expectedWorkspaceId = snapshot.WorkspaceId;
            Assert.HasCount(3, snapshot.Sources);
            Assert.AreEqual(expectedActiveSourceId, snapshot.State.ActiveSourceId);
            Assert.HasCount(1, FavoriteManager.ExtractFromWorkspace(snapshot));

            form1.SaveCurrentWorkspace();
        }

        Assert.IsTrue(File.Exists(env.WorkspaceFilePath));

        using MainForm form2 = new() { StartHostConnectionOnQuickOpen = false };
        Assert.HasCount(3, form2.Sources);
        Assert.IsNotNull(form2.ActiveSource);
        Assert.AreEqual(expectedActiveSourceId, form2.ActiveSource.Id);
        Assert.HasCount(1, form2.FavoriteManager.Favorites);

        WorkspaceDocument restoredSnapshot = form2.CreateWorkspaceSnapshot();
        Assert.AreEqual(expectedWorkspaceId, restoredSnapshot.WorkspaceId);

        FavoriteResolutionResult resolved = form2.FavoriteManager.ResolveFavorite(
            form2.FavoriteManager.Favorites[0],
            form2.Sources);
        Assert.IsTrue(resolved.IsValid);
        Assert.AreEqual("SQL-PROD-01", RdgNode.Create(resolved.ServerElement!)!.Name);

        Assert.IsNotEmpty(form2.SearchCatalog.Search("GUAC-CORP-01"));
        Assert.IsNotEmpty(form2.SearchCatalog.Search("SQL-HOMOL-01"));
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task CloseSource_ClosesOwnedSessionsAndKeepsOtherSourcesIntact()
    {
        using IsolatedTestEnvironment env = new();

        GuacamoleInventorySource portalA = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-A",
            "https://portal-a.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("a1", "GUAC-A-01", "203.0.113.11"));

        GuacamoleInventorySource portalB = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-B",
            "https://portal-b.example.invalid/guacamole/",
            TestContext.CancellationToken,
            ("b1", "GUAC-B-01", "203.0.113.21"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portalA);
        form.RegisterOrReplaceGuacamoleSource(portalB);
        Assert.HasCount(2, form.Sources);

        GlobalSearchEntry entryA = form.SearchCatalog.Search("GUAC-A-01").Single().Entry;
        GlobalSearchEntry entryB = form.SearchCatalog.Search("GUAC-B-01").Single().Entry;

        RdpSession? sessionA = await form.ExecuteQuickOpenConnectAsync(entryA, startHostConnection: false, showPromptOnError: false);
        RdpSession? sessionB = await form.ExecuteQuickOpenConnectAsync(entryB, startHostConnection: false, showPromptOnError: false);
        Assert.IsNotNull(sessionA);
        Assert.IsNotNull(sessionB);
        Assert.AreEqual(2, form.SessionTabs.TabPages.Count);

        bool closedA = form.CloseSource(portalA);
        Assert.IsTrue(closedA);
        Assert.HasCount(1, form.Sources);
        Assert.AreSame(portalB, form.ActiveSource);
        Assert.IsTrue(sessionA.Page.IsDisposed);
        Assert.IsTrue(sessionA.GuacamoleHost!.IsDisposed);
        Assert.IsFalse(sessionB.Page.IsDisposed);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
        Assert.IsEmpty(form.SearchCatalog.Search("GUAC-A-01"));
        Assert.HasCount(1, form.SearchCatalog.Search("GUAC-B-01"));

        // Fechar a última origem deve recriar uma origem limpa "Sem título" e encerrar a sessão restante.
        bool closedB = form.CloseSource(portalB);
        Assert.IsTrue(closedB);
        Assert.IsTrue(sessionB.Page.IsDisposed);
        Assert.AreEqual(0, form.SessionTabs.TabPages.Count);
        Assert.HasCount(1, form.Sources);
        Assert.IsInstanceOfType<RdgFileSource>(form.Sources[0]);
        Assert.AreSame(form.Sources[0], form.ActiveSource);
    }
}
