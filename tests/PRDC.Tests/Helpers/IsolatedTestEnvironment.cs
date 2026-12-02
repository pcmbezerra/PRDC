using System;
using System.IO;

namespace PRDC.Tests.Helpers;

internal sealed class IsolatedTestEnvironment : IDisposable
{
    private static readonly string TempBaseDirectory = Path.Combine(Path.GetTempPath(), "PRDC.Tests");
    private bool _disposed;

    public string RootDirectory { get; }
    public string WorkspaceFilePath { get; }
    public string PortalsRootDirectory { get; }
    public string WebView2PortalsDirectory { get; }

    public IsolatedTestEnvironment()
    {
        string runId = Guid.NewGuid().ToString("N");
        RootDirectory = Path.Combine(TempBaseDirectory, runId);
        WorkspaceFilePath = Path.Combine(RootDirectory, "workspace", "workspace.json");
        PortalsRootDirectory = Path.Combine(RootDirectory, "portals");
        WebView2PortalsDirectory = Path.Combine(RootDirectory, "webview2");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(WorkspaceFilePath)!);
            Directory.CreateDirectory(PortalsRootDirectory);
            Directory.CreateDirectory(WebView2PortalsDirectory);

            WorkspaceManager.SetCustomWorkspaceFilePath(WorkspaceFilePath);
            GuacamolePortalManager.SetCustomPortalsRootDirectory(PortalsRootDirectory);
            WebView2EnvironmentPool.SetCustomPortalsUserDataRootDirectory(WebView2PortalsDirectory);
            WebView2EnvironmentPool.ClearPool();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            WorkspaceManager.ResetCustomWorkspaceFilePath();
            GuacamolePortalManager.ResetCustomPortalsRootDirectory();
            WebView2EnvironmentPool.ResetCustomPortalsUserDataRootDirectory();
            WebView2EnvironmentPool.ClearPool();
        }
        finally
        {
            DeleteOwnedTempDirectory();
        }
    }

    private void DeleteOwnedTempDirectory()
    {
        if (string.IsNullOrWhiteSpace(RootDirectory))
        {
            return;
        }

        string fullRoot = Path.GetFullPath(RootDirectory);
        string fullBase = Path.GetFullPath(TempBaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!fullRoot.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Caminho fora do diretório de isolamento esperado: {fullRoot}");
        }

        if (Directory.Exists(fullRoot))
        {
            Directory.Delete(fullRoot, recursive: true);
        }
    }
}
