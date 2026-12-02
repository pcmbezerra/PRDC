using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class IsolatedTestEnvironmentTests
{
    [TestMethod]
    public void Dispose_CalledMultipleTimes_IsIdempotentAndRemovesTempDirectory()
    {
        string tempRoot;
        string defaultWorkspace = WorkspaceManager.DefaultWorkspaceFilePath;
        string defaultPortals = GuacamolePortalManager.DefaultPortalsRootDirectory;
        string defaultWebView2 = WebView2EnvironmentPool.DefaultPortalsUserDataRootDirectory;

        IsolatedTestEnvironment env = new();
        tempRoot = env.RootDirectory;

        Assert.IsTrue(Directory.Exists(tempRoot));
        Assert.AreEqual(env.WorkspaceFilePath, WorkspaceManager.WorkspaceFilePath);
        Assert.AreEqual(env.PortalsRootDirectory, GuacamolePortalManager.PortalsRootDirectory);
        Assert.AreEqual(env.WebView2PortalsDirectory, WebView2EnvironmentPool.PortalsUserDataRootDirectory);

        env.Dispose();
        env.Dispose();

        Assert.IsFalse(Directory.Exists(tempRoot));
        Assert.AreEqual(defaultWorkspace, WorkspaceManager.WorkspaceFilePath);
        Assert.AreEqual(defaultPortals, GuacamolePortalManager.PortalsRootDirectory);
        Assert.AreEqual(defaultWebView2, WebView2EnvironmentPool.PortalsUserDataRootDirectory);
    }

    [TestMethod]
    public void UsingBlock_WhenExceptionOccursInsideTest_StillCleansDirectoryAndResetsHooks()
    {
        string tempRoot = string.Empty;

        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using IsolatedTestEnvironment env = new();
            tempRoot = env.RootDirectory;
            File.WriteAllText(Path.Combine(env.RootDirectory, "probe.txt"), "synthetic");
            throw new InvalidOperationException("Falha simulada no teste.");
        });

        Assert.IsFalse(string.IsNullOrEmpty(tempRoot));
        Assert.IsFalse(Directory.Exists(tempRoot));
        Assert.AreEqual(WorkspaceManager.DefaultWorkspaceFilePath, WorkspaceManager.WorkspaceFilePath);
        Assert.AreEqual(GuacamolePortalManager.DefaultPortalsRootDirectory, GuacamolePortalManager.PortalsRootDirectory);
        Assert.AreEqual(WebView2EnvironmentPool.DefaultPortalsUserDataRootDirectory, WebView2EnvironmentPool.PortalsUserDataRootDirectory);
    }

    [TestMethod]
    public void TwoInstances_UseDistinctTempDirectories()
    {
        string root1;
        string root2;

        using (IsolatedTestEnvironment env1 = new())
        {
            root1 = env1.RootDirectory;
        }

        using (IsolatedTestEnvironment env2 = new())
        {
            root2 = env2.RootDirectory;
        }

        Assert.AreNotEqual(root1, root2);
        Assert.IsFalse(Directory.Exists(root1));
        Assert.IsFalse(Directory.Exists(root2));
    }
}
