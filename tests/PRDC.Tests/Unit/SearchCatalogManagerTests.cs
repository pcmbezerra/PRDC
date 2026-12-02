using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class SearchCatalogManagerTests
{
    [TestMethod]
    public void BuildIndexRebuildRemoveAndClear_MaintainsAccuratePartitionedCount()
    {
        using IsolatedTestEnvironment env = new();

        RdgFileSource rdgA = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "a.rdg",
            doc =>
            {
                RdgNode g = doc.AddGroup(doc.Roots[0], "DB");
                doc.AddServer(g, "SQL-01", "192.0.2.1");
                doc.AddServer(g, "SQL-02", "192.0.2.2");
            });

        GuacamoleInventorySource guacB = SyntheticDataFactory.CreateGuacamoleSource(
            Guid.NewGuid(),
            "Guac-B",
            connectionCount: 3);

        SearchCatalogManager catalog = new();
        catalog.BuildCatalog([rdgA]);
        Assert.AreEqual(2, catalog.Count);

        catalog.IndexSource(guacB);
        Assert.AreEqual(5, catalog.Count);

        // Reconstrução de origem substitui partição sem duplicar entradas
        rdgA.Document.AddServer(rdgA.Roots[0], "SQL-03", "192.0.2.3");
        catalog.RebuildSource(rdgA);
        Assert.AreEqual(6, catalog.Count);

        catalog.RemoveSource(guacB.Id);
        Assert.AreEqual(3, catalog.Count);
        Assert.IsEmpty(catalog.Search("GUAC-RDP"));

        catalog.Clear();
        Assert.AreEqual(0, catalog.Count);
        Assert.IsEmpty(catalog.EnumerateEntries());
    }

    [TestMethod]
    public void Search_RankingMultiTermTopKAndEmptyQuery_FollowsRelevanceContract()
    {
        using IsolatedTestEnvironment env = new();

        RdgFileSource source = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "ranking.rdg",
            doc =>
            {
                RdgNode prod = doc.AddGroup(doc.Roots[0], "Prod");
                doc.AddServer(prod, "sql", "192.0.2.10");               // Match exato
                doc.AddServer(prod, "sql-primary", "192.0.2.11");       // Prefixo
                doc.AddServer(prod, "cluster-sql-node", "192.0.2.12");  // Substring
                doc.AddServer(prod, "reporting-01", "192.0.2.13");      // Favorito com alias
            });

        XElement favElem = SyntheticDataFactory.FindServerElementByDisplayName(source.Document, "reporting-01");
        FavoriteManager favorites = new();
        FavoriteEntry fav = favorites.AddFavorite(source, favElem, "sql-fav-alias");

        SearchCatalogManager catalog = new();
        catalog.BuildCatalog([source], favorites);
        Assert.AreEqual(1, catalog.FavoritesCount);

        // Consulta vazia retorna apenas favoritos ordenados
        IReadOnlyList<GlobalSearchResult> emptyResults = catalog.Search("   ", limit: 10);
        Assert.HasCount(1, emptyResults);
        Assert.AreEqual("sql-fav-alias", emptyResults[0].Entry.DisplayName);

        // Prioridade: Favorito (+10000) > Exato (+1000) > Prefixo (+600) > Substring (+400)
        IReadOnlyList<GlobalSearchResult> ranked = catalog.Search("SQL", limit: 10);
        Assert.HasCount(4, ranked);
        Assert.AreEqual("sql-fav-alias", ranked[0].Entry.DisplayName);
        Assert.AreEqual("sql", ranked[1].Entry.DisplayName);
        Assert.AreEqual("sql-primary", ranked[2].Entry.DisplayName);
        Assert.AreEqual("cluster-sql-node", ranked[3].Entry.DisplayName);
        Assert.IsTrue(ranked[0].Score > ranked[1].Score);
        Assert.IsTrue(ranked[1].Score > ranked[2].Score);
        Assert.IsTrue(ranked[2].Score > ranked[3].Score);

        // Top-K limita resultados mantendo os melhores
        IReadOnlyList<GlobalSearchResult> top2 = catalog.Search("sql", limit: 2);
        Assert.HasCount(2, top2);
        Assert.AreEqual("sql-fav-alias", top2[0].Entry.DisplayName);
        Assert.AreEqual("sql", top2[1].Entry.DisplayName);

        // Busca multitermo (AND lógico) com espaços extras e case-insensitive
        IReadOnlyList<GlobalSearchResult> multiTerm = catalog.Search("  prod   192.0.2.11  ", limit: 10);
        Assert.HasCount(1, multiTerm);
        Assert.AreEqual("sql-primary", multiTerm[0].Entry.DisplayName);

        // Sem resultados
        Assert.IsEmpty(catalog.Search("inexistente-xyz-999"));

        // Remoção incremental de favorito atualiza catálogo em O(1)
        catalog.UpdateFavorite(fav, isRemoved: true);
        Assert.AreEqual(0, catalog.FavoritesCount);
        Assert.IsEmpty(catalog.Search(string.Empty));
    }

    [TestMethod]
    public void Search_HomonymousServersAcrossDistinctSources_RemainIsolatedAndDeterministicallyOrdered()
    {
        using IsolatedTestEnvironment env = new();

        RdgFileSource sourceZ = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "zeta.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "CORE-DB", "192.0.2.10"));

        RdgFileSource sourceA = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "alpha.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "CORE-DB", "192.0.2.10"));

        SearchCatalogManager catalog = new();
        catalog.BuildCatalog([sourceZ, sourceA]);

        Assert.AreEqual(2, catalog.Count);

        IReadOnlyList<GlobalSearchResult> results = catalog.Search("CORE-DB", limit: 10);
        Assert.HasCount(2, results);
        Assert.AreNotEqual(results[0].Entry.EntryKey, results[1].Entry.EntryKey);
        Assert.AreEqual("alpha.rdg", results[0].Entry.SourceDisplayName);
        Assert.AreEqual("zeta.rdg", results[1].Entry.SourceDisplayName);
    }

    [TestMethod]
    public void Search_With20000SyntheticConnections_PreservesFunctionalIntegrityTopKAndFavoritePriority()
    {
        const int totalConnections = 20_000;
        const int sourceCount = 4;

        IReadOnlyList<IConnectionSource> sources = SyntheticDataFactory.CreateLargeSyntheticSources(totalConnections, sourceCount);

        // Favoritar um servidor específico no meio do catálogo
        RdgFileSource targetSource = (RdgFileSource)sources[2];
        XElement favServerElem = targetSource.Roots[0].Children[0].Children[0].Element;
        string favServerName = RdgNode.Create(favServerElem)!.Name;

        FavoriteManager favorites = new();
        favorites.AddFavorite(targetSource, favServerElem, "Critical-DB-Alias");

        SearchCatalogManager catalog = new();
        catalog.BuildCatalog(sources, favorites);

        Assert.AreEqual(totalConnections, catalog.Count);
        Assert.AreEqual(1, catalog.FavoritesCount);

        // 1. Busca exata por servidor específico entre 20.000
        IReadOnlyList<GlobalSearchResult> exact = catalog.Search("SQL-SRV-15000", limit: 10);
        Assert.HasCount(1, exact);
        Assert.AreEqual("SQL-SRV-15000", exact[0].Entry.DisplayName);

        // 2. Top-K respeita limite estrito em consulta ampla
        IReadOnlyList<GlobalSearchResult> broad = catalog.Search("Prod SQL", limit: 20);
        Assert.HasCount(20, broad);
        Assert.IsTrue(broad.All(r => r.Entry.NormalizedSearchTarget.Contains("prod", StringComparison.Ordinal)
            && r.Entry.NormalizedSearchTarget.Contains("sql", StringComparison.Ordinal)));

        // 3. Favorito flutua ao topo mesmo em consulta ampla pelo termo do nome original
        IReadOnlyList<GlobalSearchResult> favSearch = catalog.Search(favServerName, limit: 10);
        Assert.IsGreaterThanOrEqualTo(1, favSearch.Count);
        Assert.IsTrue(favSearch[0].Entry.IsFavorite);
        Assert.AreEqual("Critical-DB-Alias", favSearch[0].Entry.DisplayName);

        // 4. Remoção de uma origem remove exatamente 5.000 entradas
        catalog.RemoveSource(sources[0].Id);
        Assert.AreEqual(totalConnections - (totalConnections / sourceCount), catalog.Count);
    }
}
