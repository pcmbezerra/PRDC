using System;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class RdgDocumentTests
{
    [TestMethod]
    public void CreateNew_ProducesCleanRootWithDefaultFileNode()
    {
        RdgDocument doc = RdgDocument.CreateNew();

        Assert.IsNull(doc.FilePath);
        Assert.IsFalse(doc.IsDirty);
        Assert.HasCount(1, doc.Roots);
        Assert.AreEqual(RdgNodeKind.File, doc.Roots[0].Kind);
        Assert.AreEqual("PRDC", doc.Roots[0].Name);
        Assert.IsTrue(doc.Roots[0].IsExpanded);
    }

    [TestMethod]
    public void HierarchyMutations_GroupsSubgroupsServersAndUnicode_RoundTripWithoutDataLoss()
    {
        using IsolatedTestEnvironment env = new();
        string filePath = Path.Combine(env.RootDirectory, "unicode-infra.rdg");

        RdgDocument doc = RdgDocument.CreateNew();
        RdgNode root = doc.Roots[0];
        doc.UpdateGroup(root, "Produção — São Paulo");
        RdgNode group = doc.AddGroup(root, "Bancos & Réplicas");
        RdgNode subgroup = doc.AddGroup(group, "Oracle <Homologação>");
        RdgNode server = doc.AddServer(subgroup, "ORA-SP-01 (Primário)", "192.0.2.55");
        doc.SetExpanded(group, false);

        Assert.IsTrue(doc.IsDirty);
        doc.Save(filePath);
        Assert.IsFalse(doc.IsDirty);
        Assert.AreEqual(Path.GetFullPath(filePath), doc.FilePath);

        RdgDocument reloaded = RdgDocument.Load(filePath);
        Assert.IsFalse(reloaded.IsDirty);
        Assert.AreEqual("Produção — São Paulo", reloaded.Roots[0].Name);

        RdgNode reloadedGroup = reloaded.Roots[0].Children[0];
        Assert.AreEqual("Bancos & Réplicas", reloadedGroup.Name);
        Assert.IsFalse(reloadedGroup.IsExpanded);

        RdgNode reloadedSub = reloadedGroup.Children[0];
        Assert.AreEqual("Oracle <Homologação>", reloadedSub.Name);

        RdgNode reloadedServer = reloadedSub.Children[0];
        Assert.AreEqual(RdgNodeKind.Server, reloadedServer.Kind);
        Assert.AreEqual("ORA-SP-01 (Primário)", reloadedServer.Name);
        Assert.AreEqual("192.0.2.55", reloadedServer.HostName);
    }

    [TestMethod]
    public void LoadAndSave_PreservesUnknownXmlElementsAndProperties()
    {
        using IsolatedTestEnvironment env = new();
        string filePath = Path.Combine(env.RootDirectory, "custom-elements.rdg");

        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <RDCMan programVersion="2.93" schemaVersion="3">
              <file>
                <credentialsProfiles>
                  <credentialsProfile name="LabProfile" />
                </credentialsProfiles>
                <properties>
                  <expanded>True</expanded>
                  <name>Lab-Custom</name>
                  <comment>Comentário preservado</comment>
                </properties>
                <displaySettings inherit="None">
                  <thumbnailScale>2</thumbnailScale>
                </displaySettings>
                <server>
                  <properties>
                    <displayName>SRV-CUSTOM</displayName>
                    <name>192.0.2.99</name>
                    <comment>Manter este metadado</comment>
                  </properties>
                  <connectionSettings inherit="None">
                    <port>3390</port>
                  </connectionSettings>
                </server>
              </file>
            </RDCMan>
            """;
        File.WriteAllText(filePath, xml);

        RdgDocument doc = RdgDocument.Load(filePath);
        RdgNode server = doc.Roots[0].Children[0];
        doc.UpdateServer(server, "SRV-CUSTOM-RENAMED", "192.0.2.100");
        doc.Save(filePath);

        XDocument rawReloaded = XDocument.Load(filePath);
        XElement fileElem = rawReloaded.Root!.Element("file")!;
        Assert.IsNotNull(fileElem.Element("credentialsProfiles")?.Element("credentialsProfile"));
        Assert.AreEqual("Comentário preservado", fileElem.Element("properties")?.Element("comment")?.Value);
        Assert.AreEqual("2", fileElem.Element("displaySettings")?.Element("thumbnailScale")?.Value);

        XElement serverElem = fileElem.Element("server")!;
        Assert.AreEqual("SRV-CUSTOM-RENAMED", serverElem.Element("properties")?.Element("displayName")?.Value);
        Assert.AreEqual("192.0.2.100", serverElem.Element("properties")?.Element("name")?.Value);
        Assert.AreEqual("Manter este metadado", serverElem.Element("properties")?.Element("comment")?.Value);
        Assert.AreEqual("3390", serverElem.Element("connectionSettings")?.Element("port")?.Value);
    }

    [TestMethod]
    public void RemoveAndValidationGuards_EnforceContainerAndRootInvariants()
    {
        RdgDocument doc = RdgDocument.CreateNew();
        RdgNode root = doc.Roots[0];
        RdgNode group = doc.AddGroup(root, "TempGroup");
        RdgNode server = doc.AddServer(group, "TempSrv", "192.0.2.1");

        Assert.ThrowsExactly<InvalidOperationException>(() => doc.Remove(root));
        Assert.ThrowsExactly<InvalidOperationException>(() => doc.AddServer(server, "Nested", "192.0.2.2"));
        Assert.ThrowsExactly<InvalidOperationException>(() => doc.UpdateGroup(server, "Invalid"));
        Assert.ThrowsExactly<InvalidOperationException>(() => doc.UpdateServer(group, "Invalid", "192.0.2.3"));

        doc.Remove(group);
        Assert.IsEmpty(root.Children);
    }

    [TestMethod]
    public void Load_InvalidRootOrMissingFileElement_ThrowsInvalidDataException()
    {
        using IsolatedTestEnvironment env = new();

        string wrongRoot = Path.Combine(env.RootDirectory, "wrong-root.rdg");
        File.WriteAllText(wrongRoot, "<OtherRoot><file /></OtherRoot>");
        Assert.ThrowsExactly<InvalidDataException>(() => RdgDocument.Load(wrongRoot));

        string missingFile = Path.Combine(env.RootDirectory, "missing-file.rdg");
        File.WriteAllText(missingFile, "<RDCMan programVersion=\"2.93\" schemaVersion=\"3\" />");
        Assert.ThrowsExactly<InvalidDataException>(() => RdgDocument.Load(missingFile));

        string malformedXml = Path.Combine(env.RootDirectory, "malformed.rdg");
        File.WriteAllText(malformedXml, "<RDCMan><file></RDCMan>");
        Assert.ThrowsExactly<XmlException>(() => RdgDocument.Load(malformedXml));
    }
}
