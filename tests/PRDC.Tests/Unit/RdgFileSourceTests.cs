using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class RdgFileSourceTests
{
    [TestMethod]
    public void MultiRdgSources_MaintainDistinctIdsAndIsolatedDocuments()
    {
        using IsolatedTestEnvironment env = new();

        RdgFileSource sourceA = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "site-a.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "SQL-01", "192.0.2.10"));

        RdgFileSource sourceB = SyntheticDataFactory.CreateSavedRdgFileSource(
            env.RootDirectory,
            "site-b.rdg",
            doc => doc.AddServer(doc.AddGroup(doc.Roots[0], "DB"), "SQL-01", "198.51.100.10"));

        Assert.AreNotEqual(sourceA.Id, sourceB.Id);
        Assert.AreEqual("site-a.rdg", sourceA.DisplayName);
        Assert.AreEqual("site-b.rdg", sourceB.DisplayName);
        Assert.AreEqual(ConnectionSourceKind.RdgFile, sourceA.Kind);

        sourceA.Document.AddServer(sourceA.Roots[0], "EXTRA-A", "192.0.2.11");
        Assert.IsTrue(sourceA.IsDirty);
        Assert.IsFalse(sourceB.IsDirty);
        Assert.HasCount(2, sourceA.Roots[0].Children);
        Assert.HasCount(1, sourceB.Roots[0].Children);
    }

    [TestMethod]
    public void DirtyTrackingAndEvents_FireOnStateTransitionsAndSave()
    {
        using IsolatedTestEnvironment env = new();
        RdgFileSource source = RdgFileSource.CreateNew("Sem título 1");

        int dirtyChangedCount = 0;
        source.DirtyChanged += (_, _) => dirtyChangedCount++;

        Assert.IsFalse(source.IsDirty);
        Assert.ThrowsExactly<InvalidOperationException>(() => source.Save());

        source.MarkModified();
        Assert.IsTrue(source.IsDirty);
        Assert.AreEqual(1, dirtyChangedCount);

        source.MarkModified();
        Assert.AreEqual(1, dirtyChangedCount);

        source.MarkClean();
        Assert.IsFalse(source.IsDirty);
        Assert.AreEqual(2, dirtyChangedCount);

        source.Document.AddServer(source.Roots[0], "SQL-01", "192.0.2.15");
        Assert.IsTrue(source.IsDirty);

        string savePath = Path.Combine(env.RootDirectory, "saved.rdg");
        source.SaveAs(savePath);
        Assert.IsFalse(source.IsDirty);
        Assert.AreEqual(3, dirtyChangedCount);
        Assert.AreEqual("saved.rdg", source.DisplayName);

        source.Document.AddServer(source.Roots[0], "SQL-02", "192.0.2.16");
        source.Save();
        Assert.IsFalse(source.IsDirty);
        Assert.AreEqual(4, dirtyChangedCount);
    }

    [TestMethod]
    public void CreateMissing_PreservesExpectedIdMissingFlagAndPath()
    {
        Guid expectedId = Guid.NewGuid();
        string missingPath = @"C:\nonexistent\missing-lab.rdg";

        RdgFileSource missing = RdgFileSource.CreateMissing(missingPath, expectedId);

        Assert.AreEqual(expectedId, missing.Id);
        Assert.IsTrue(missing.IsMissing);
        Assert.AreEqual(missingPath, missing.FilePath);
        Assert.AreEqual(missingPath, missing.MissingFilePath);
        Assert.Contains("não encontrado", missing.DisplayName);
    }
}
