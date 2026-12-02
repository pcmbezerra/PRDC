using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;

namespace PRDC.Tests.Helpers;

internal static class SyntheticDataFactory
{
    public const string DefaultGuacamoleBaseUrl = "https://guac.example.invalid/guacamole/";

    public static RdgDocument CreateSampleRdgDocument(string rootName = "Infra-Lab")
    {
        RdgDocument document = RdgDocument.CreateNew();
        document.UpdateGroup(document.Roots[0], rootName);

        RdgNode dbGroup = document.AddGroup(document.Roots[0], "Database");
        RdgNode sqlSubgroup = document.AddGroup(dbGroup, "SQLServer");
        document.AddServer(sqlSubgroup, "SQL-PROD-01", "192.0.2.10");
        document.AddServer(sqlSubgroup, "SQL-PROD-02", "192.0.2.11");

        RdgNode appGroup = document.AddGroup(document.Roots[0], "Application");
        document.AddServer(appGroup, "APP-WEB-01", "198.51.100.20");

        return document;
    }

    public static RdgFileSource CreateSavedRdgFileSource(
        string directory,
        string fileName,
        Action<RdgDocument>? configure = null,
        Guid? sourceId = null)
    {
        RdgDocument doc = RdgDocument.CreateNew();
        if (configure is not null)
        {
            configure(doc);
        }
        else
        {
            RdgNode group = doc.AddGroup(doc.Roots[0], "Core");
            doc.AddServer(group, "SRV-01", "192.0.2.10");
        }

        string path = Path.Combine(directory, fileName);
        doc.Save(path);
        return RdgFileSource.Load(path, sourceId);
    }

    public static GuacamoleCacheRoot CreateSampleGuacamoleCache(
        string baseUrl = DefaultGuacamoleBaseUrl,
        string dataSource = "postgresql",
        int connectionCount = 2)
    {
        List<GuacamoleCacheConnection> connections = [];
        for (int i = 1; i <= connectionCount; i++)
        {
            connections.Add(new GuacamoleCacheConnection(
                Identifier: $"conn-{i}",
                Name: $"GUAC-RDP-{i:D2}",
                HostName: $"203.0.113.{i}",
                Protocol: "rdp"));
        }

        GuacamoleCacheGroup subGroup = new("DB-Cluster", [], connections);
        GuacamoleCacheGroup rootGroup = new("ROOT", [subGroup], []);
        GuacamoleCacheDataSource ds = new(dataSource, rootGroup);

        return new GuacamoleCacheRoot(
            SchemaVersion: GuacamoleInventoryCache.CurrentSchemaVersion,
            SavedAtUtc: new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero),
            BaseUrl: baseUrl,
            DataSources: [ds]);
    }

    public static GuacamoleInventorySource CreateGuacamoleSource(
        Guid? portalId = null,
        string displayName = "Guac-Lab",
        string baseUrl = DefaultGuacamoleBaseUrl,
        string dataSource = "postgresql",
        int connectionCount = 2)
    {
        Guid effectiveId = portalId ?? Guid.NewGuid();
        GuacamoleCacheRoot cache = CreateSampleGuacamoleCache(baseUrl, dataSource, connectionCount);
        GuacamoleImportResult materialized = GuacamoleInventoryCache.Materialize(cache);
        return GuacamoleInventorySource.FromImportResult(materialized, effectiveId, displayName, effectiveId);
    }

    public static IReadOnlyList<IConnectionSource> CreateLargeSyntheticSources(int totalConnections, int sourceCount = 4)
    {
        List<IConnectionSource> sources = new(sourceCount);
        int perSource = totalConnections / sourceCount;
        int remainder = totalConnections % sourceCount;

        int globalIndex = 0;
        for (int s = 0; s < sourceCount; s++)
        {
            int countForThisSource = perSource + (s < remainder ? 1 : 0);
            RdgDocument doc = RdgDocument.CreateNew();
            RdgNode root = doc.Roots[0];
            doc.UpdateGroup(root, $"Env-{s + 1:D2}");

            const int groupsPerSource = 10;
            RdgNode[] groups = new RdgNode[groupsPerSource];
            for (int g = 0; g < groupsPerSource; g++)
            {
                string tier = g % 2 == 0 ? "Prod" : "Stage";
                groups[g] = doc.AddGroup(root, $"{tier}-Cluster-{g:D2}");
            }

            for (int i = 0; i < countForThisSource; i++)
            {
                globalIndex++;
                RdgNode parent = groups[i % groupsPerSource];
                string role = (globalIndex % 3) switch
                {
                    0 => "SQL",
                    1 => "ORA",
                    _ => "APP"
                };

                string displayName = $"{role}-SRV-{globalIndex:D5}";
                int thirdOctet = (globalIndex / 250) % 250;
                int fourthOctet = (globalIndex % 250) + 1;
                string hostName = $"192.0.{thirdOctet}.{fourthOctet}";

                doc.AddServer(parent, displayName, hostName);
            }

            sources.Add(new RdgFileSource(doc, Guid.NewGuid(), $"env-{s + 1:D2}.rdg"));
        }

        return sources;
    }

    public static XElement FindServerElementByDisplayName(RdgDocument document, string displayName)
    {
        foreach (RdgNode root in document.Roots)
        {
            XElement? found = FindServerElementRecursive(root, displayName);
            if (found is not null)
            {
                return found;
            }
        }

        throw new InvalidOperationException($"Servidor sintético '{displayName}' não encontrado.");
    }

    private static XElement? FindServerElementRecursive(RdgNode node, string displayName)
    {
        if (node.Kind == RdgNodeKind.Server && string.Equals(node.Name, displayName, StringComparison.Ordinal))
        {
            return node.Element;
        }

        foreach (RdgNode child in node.Children)
        {
            XElement? found = FindServerElementRecursive(child, displayName);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
