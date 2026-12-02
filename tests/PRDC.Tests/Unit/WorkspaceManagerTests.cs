using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class WorkspaceManagerTests
{
    [TestMethod]
    public void LoadWorkspace_WhenFileDoesNotExist_ReturnsNewValidWorkspace()
    {
        using IsolatedTestEnvironment env = new();

        LoadWorkspaceResult result = WorkspaceManager.LoadWorkspace();

        Assert.IsTrue(result.IsSuccess);
        Assert.IsFalse(result.IsCorrupted);
        Assert.IsFalse(result.IsRecoveryMode);
        Assert.AreEqual(WorkspaceManager.CurrentSchemaVersion, result.Workspace.SchemaVersion);
        Assert.AreNotEqual(Guid.Empty, result.Workspace.WorkspaceId);
        Assert.IsEmpty(result.Workspace.Sources);
        Assert.IsFalse(File.Exists(env.WorkspaceFilePath));
    }

    [TestMethod]
    public void SaveAndLoadWorkspace_FullDocument_PreservesSourcesLayoutActiveSourceFavoritesAndUnknownExtensions()
    {
        using IsolatedTestEnvironment env = new();

        Guid rdgSourceId = Guid.NewGuid();
        Guid portalId = Guid.NewGuid();
        Guid workspaceId = Guid.NewGuid();

        WorkspaceDocument doc = new()
        {
            WorkspaceId = workspaceId,
            Sources =
            [
                new WorkspaceSourceEntry
                {
                    Type = "RdgFile",
                    Id = rdgSourceId,
                    Path = Path.Combine(env.RootDirectory, "prod.rdg"),
                    DisplayName = "prod.rdg",
                    IsPinned = true
                },
                new WorkspaceSourceEntry
                {
                    Type = "GuacamolePortal",
                    Id = portalId,
                    PortalId = portalId,
                    DisplayName = "Guac-Lab"
                }
            ],
            Layout = new WorkspaceLayout
            {
                Window = new WindowBounds { X = 120, Y = 80, Width = 1440, Height = 900, IsMaximized = true },
                ConnectionPane = new ConnectionPaneLayout { IsVisible = true, Width = 280 },
                SplitterDistance = 280
            },
            State = new WorkspaceState
            {
                ActiveSourceId = portalId
            },
            Extensions = new Dictionary<string, object?>
            {
                ["customFuturePlugin"] = new { enabled = true, version = 3 }
            }
        };

        FavoriteEntry favorite = new()
        {
            FavoriteId = Guid.NewGuid(),
            SourceId = rdgSourceId,
            SourceType = "RdgFile",
            OriginalDisplayName = "SQL-PROD-01",
            CustomAlias = "Primary DB",
            OrderIndex = 0,
            Locator = new ServerLocator
            {
                SourcePath = doc.Sources[0].Path,
                NodePath = "/Database/SQL-PROD-01",
                HostName = "192.0.2.10",
                OriginalDisplayName = "SQL-PROD-01"
            }
        };
        FavoriteManager.ApplyToWorkspace(doc, [favorite]);

        WorkspaceManager.SaveWorkspace(doc);

        string workspaceDir = Path.GetDirectoryName(env.WorkspaceFilePath)!;
        Assert.IsEmpty(Directory.GetFiles(workspaceDir, "*.tmp.*"));

        LoadWorkspaceResult loaded = WorkspaceManager.LoadWorkspace();

        Assert.IsTrue(loaded.IsSuccess);
        Assert.IsFalse(loaded.IsCorrupted);
        Assert.IsFalse(loaded.IsRecoveryMode);
        Assert.AreEqual(workspaceId, loaded.Workspace.WorkspaceId);
        Assert.HasCount(2, loaded.Workspace.Sources);
        Assert.AreEqual("RdgFile", loaded.Workspace.Sources[0].Type);
        Assert.AreEqual(true, loaded.Workspace.Sources[0].IsPinned);
        Assert.AreEqual(portalId, loaded.Workspace.Sources[1].PortalId);
        Assert.AreEqual(portalId, loaded.Workspace.State.ActiveSourceId);
        Assert.AreEqual(1440, loaded.Workspace.Layout.Window?.Width);
        Assert.AreEqual(true, loaded.Workspace.Layout.Window?.IsMaximized);
        Assert.AreEqual(280, loaded.Workspace.Layout.ConnectionPane?.Width);
        Assert.AreEqual(280, loaded.Workspace.Layout.SplitterDistance);

        Assert.IsTrue(loaded.Workspace.Extensions.ContainsKey("customFuturePlugin"));
        JsonElement customExt = (JsonElement)loaded.Workspace.Extensions["customFuturePlugin"]!;
        Assert.IsTrue(customExt.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(3, customExt.GetProperty("version").GetInt32());

        List<FavoriteEntry> restoredFavorites = FavoriteManager.ExtractFromWorkspace(loaded.Workspace);
        Assert.HasCount(1, restoredFavorites);
        Assert.AreEqual(favorite.FavoriteId, restoredFavorites[0].FavoriteId);
        Assert.AreEqual("Primary DB", restoredFavorites[0].CustomAlias);
        Assert.AreEqual("/Database/SQL-PROD-01", restoredFavorites[0].Locator.NodePath);
    }

    [TestMethod]
    public void SaveWorkspace_OverwriteExistingFile_ReplacesContentWithoutResidualTempFiles()
    {
        using IsolatedTestEnvironment env = new();

        WorkspaceDocument first = new() { WorkspaceId = Guid.NewGuid() };
        first.State.ActiveSourceId = Guid.NewGuid();
        WorkspaceManager.SaveWorkspace(first);

        Guid secondActiveId = Guid.NewGuid();
        first.State.ActiveSourceId = secondActiveId;
        WorkspaceManager.SaveWorkspace(first);

        string workspaceDir = Path.GetDirectoryName(env.WorkspaceFilePath)!;
        Assert.IsEmpty(Directory.GetFiles(workspaceDir, "*.tmp.*"));

        LoadWorkspaceResult reloaded = WorkspaceManager.LoadWorkspace();
        Assert.IsTrue(reloaded.IsSuccess);
        Assert.AreEqual(secondActiveId, reloaded.Workspace.State.ActiveSourceId);
    }

    [TestMethod]
    [DataRow("", DisplayName = "EmptyFile")]
    [DataRow("   \r\n\t ", DisplayName = "WhitespaceOnly")]
    [DataRow("{ \"schemaVersion\": 1, \"sources\": [", DisplayName = "TruncatedJson")]
    [DataRow("not valid json at all", DisplayName = "InvalidJson")]
    [DataRow("null", DisplayName = "JsonNullLiteral")]
    public void LoadWorkspace_CorruptedOrEmptyContent_QuarantinesFileAndReturnsFallback(string rawContent)
    {
        using IsolatedTestEnvironment env = new();
        File.WriteAllText(env.WorkspaceFilePath, rawContent);

        LoadWorkspaceResult result = WorkspaceManager.LoadWorkspace();

        Assert.IsFalse(result.IsSuccess);
        Assert.IsTrue(result.IsCorrupted);
        Assert.IsFalse(result.IsRecoveryMode);
        Assert.IsNotNull(result.CorruptedBackupPath);
        Assert.IsTrue(File.Exists(result.CorruptedBackupPath));
        Assert.IsFalse(File.Exists(env.WorkspaceFilePath));
        Assert.AreEqual(rawContent, File.ReadAllText(result.CorruptedBackupPath));
        Assert.AreEqual(WorkspaceManager.CurrentSchemaVersion, result.Workspace.SchemaVersion);
    }

    [TestMethod]
    public void LoadWorkspace_FutureSchemaVersion_EntersRecoveryModeAndBlocksOverwrite()
    {
        using IsolatedTestEnvironment env = new();

        string futureJson = """
            {
              "schemaVersion": 99,
              "workspaceId": "11111111-1111-1111-1111-111111111111",
              "sources": [],
              "extensions": { "futureFeature": "keep-intact" }
            }
            """;
        File.WriteAllText(env.WorkspaceFilePath, futureJson);

        LoadWorkspaceResult result = WorkspaceManager.LoadWorkspace();

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(result.IsRecoveryMode);
        Assert.IsTrue(result.Workspace.IsRecoveryMode);
        Assert.AreEqual(99, result.Workspace.SchemaVersion);

        result.Workspace.Sources.Add(new WorkspaceSourceEntry { Type = "RdgFile", Path = "C:\\should-not-write.rdg" });
        WorkspaceManager.SaveWorkspace(result.Workspace);

        string diskAfterSave = File.ReadAllText(env.WorkspaceFilePath);
        Assert.AreEqual(futureJson, diskAfterSave);
    }

    [TestMethod]
    public void LoadWorkspace_EmptyWorkspaceIdInJson_GeneratesNonEmptyGuid()
    {
        using IsolatedTestEnvironment env = new();
        File.WriteAllText(env.WorkspaceFilePath, """{ "schemaVersion": 1, "workspaceId": "00000000-0000-0000-0000-000000000000" }""");

        LoadWorkspaceResult result = WorkspaceManager.LoadWorkspace();

        Assert.IsTrue(result.IsSuccess);
        Assert.AreNotEqual(Guid.Empty, result.Workspace.WorkspaceId);
    }
}
