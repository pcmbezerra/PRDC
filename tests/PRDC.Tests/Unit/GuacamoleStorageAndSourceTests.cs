using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class GuacamoleStorageAndSourceTests
{
    [TestMethod]
    public async Task PortalManager_MultiplePortals_SaveListLoadAndDeleteAreStrictlyIsolated()
    {
        using IsolatedTestEnvironment env = new();

        Guid portalAId = Guid.NewGuid();
        Guid portalBId = Guid.NewGuid();

        GuacamolePortalMetadata metaA = new(portalAId, "Guac-A", "https://guac-a.example.invalid/guacamole/", DateTime.UtcNow);
        GuacamolePortalMetadata metaB = new(portalBId, "Guac-B", "https://guac-b.example.invalid/guacamole/", DateTime.UtcNow);

        GuacamoleCacheRoot cacheA = SyntheticDataFactory.CreateSampleGuacamoleCache(metaA.BaseUrl, "postgresql", 2);
        GuacamoleCacheRoot cacheB = SyntheticDataFactory.CreateSampleGuacamoleCache(metaB.BaseUrl, "mysql", 3);

        GuacamoleCacheSaveResult saveA = await GuacamolePortalManager.SavePortalAsync(metaA, cacheA);
        GuacamoleCacheSaveResult saveB = await GuacamolePortalManager.SavePortalAsync(metaB, cacheB);

        Assert.IsTrue(saveA.IsSuccess);
        Assert.IsTrue(saveB.IsSuccess);

        // Cria pastas sintéticas no diretório isolado do WebView2 para validar limpeza seletiva no DeletePortal
        string webViewDirA = WebView2EnvironmentPool.GetPortalUserDataFolderPath(portalAId);
        string webViewDirB = WebView2EnvironmentPool.GetPortalUserDataFolderPath(portalBId);
        Directory.CreateDirectory(webViewDirA);
        Directory.CreateDirectory(webViewDirB);
        File.WriteAllText(Path.Combine(webViewDirA, "marker.txt"), "portal-a");
        File.WriteAllText(Path.Combine(webViewDirB, "marker.txt"), "portal-b");

        IReadOnlyList<GuacamolePortalMetadata> listed = GuacamolePortalManager.ListPortals();
        Assert.HasCount(2, listed);
        Assert.IsTrue(listed.Any(p => p.Id == portalAId && p.DisplayName == "Guac-A"));
        Assert.IsTrue(listed.Any(p => p.Id == portalBId && p.DisplayName == "Guac-B"));

        GuacamolePortalMetadata? loadedMetaA = await GuacamolePortalManager.LoadMetadataAsync(portalAId);
        Assert.IsNotNull(loadedMetaA);
        Assert.AreEqual("Guac-A", loadedMetaA.DisplayName);

        // Remover portal A não deve afetar arquivos nem diretório WebView2 do portal B
        GuacamolePortalManager.DeletePortal(portalAId);

        Assert.IsFalse(Directory.Exists(GuacamolePortalManager.GetPortalDirectory(portalAId)));
        Assert.IsFalse(Directory.Exists(webViewDirA));
        Assert.IsTrue(Directory.Exists(GuacamolePortalManager.GetPortalDirectory(portalBId)));
        Assert.IsTrue(Directory.Exists(webViewDirB));

        IReadOnlyList<GuacamolePortalMetadata> remaining = GuacamolePortalManager.ListPortals();
        Assert.HasCount(1, remaining);
        Assert.AreEqual(portalBId, remaining[0].Id);
    }

    [TestMethod]
    public async Task InventoryCache_SaveOverwriteLoadAndNotFound_BehavesAtomicallyWithoutTempResiduals()
    {
        using IsolatedTestEnvironment env = new();
        string inventoryPath = Path.Combine(env.PortalsRootDirectory, "test-portal", "inventory.json");

        GuacamoleCacheLoadResult missing = await GuacamoleInventoryCache.LoadAsync(inventoryPath);
        Assert.IsFalse(missing.IsSuccess);
        Assert.AreEqual(GuacamoleCacheFailureKind.NotFound, missing.FailureKind);

        GuacamoleCacheRoot first = SyntheticDataFactory.CreateSampleGuacamoleCache(connectionCount: 1);
        GuacamoleCacheSaveResult save1 = await GuacamoleInventoryCache.SaveAsync(first, inventoryPath);
        Assert.IsTrue(save1.IsSuccess);

        GuacamoleCacheRoot second = SyntheticDataFactory.CreateSampleGuacamoleCache(connectionCount: 4);
        GuacamoleCacheSaveResult save2 = await GuacamoleInventoryCache.SaveAsync(second, inventoryPath);
        Assert.IsTrue(save2.IsSuccess);

        Assert.IsFalse(File.Exists(inventoryPath + ".tmp"));
        Assert.IsFalse(File.Exists(inventoryPath + ".bak"));

        GuacamoleCacheLoadResult loaded = await GuacamoleInventoryCache.LoadAsync(inventoryPath);
        Assert.IsTrue(loaded.IsSuccess);
        Assert.IsNotNull(loaded.CacheRoot);
        Assert.HasCount(4, loaded.CacheRoot.DataSources[0].RootGroup.ChildGroups![0].ChildConnections!);
    }

    [TestMethod]
    [DataRow("", nameof(GuacamoleCacheFailureKind.Corrupt), DisplayName = "EmptyInventory")]
    [DataRow("{ invalid json", nameof(GuacamoleCacheFailureKind.Corrupt), DisplayName = "MalformedJson")]
    [DataRow("[]", nameof(GuacamoleCacheFailureKind.Corrupt), DisplayName = "JsonArrayRoot")]
    [DataRow("""{"schemaVersion": 99, "baseUrl": "https://guac.example.invalid/guacamole/", "dataSources": []}""", nameof(GuacamoleCacheFailureKind.UnsupportedSchema), DisplayName = "UnsupportedFutureSchema")]
    public async Task InventoryCache_CorruptOrUnsupportedFile_RotatesAndReturnsExpectedFailure(
        string rawJson,
        string expectedFailureName)
    {
        GuacamoleCacheFailureKind expectedFailure = Enum.Parse<GuacamoleCacheFailureKind>(expectedFailureName);
        using IsolatedTestEnvironment env = new();
        string inventoryPath = Path.Combine(env.PortalsRootDirectory, "corrupt-test", "inventory.json");
        Directory.CreateDirectory(Path.GetDirectoryName(inventoryPath)!);
        File.WriteAllText(inventoryPath, rawJson);

        GuacamoleCacheLoadResult result = await GuacamoleInventoryCache.LoadAsync(inventoryPath);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(expectedFailure, result.FailureKind);
        Assert.IsNotNull(result.RotatedFilePath);
        Assert.IsTrue(File.Exists(result.RotatedFilePath));
        Assert.IsFalse(File.Exists(inventoryPath));
    }

    [TestMethod]
    public async Task InventoryCache_DefensiveLimits_RejectExcessiveDepthInvalidProtocolAndEmptyConnections()
    {
        using IsolatedTestEnvironment env = new();
        string inventoryPath = Path.Combine(env.PortalsRootDirectory, "limits", "inventory.json");

        // Profundidade 65 > MaxTreeDepth (64)
        GuacamoleCacheGroup deepest = new(
            "Level-65",
            [],
            [new GuacamoleCacheConnection("c1", "SRV-1", "203.0.113.1", "rdp")]);
        for (int depth = 64; depth >= 1; depth--)
        {
            deepest = new GuacamoleCacheGroup($"Level-{depth}", [deepest], []);
        }

        GuacamoleCacheRoot deepRoot = new(
            GuacamoleInventoryCache.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            [new GuacamoleCacheDataSource("postgresql", deepest)]);

        GuacamoleCacheSaveResult deepSave = await GuacamoleInventoryCache.SaveAsync(deepRoot, inventoryPath);
        Assert.IsFalse(deepSave.IsSuccess);
        Assert.AreEqual(GuacamoleCacheFailureKind.ValidationFailed, deepSave.FailureKind);

        // Protocolo não RDP
        GuacamoleCacheRoot sshRoot = new(
            GuacamoleInventoryCache.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            [
                new GuacamoleCacheDataSource(
                    "postgresql",
                    new GuacamoleCacheGroup("ROOT", [], [new GuacamoleCacheConnection("c2", "SSH-1", "203.0.113.2", "ssh")]))
            ]);

        GuacamoleCacheSaveResult sshSave = await GuacamoleInventoryCache.SaveAsync(sshRoot, inventoryPath);
        Assert.IsFalse(sshSave.IsSuccess);
        Assert.AreEqual(GuacamoleCacheFailureKind.ValidationFailed, sshSave.FailureKind);

        // Zero conexões
        GuacamoleCacheRoot emptyConnRoot = new(
            GuacamoleInventoryCache.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            [new GuacamoleCacheDataSource("postgresql", new GuacamoleCacheGroup("ROOT", [], []))]);

        GuacamoleCacheSaveResult emptySave = await GuacamoleInventoryCache.SaveAsync(emptyConnRoot, inventoryPath);
        Assert.IsFalse(emptySave.IsSuccess);
        Assert.AreEqual(GuacamoleCacheFailureKind.ValidationFailed, emptySave.FailureKind);
    }

    [TestMethod]
    public void MaterializeAndInventorySource_MultipleDataSources_CreatesHierarchyAndTracksDirtyState()
    {
        using IsolatedTestEnvironment env = new();

        GuacamoleCacheRoot multiDsCache = new(
            GuacamoleInventoryCache.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            [
                new GuacamoleCacheDataSource(
                    "z-ldap",
                    new GuacamoleCacheGroup("ROOT", [], [new GuacamoleCacheConnection("id-z", "LDAP-SRV", "203.0.113.10", "rdp")])),
                new GuacamoleCacheDataSource(
                    "a-pg",
                    new GuacamoleCacheGroup("ROOT", [], [new GuacamoleCacheConnection("id-a", "PG-SRV", "203.0.113.11", "rdp")]))
            ]);

        GuacamoleImportResult materialized = GuacamoleInventoryCache.Materialize(multiDsCache);
        Assert.AreEqual(2, materialized.GroupCount);
        Assert.AreEqual(2, materialized.ServerCount);
        Assert.HasCount(2, materialized.ConnectionReferences);

        Guid portalId = Guid.NewGuid();
        GuacamoleInventorySource source = GuacamoleInventorySource.FromImportResult(materialized, portalId, "Portal-Multi", portalId);

        Assert.AreEqual(ConnectionSourceKind.GuacamoleInventory, source.Kind);
        Assert.AreEqual("Portal-Multi", source.DisplayName);
        Assert.AreEqual(portalId, source.PortalId);
        Assert.IsFalse(source.IsDirty);
        Assert.AreEqual("a-pg", source.Roots[0].Children[0].Name);
        Assert.AreEqual("z-ldap", source.Roots[0].Children[1].Name);

        // Round-trip FromImportResult preserva os 2 dataSources
        GuacamoleCacheRoot rebuiltCache = GuacamoleInventoryCache.FromImportResult(materialized);
        Assert.HasCount(2, rebuiltCache.DataSources);

        // Dirty tracking + SaveAs exporta RDG
        int dirtyEvents = 0;
        source.DirtyChanged += (_, _) => dirtyEvents++;
        source.MarkModified();
        Assert.IsTrue(source.IsDirty);
        Assert.AreEqual(1, dirtyEvents);

        string exportPath = Path.Combine(env.RootDirectory, "exported-guac.rdg");
        source.SaveAs(exportPath);
        Assert.IsFalse(source.IsDirty);
        Assert.IsTrue(File.Exists(exportPath));

        // RemoveReferencesFor remove referências descendentes de um grupo
        RdgNode firstGroup = source.Roots[0].Children[0];
        source.RemoveReferencesFor(firstGroup.Element);
        Assert.HasCount(1, source.GuacamoleReferences);

        // CreateMissing
        GuacamoleInventorySource missing = GuacamoleInventorySource.CreateMissing(portalId, "Portal-Offline");
        Assert.IsTrue(missing.IsMissing);
        Assert.Contains("não encontrado", missing.DisplayName);
    }
}
