using System;
using System.Collections.Generic;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class FavoriteManagerAndLocatorTests
{
    [TestMethod]
    public void ServerLocator_BuildNodePath_ReflectsNestedGroupHierarchy()
    {
        RdgDocument doc = SyntheticDataFactory.CreateSampleRdgDocument();
        XElement sql01 = SyntheticDataFactory.FindServerElementByDisplayName(doc, "SQL-PROD-01");

        string nodePath = ServerLocator.BuildNodePath(sql01);

        Assert.AreEqual("/Database/SQLServer/SQL-PROD-01", nodePath);
    }

    [TestMethod]
    public void AddRenameReorderRemove_NormalizesOrderIndexesAndPreventsDuplicates()
    {
        using IsolatedTestEnvironment env = new();
        RdgFileSource source = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "fav-test.rdg",
            doc =>
            {
                RdgNode g = doc.AddGroup(doc.Roots[0], "DB");
                doc.AddServer(g, "SQL-01", "192.0.2.1");
                doc.AddServer(g, "SQL-02", "192.0.2.2");
                doc.AddServer(g, "SQL-03", "192.0.2.3");
            });

        XElement s1 = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SQL-01");
        XElement s2 = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SQL-02");
        XElement s3 = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SQL-03");

        FavoriteManager manager = new();
        FavoriteEntry f1 = manager.AddFavorite(source, s1);
        FavoriteEntry f2 = manager.AddFavorite(source, s2, "Banco Secundário");
        FavoriteEntry f3 = manager.AddFavorite(source, s3);

        // Duplicidade no mesmo servidor deve retornar o existente e atualizar alias se informado
        FavoriteEntry dup = manager.AddFavorite(source, s1, "Banco Principal");
        Assert.AreEqual(f1.FavoriteId, dup.FavoriteId);
        Assert.AreEqual("Banco Principal", f1.EffectiveDisplayName);
        Assert.HasCount(3, manager.Favorites);

        // Renomeação para vazio remove custom alias
        Assert.IsTrue(manager.RenameFavorite(f2.FavoriteId, "   "));
        Assert.IsNull(f2.CustomAlias);
        Assert.AreEqual("SQL-02", f2.EffectiveDisplayName);

        // Reordenação e normalização
        Assert.IsTrue(manager.ReorderFavorite(f3.FavoriteId, 0));
        Assert.AreEqual(f3.FavoriteId, manager.Favorites[0].FavoriteId);
        Assert.AreEqual(0, manager.Favorites[0].OrderIndex);
        Assert.AreEqual(1, manager.Favorites[1].OrderIndex);
        Assert.AreEqual(2, manager.Favorites[2].OrderIndex);

        // Remoção normaliza índices
        Assert.IsTrue(manager.RemoveFavorite(f1.FavoriteId));
        Assert.IsFalse(manager.RemoveFavorite(Guid.NewGuid()));
        Assert.HasCount(2, manager.Favorites);
        Assert.AreEqual(0, manager.Favorites[0].OrderIndex);
        Assert.AreEqual(1, manager.Favorites[1].OrderIndex);
    }

    [TestMethod]
    public void ResolveFavorite_RdgPrimaryAndHeuristicFallback_UpdatesNodePathAfterGroupMove()
    {
        using IsolatedTestEnvironment env = new();
        RdgFileSource source = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "fallback.rdg",
            doc =>
            {
                RdgNode g1 = doc.AddGroup(doc.Roots[0], "OldGroup");
                doc.AddServer(g1, "SQL-MOVE", "192.0.2.44");
                doc.AddGroup(doc.Roots[0], "NewGroup");
            });

        XElement serverElem = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SQL-MOVE");
        FavoriteManager manager = new();
        FavoriteEntry fav = manager.AddFavorite(source, serverElem);

        // 1. Resolução primária por NodePath
        FavoriteResolutionResult primary = manager.ResolveFavorite(fav, [source]);
        Assert.IsTrue(primary.IsValid);
        Assert.IsFalse(primary.IsFallbackMatch);
        Assert.AreSame(serverElem, primary.ServerElement);

        // 2. Simula movimentação do servidor para outro grupo
        RdgNode newGroup = source.Roots[0].Children[1];
        serverElem.Remove();
        newGroup.Element.Add(serverElem);

        FavoriteResolutionResult fallback = manager.ResolveFavorite(fav, [source]);
        Assert.IsTrue(fallback.IsValid);
        Assert.IsTrue(fallback.IsFallbackMatch);
        Assert.AreSame(serverElem, fallback.ServerElement);
        Assert.AreEqual("/NewGroup/SQL-MOVE", fav.Locator.NodePath);
    }

    [TestMethod]
    public void ResolveFavorite_GuacamolePrimaryAndFallback_AndOrphanDetection()
    {
        Guid portalId = Guid.NewGuid();
        GuacamoleInventorySource guacSource = SyntheticDataFactory.CreateGuacamoleSource(portalId, "Guac-Prod", connectionCount: 2);
        XElement targetElem = SyntheticDataFactory.FindServerElementByDisplayName(guacSource.Document, "GUAC-RDP-01");

        FavoriteManager manager = new();
        FavoriteEntry fav = manager.AddFavorite(guacSource, targetElem);

        FavoriteResolutionResult valid = manager.ResolveFavorite(fav, [guacSource]);
        Assert.IsTrue(valid.IsValid);
        Assert.IsFalse(valid.IsFallbackMatch);
        Assert.AreSame(targetElem, valid.ServerElement);

        // Fallback por DisplayName quando ConnectionIdentifier muda no portal
        fav.Locator.ConnectionIdentifier = "changed-id-999";
        FavoriteResolutionResult fallback = manager.ResolveFavorite(fav, [guacSource]);
        Assert.IsTrue(fallback.IsValid);
        Assert.IsTrue(fallback.IsFallbackMatch);

        // Origem ausente
        FavoriteResolutionResult missingSource = manager.ResolveFavorite(fav, Array.Empty<IConnectionSource>());
        Assert.AreEqual(FavoriteOrphanStatus.MissingSource, missingSource.Status);
        Assert.IsFalse(missingSource.IsValid);

        // Nó ausente (referência removida do portal)
        guacSource.RemoveReferencesFor(targetElem);
        FavoriteResolutionResult missingNode = manager.ResolveFavorite(fav, [guacSource]);
        Assert.AreEqual(FavoriteOrphanStatus.MissingNode, missingNode.Status);
        Assert.HasCount(1, manager.DetectOrphanFavorites([guacSource]));
    }

    [TestMethod]
    public void HomonymousServers_InDistinctSavedRdgSources_ResolveStrictlyToTheirOrigin()
    {
        using IsolatedTestEnvironment env = new();

        RdgFileSource sourceA = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "origin-a.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "SQL-01", "192.0.2.10"));

        RdgFileSource sourceB = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "origin-b.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "SQL-01", "192.0.2.10"));

        XElement elemA = SyntheticDataFactory.FindServerElementByDisplayName(sourceA.Document, "SQL-01");
        XElement elemB = SyntheticDataFactory.FindServerElementByDisplayName(sourceB.Document, "SQL-01");

        FavoriteManager manager = new();
        FavoriteEntry favA = manager.AddFavorite(sourceA, elemA, "SQL-01 Origem A");
        FavoriteEntry favB = manager.AddFavorite(sourceB, elemB, "SQL-01 Origem B");

        Assert.AreNotEqual(favA.FavoriteId, favB.FavoriteId);
        Assert.HasCount(2, manager.Favorites);

        IReadOnlyList<IConnectionSource> allSources = [sourceA, sourceB];
        FavoriteResolutionResult resA = manager.ResolveFavorite(favA, allSources);
        FavoriteResolutionResult resB = manager.ResolveFavorite(favB, allSources);

        Assert.AreSame(sourceA, resA.Source);
        Assert.AreSame(elemA, resA.ServerElement);
        Assert.AreSame(sourceB, resB.Source);
        Assert.AreSame(elemB, resB.ServerElement);

        // Remover origem A não deve resolver favA na origem B
        FavoriteResolutionResult resAWithoutOriginA = manager.ResolveFavorite(favA, [sourceB]);
        Assert.AreEqual(FavoriteOrphanStatus.MissingSource, resAWithoutOriginA.Status);
    }

    [TestMethod]
    public void HomonymousServers_InDistinctUnsavedRdgSources_ShouldNotCollideAsDuplicate()
    {
        RdgFileSource unsavedA = RdgFileSource.CreateNew("Sem título 1");
        unsavedA.Document.AddServer(unsavedA.Document.AddGroup(unsavedA.Roots[0], "DB"), "SQL-01", "192.0.2.10");

        RdgFileSource unsavedB = RdgFileSource.CreateNew("Sem título 2");
        unsavedB.Document.AddServer(unsavedB.Document.AddGroup(unsavedB.Roots[0], "DB"), "SQL-01", "192.0.2.10");

        XElement elemA = SyntheticDataFactory.FindServerElementByDisplayName(unsavedA.Document, "SQL-01");
        XElement elemB = SyntheticDataFactory.FindServerElementByDisplayName(unsavedB.Document, "SQL-01");

        FavoriteManager manager = new();
        FavoriteEntry favA = manager.AddFavorite(unsavedA, elemA);
        FavoriteEntry favB = manager.AddFavorite(unsavedB, elemB);

        Assert.AreNotEqual(unsavedA.Id, unsavedB.Id);
        Assert.AreNotEqual(favA.FavoriteId, favB.FavoriteId);
        Assert.HasCount(2, manager.Favorites);
        Assert.AreEqual(unsavedB.Id, favB.SourceId);

        // Na mesma origem não salva, adicionar novamente o mesmo servidor deve continuar deduplicando por SourceId
        FavoriteEntry dupInA = manager.AddFavorite(unsavedA, elemA, "Alias-A");
        Assert.AreEqual(favA.FavoriteId, dupInA.FavoriteId);
        Assert.AreEqual("Alias-A", favA.EffectiveDisplayName);
        Assert.HasCount(2, manager.Favorites);
    }

    [TestMethod]
    public void AddFavorite_SameSavedFileReloadedWithDifferentSourceId_DeduplicatesBySourcePath()
    {
        using IsolatedTestEnvironment env = new();
        RdgFileSource initialLoad = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "reloaded.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "SQL-01", "192.0.2.50"),
            sourceId: Guid.NewGuid());

        RdgFileSource secondLoadNewId = RdgFileSource.Load(initialLoad.FilePath!, Guid.NewGuid());

        XElement elem1 = SyntheticDataFactory.FindServerElementByDisplayName(initialLoad.Document, "SQL-01");
        XElement elem2 = SyntheticDataFactory.FindServerElementByDisplayName(secondLoadNewId.Document, "SQL-01");

        FavoriteManager manager = new();
        FavoriteEntry first = manager.AddFavorite(initialLoad, elem1);
        FavoriteEntry second = manager.AddFavorite(secondLoadNewId, elem2, "Reloaded Alias");

        Assert.AreNotEqual(initialLoad.Id, secondLoadNewId.Id);
        Assert.AreEqual(first.FavoriteId, second.FavoriteId);
        Assert.AreEqual("Reloaded Alias", first.EffectiveDisplayName);
        Assert.HasCount(1, manager.Favorites);
    }

    [TestMethod]
    public void PersistenceRoundTrip_ViaWorkspaceExtensions_RestoresOrderAndLocators()
    {
        using IsolatedTestEnvironment env = new();
        RdgFileSource source = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "persist-fav.rdg",
            doc =>
            {
                RdgNode g = doc.AddGroup(doc.Roots[0], "Infra");
                doc.AddServer(g, "SRV-A", "192.0.2.1");
                doc.AddServer(g, "SRV-B", "192.0.2.2");
            });

        FavoriteManager manager = new();
        manager.AddFavorite(source, SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SRV-A"), "Alpha");
        FavoriteEntry second = manager.AddFavorite(source, SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "SRV-B"), "Beta");
        manager.ReorderFavorite(second.FavoriteId, 0);

        WorkspaceDocument ws = new();
        FavoriteManager.ApplyToWorkspace(ws, manager.Favorites);
        WorkspaceManager.SaveWorkspace(ws);

        LoadWorkspaceResult reloadedWs = WorkspaceManager.LoadWorkspace();
        List<FavoriteEntry> restoredList = FavoriteManager.ExtractFromWorkspace(reloadedWs.Workspace);
        FavoriteManager restoredManager = new(restoredList);

        Assert.HasCount(2, restoredManager.Favorites);
        Assert.AreEqual("Beta", restoredManager.Favorites[0].EffectiveDisplayName);
        Assert.AreEqual(0, restoredManager.Favorites[0].OrderIndex);
        Assert.AreEqual("Alpha", restoredManager.Favorites[1].EffectiveDisplayName);
        Assert.AreEqual(1, restoredManager.Favorites[1].OrderIndex);
    }
}
