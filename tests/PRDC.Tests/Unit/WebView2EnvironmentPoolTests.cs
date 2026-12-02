using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class WebView2EnvironmentPoolTests
{
    [TestMethod]
    public void PortalUserDataPaths_SegregateByPortalIdAndRespectOverrideAndReset()
    {
        string defaultRoot = WebView2EnvironmentPool.DefaultPortalsUserDataRootDirectory;
        Guid portalA = Guid.NewGuid();
        Guid portalB = Guid.NewGuid();

        using (IsolatedTestEnvironment env = new())
        {
            Assert.AreEqual(env.WebView2PortalsDirectory, WebView2EnvironmentPool.PortalsUserDataRootDirectory);

            string pathA = WebView2EnvironmentPool.GetPortalUserDataFolderPath(portalA);
            string pathB = WebView2EnvironmentPool.GetPortalUserDataFolderPath(portalB);

            Assert.AreNotEqual(pathA, pathB);
            Assert.AreEqual(Path.Combine(env.WebView2PortalsDirectory, portalA.ToString("N")), pathA);
            Assert.AreEqual(Path.Combine(env.WebView2PortalsDirectory, portalB.ToString("N")), pathB);
        }

        Assert.AreEqual(defaultRoot, WebView2EnvironmentPool.PortalsUserDataRootDirectory);
    }

    [TestMethod]
    public void DeletePortalUserDataFolder_RemovesOnlyTargetPortalAndPreservesSiblingPortals()
    {
        using IsolatedTestEnvironment env = new();

        Guid portalA = Guid.NewGuid();
        Guid portalB = Guid.NewGuid();

        string dirA = WebView2EnvironmentPool.GetPortalUserDataFolderPath(portalA);
        string dirB = WebView2EnvironmentPool.GetPortalUserDataFolderPath(portalB);
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllText(Path.Combine(dirA, "dummy.dat"), "a");
        File.WriteAllText(Path.Combine(dirB, "dummy.dat"), "b");

        WebView2EnvironmentPool.DeletePortalUserDataFolder(portalA);

        Assert.IsFalse(Directory.Exists(dirA));
        Assert.IsTrue(Directory.Exists(dirB));
        Assert.IsTrue(File.Exists(Path.Combine(dirB, "dummy.dat")));

        // Deleção de pasta inexistente e ClearPool são idempotentes em memória sem inicializar Runtime
        WebView2EnvironmentPool.DeletePortalUserDataFolder(Guid.NewGuid());
        WebView2EnvironmentPool.ClearPool();
        WebView2EnvironmentPool.ClearPool();
    }
}
