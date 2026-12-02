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
public sealed class MainFormFavoritesAndQuickOpenIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod]
    [Timeout(15_000, CooperativeCancellation = true)]
    public void Favorites_AddRenameNavigateAndRemove_SynchronizesTreeCatalogAndWorkspace()
    {
        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource rdgFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "dba-infra.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "DBA");
            RdgNode group = doc.AddGroup(doc.Roots[0], "SQL");
            doc.AddServer(group, "SQL-PRIMARY-01", "192.0.2.50");
            doc.AddServer(group, "SQL-REPLICA-02", "192.0.2.51");
        });

        using (MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env))
        {
            IConnectionSource? source = form.OpenDocument(rdgFile.Document.FilePath!);
            Assert.IsNotNull(source);

            XElement primaryElement = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SQL-PRIMARY-01");
            TreeNode? primaryTreeNode = WinFormsTestHelper.FindTreeNodeForServer(form.ConnectionTree.Nodes, primaryElement);
            Assert.IsNotNull(primaryTreeNode);

            // Adicionar favorito pela seleção na árvore.
            form.ConnectionTree.SelectedNode = primaryTreeNode;
            form.ToggleFavoriteForSelectedNode();
            Assert.HasCount(1, form.FavoriteManager.Favorites);

            FavoriteEntry fav = form.FavoriteManager.Favorites[0];
            Assert.AreEqual("SQL-PRIMARY-01", fav.EffectiveDisplayName);
            Assert.IsTrue(form.SearchCatalog.Search("SQL-PRIMARY-01").Single().Entry.IsFavorite);

            // Renomear favorito (sem modal) e sincronizar catálogo + persistência.
            Assert.IsTrue(form.FavoriteManager.RenameFavorite(fav.FavoriteId, "Primary Prod Alias"));
            form.SearchCatalog.UpdateFavorite(fav, isRemoved: false);
            Assert.AreEqual("Primary Prod Alias", fav.EffectiveDisplayName);
            Assert.IsNotEmpty(form.SearchCatalog.Search("Primary Prod Alias"));

            // Navegar até a origem a partir de outro nó selecionado.
            XElement replicaElement = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SQL-REPLICA-02");
            TreeNode? replicaTreeNode = WinFormsTestHelper.FindTreeNodeForServer(form.ConnectionTree.Nodes, replicaElement);
            Assert.IsNotNull(replicaTreeNode);
            form.ConnectionTree.SelectedNode = replicaTreeNode;

            Assert.IsTrue(form.GoToFavoriteSource(fav));
            Assert.IsNotNull(form.ConnectionTree.SelectedNode);
            Assert.IsInstanceOfType<RdgNode>(form.ConnectionTree.SelectedNode.Tag);
            Assert.AreSame(primaryElement, ((RdgNode)form.ConnectionTree.SelectedNode.Tag!).Element);

            form.SaveCurrentWorkspace();
        }

        // Reabrir em segundo MainForm para validar persistência do alias e remoção completa.
        using MainForm restoredForm = new() { StartHostConnectionOnQuickOpen = false };
        Assert.HasCount(1, restoredForm.FavoriteManager.Favorites);
        FavoriteEntry restoredFav = restoredForm.FavoriteManager.Favorites[0];
        Assert.AreEqual("Primary Prod Alias", restoredFav.EffectiveDisplayName);
        Assert.IsTrue(restoredForm.GoToFavoriteSource(restoredFav));

        restoredForm.RemoveFavoriteNode(restoredFav);
        Assert.IsEmpty(restoredForm.FavoriteManager.Favorites);
        Assert.IsFalse(restoredForm.SearchCatalog.Search("SQL-PRIMARY-01").Single().Entry.IsFavorite);
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task Favorites_OrphanAndResolvedOfflineConnect_PreservesRfc005WithoutModalPrompt()
    {
        using IsolatedTestEnvironment env = new();
        Guid portalId = Guid.NewGuid();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            portalId,
            "Guac-Favorites",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("fav-1", "GUAC-FAV-01", "203.0.113.40"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);

        XElement serverElement = SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GUAC-FAV-01");
        TreeNode? treeNode = WinFormsTestHelper.FindTreeNodeForServer(form.ConnectionTree.Nodes, serverElement);
        Assert.IsNotNull(treeNode);

        form.ConnectionTree.SelectedNode = treeNode;
        form.ToggleFavoriteForSelectedNode();
        FavoriteEntry favorite = form.FavoriteManager.Favorites.Single();

        // Fecha a origem para tornar o favorito órfão (MissingSource).
        Assert.IsTrue(form.CloseSource(portal));
        Assert.IsFalse(form.GoToFavoriteSource(favorite));

        RdpSession? orphanSession = await form.ConnectFavoriteAsync(
            favorite,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.IsNull(orphanSession);
        Assert.AreEqual(0, form.SessionTabs.TabPages.Count);

        // Recarrega o portal com o mesmo PortalId e valida conexão offline via favorito.
        GuacamoleInventorySource reloadedPortal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            portalId,
            "Guac-Favorites",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("fav-1", "GUAC-FAV-01", "203.0.113.40"));
        form.RegisterOrReplaceGuacamoleSource(reloadedPortal);

        RdpSession? session = await form.ConnectFavoriteAsync(
            favorite,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.IsNotNull(session);
        Assert.AreEqual(SessionKind.GuacamoleWeb, session.Kind);
        Assert.AreEqual(RdpConnectionState.Disconnected, session.ConnectionState);
        Assert.IsNotNull(session.Context);
        Assert.AreEqual(portalId, session.Context.SourceId);
        Assert.AreSame(session.Page, form.SessionTabs.SelectedTab);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);

        // Chamar ConnectFavoriteAsync novamente reutiliza a mesma sessão sem duplicar aba.
        RdpSession? reused = await form.ConnectFavoriteAsync(
            favorite,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.AreSame(session, reused);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(15_000, CooperativeCancellation = true)]
    public async Task QuickOpen_SearchSelectionNavigationAndOfflineConnect_PreservesRfc006()
    {
        using IsolatedTestEnvironment env = new();
        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);

        RdgFileSource rdgFile = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "rdg-search.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "OnPrem");
            RdgNode db = doc.AddGroup(doc.Roots[0], "Database");
            doc.AddServer(db, "SQL-ONPREM-01", "192.0.2.70");
            doc.AddServer(db, "SQL-ONPREM-02", "192.0.2.71");
        });

        GuacamoleInventorySource guacPortal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Guac-Cloud",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("g1", "SQL-CLOUD-01", "203.0.113.70"),
            ("g2", "APP-CLOUD-02", "203.0.113.71"));

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        IConnectionSource? rdgSource = form.OpenDocument(rdgFile.Document.FilePath!);
        Assert.IsNotNull(rdgSource);
        form.RegisterOrReplaceGuacamoleSource(guacPortal);

        // Favorita SQL-CLOUD-01 para validar priorização na busca vazia do QuickOpenOverlayForm.
        XElement cloudSqlElement = SyntheticDataFactory.FindServerElementByDisplayName(guacPortal.Document, "SQL-CLOUD-01");
        TreeNode? cloudTreeNode = WinFormsTestHelper.FindTreeNodeForServer(form.ConnectionTree.Nodes, cloudSqlElement);
        Assert.IsNotNull(cloudTreeNode);
        form.ConnectionTree.SelectedNode = cloudTreeNode;
        form.ToggleFavoriteForSelectedNode();

        using (QuickOpenOverlayForm overlay = new(form.SearchCatalog, form))
        {
            // Busca inicial vazia apresenta o favorito.
            Assert.HasCount(1, overlay.CurrentResults);
            Assert.AreEqual("SQL-CLOUD-01", overlay.CurrentResults[0].Entry.DisplayName);

            // Busca global entre múltiplas origens (RDG + Guacamole).
            overlay.PerformSearch("SQL");
            Assert.HasCount(3, overlay.CurrentResults);
            Assert.AreEqual(0, overlay.ResultsList.SelectedIndex);

            overlay.SelectNext();
            Assert.AreEqual(1, overlay.ResultsList.SelectedIndex);
            overlay.SelectNext(10);
            Assert.AreEqual(2, overlay.ResultsList.SelectedIndex);
            overlay.SelectPrevious();
            Assert.AreEqual(1, overlay.ResultsList.SelectedIndex);

            // Ação secundária (GoToSourceRequested) navega até a origem na árvore do MainForm.
            GlobalSearchEntry? navigatedEntry = null;
            overlay.GoToSourceRequested += entry =>
            {
                navigatedEntry = entry;
                form.ExecuteQuickOpenGoToSource(entry);
            };

            overlay.ExecuteSecondaryAction();
            Assert.IsNotNull(navigatedEntry);
            Assert.IsNotNull(form.ConnectionTree.SelectedNode);
            Assert.IsInstanceOfType<RdgNode>(form.ConnectionTree.SelectedNode.Tag);
            Assert.AreSame(navigatedEntry.ServerElement, ((RdgNode)form.ConnectionTree.SelectedNode.Tag!).Element);
        }

        // Hook StartHostConnectionOnQuickOpen = false impede conexão real ao disparar Enter no overlay aberto pelo MainForm.
        form.StartHostConnectionOnQuickOpen = false;
        QuickOpenOverlayForm liveOverlay = form.OpenQuickOpen();
        Assert.AreSame(liveOverlay, form.OpenQuickOpen());
        liveOverlay.PerformSearch("SQL-CLOUD-01");
        Assert.HasCount(1, liveOverlay.CurrentResults);
        liveOverlay.ExecutePrimaryAction();
        Assert.AreEqual(0, form.SessionTabs.TabPages.Count);
        liveOverlay.Dispose();

        // Conexão offline via hook explícito ExecuteQuickOpenConnectAsync (startHostConnection: false).
        GlobalSearchEntry cloudEntry = form.SearchCatalog.Search("SQL-CLOUD-01").Single().Entry;
        RdpSession? session = await form.ExecuteQuickOpenConnectAsync(
            cloudEntry,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.IsNotNull(session);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);
        Assert.AreSame(session.Page, form.SessionTabs.SelectedTab);
        Assert.AreEqual(guacPortal.Id, session.Context!.SourceId);

        // Execução repetida reutiliza a sessão existente.
        RdpSession? reused = await form.ExecuteQuickOpenConnectAsync(
            cloudEntry,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.AreSame(session, reused);
        Assert.AreEqual(1, form.SessionTabs.TabPages.Count);

        // Origem removida / inexistente retorna null sem prompt modal.
        Assert.IsTrue(form.CloseSource(guacPortal));
        RdpSession? missingResult = await form.ExecuteQuickOpenConnectAsync(
            cloudEntry,
            startHostConnection: false,
            showPromptOnError: false);
        Assert.IsNull(missingResult);
    }
}
