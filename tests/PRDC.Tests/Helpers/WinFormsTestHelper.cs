using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;

namespace PRDC.Tests.Helpers;

internal static class WinFormsTestHelper
{
    public static MainForm CreateIsolatedMainForm(IsolatedTestEnvironment env, WorkspaceDocument? initialWorkspace = null)
    {
        ArgumentNullException.ThrowIfNull(env);

        // Pré-grava um workspace.json isolado para garantir _workspaceLoadedFromDisk == true,
        // impedindo que MainForm.OnShown dispare migração de cache legado em %LOCALAPPDATA%\PRDC.
        WorkspaceDocument seed = initialWorkspace ?? new WorkspaceDocument
        {
            WorkspaceId = Guid.NewGuid(),
            SchemaVersion = WorkspaceManager.CurrentSchemaVersion,
            LastModifiedUtc = DateTime.UtcNow
        };
        WorkspaceManager.SaveWorkspace(seed);

        MainForm form = new()
        {
            StartHostConnectionOnQuickOpen = false
        };
        return form;
    }

    public static async Task<GuacamoleInventorySource> SaveAndMaterializeIsolatedGuacamolePortalAsync(
        Guid portalId,
        string displayName,
        string baseUrl,
        CancellationToken cancellationToken,
        params (string Id, string Name, string HostName)[] servers)
    {
        GuacamoleCacheConnection[] connections = new GuacamoleCacheConnection[servers.Length];
        for (int i = 0; i < servers.Length; i++)
        {
            connections[i] = new GuacamoleCacheConnection(
                Identifier: servers[i].Id,
                Name: servers[i].Name,
                HostName: servers[i].HostName,
                Protocol: "rdp");
        }

        GuacamoleCacheGroup subGroup = new("DB-Cluster", [], connections);
        GuacamoleCacheGroup rootGroup = new("ROOT", [subGroup], []);
        GuacamoleCacheDataSource dataSource = new("postgresql", rootGroup);
        GuacamoleCacheRoot cache = new(
            SchemaVersion: GuacamoleInventoryCache.CurrentSchemaVersion,
            SavedAtUtc: new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero),
            BaseUrl: baseUrl,
            DataSources: [dataSource]);

        GuacamolePortalMetadata metadata = new(
            portalId,
            displayName,
            baseUrl,
            DateTime.UtcNow);

        GuacamoleCacheSaveResult saveResult = await GuacamolePortalManager
            .SavePortalAsync(metadata, cache, cancellationToken);
        if (!saveResult.IsSuccess)
        {
            throw new InvalidOperationException($"Falha ao persistir portal sintético: {saveResult.ErrorMessage}");
        }

        GuacamoleImportResult materialized = GuacamoleInventoryCache.Materialize(cache);
        return GuacamoleInventorySource.FromImportResult(materialized, portalId, displayName, portalId);
    }

    public static TreeNode? FindTreeNodeForServer(TreeNodeCollection nodes, XElement serverElement)
    {
        foreach (TreeNode node in nodes)
        {
            if (node.Tag is RdgNode rdgNode && ReferenceEquals(rdgNode.Element, serverElement))
            {
                return node;
            }

            TreeNode? child = FindTreeNodeForServer(node.Nodes, serverElement);
            if (child is not null)
            {
                return child;
            }
        }

        return null;
    }

    public static int GetThemeChangedSubscriberCount()
    {
        FieldInfo? field = typeof(ThemeManager).GetField(
            nameof(ThemeManager.ThemeChanged),
            BindingFlags.Static | BindingFlags.NonPublic);

        if (field is null)
        {
            throw new InvalidOperationException("Backing field de ThemeManager.ThemeChanged não localizado.");
        }

        Delegate? current = field.GetValue(null) as Delegate;
        return current?.GetInvocationList().Length ?? 0;
    }
}
