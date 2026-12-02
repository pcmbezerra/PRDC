using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

[assembly: DoNotParallelize]

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class FoundationTests
{
    [TestMethod]
    public void WorkspaceAndRdg_IsolatedRoundTrip_PreservesDataAndResetsHooks()
    {
        string tempRoot;
        string expectedDefaultWorkspace = WorkspaceManager.DefaultWorkspaceFilePath;
        string expectedDefaultPortals = GuacamolePortalManager.DefaultPortalsRootDirectory;
        string expectedDefaultWebView2 = WebView2EnvironmentPool.DefaultPortalsUserDataRootDirectory;

        using (IsolatedTestEnvironment env = new())
        {
            tempRoot = env.RootDirectory;

            Assert.AreEqual(env.WorkspaceFilePath, WorkspaceManager.WorkspaceFilePath);
            Assert.AreEqual(env.PortalsRootDirectory, GuacamolePortalManager.PortalsRootDirectory);
            Assert.AreEqual(env.WebView2PortalsDirectory, WebView2EnvironmentPool.PortalsUserDataRootDirectory);

            string rdgPath = Path.Combine(env.RootDirectory, "sample.rdg");
            RdgDocument rdg = RdgDocument.CreateNew();
            RdgNode group = rdg.AddGroup(rdg.Roots[0], "Database");
            rdg.AddServer(group, "SQL-LAB-01", "192.0.2.10");
            Assert.IsTrue(rdg.IsDirty);
            rdg.Save(rdgPath);
            Assert.IsFalse(rdg.IsDirty);

            WorkspaceDocument workspace = new()
            {
                WorkspaceId = Guid.NewGuid(),
                Sources =
                [
                    new WorkspaceSourceEntry
                    {
                        Type = "RdgFile",
                        Id = Guid.NewGuid(),
                        Path = rdgPath,
                        DisplayName = "sample.rdg"
                    }
                ]
            };

            WorkspaceManager.SaveWorkspace(workspace);
            Assert.IsTrue(File.Exists(env.WorkspaceFilePath));

            string[] leftoverTmp = Directory.GetFiles(Path.GetDirectoryName(env.WorkspaceFilePath)!, "*.tmp.*");
            Assert.IsEmpty(leftoverTmp);

            LoadWorkspaceResult loaded = WorkspaceManager.LoadWorkspace();
            Assert.IsTrue(loaded.IsSuccess);
            Assert.AreEqual(workspace.WorkspaceId, loaded.Workspace.WorkspaceId);
            Assert.HasCount(1, loaded.Workspace.Sources);
            Assert.AreEqual(rdgPath, loaded.Workspace.Sources[0].Path);

            RdgDocument reloadedRdg = RdgDocument.Load(rdgPath);
            Assert.HasCount(1, reloadedRdg.Roots);
            Assert.AreEqual("Database", reloadedRdg.Roots[0].Children[0].Name);
            Assert.AreEqual("SQL-LAB-01", reloadedRdg.Roots[0].Children[0].Children[0].Name);
        }

        Assert.IsFalse(Directory.Exists(tempRoot));
        Assert.AreEqual(expectedDefaultWorkspace, WorkspaceManager.WorkspaceFilePath);
        Assert.AreEqual(expectedDefaultPortals, GuacamolePortalManager.PortalsRootDirectory);
        Assert.AreEqual(expectedDefaultWebView2, WebView2EnvironmentPool.PortalsUserDataRootDirectory);
    }
}
