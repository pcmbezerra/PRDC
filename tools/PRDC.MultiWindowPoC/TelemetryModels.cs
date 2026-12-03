using System.Diagnostics;

namespace PRDC.MultiWindowPoC;

internal enum PocSessionKind
{
    RdpActiveX,
    WebView2Guacamole
}

internal sealed record ResourceSnapshot(
    string Label,
    DateTimeOffset CapturedAtUtc,
    int ProcessHandleCount,
    uint GdiObjectCount,
    uint UserObjectCount,
    double WorkingSetMb,
    double PrivateMemoryMb,
    double ManagedHeapMb,
    int ActiveTrackedWebView2BrowserProcesses)
{
    public static ResourceSnapshot Capture(string label, IEnumerable<int> trackedBrowserPids)
    {
        using Process current = Process.GetCurrentProcess();
        current.Refresh();

        uint gdi = NativeMethods.GetGuiResources(current.Handle, NativeMethods.GrGdiObjects);
        uint user = NativeMethods.GetGuiResources(current.Handle, NativeMethods.GrUserObjects);

        int aliveTrackedBrowsers = 0;
        foreach (int pid in trackedBrowserPids.Distinct())
        {
            if (pid <= 0)
            {
                continue;
            }

            try
            {
                using Process proc = Process.GetProcessById(pid);
                if (!proc.HasExited)
                {
                    aliveTrackedBrowsers++;
                }
            }
            catch
            {
                // Processo já encerrado.
            }
        }

        return new ResourceSnapshot(
            Label: label,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            ProcessHandleCount: current.HandleCount,
            GdiObjectCount: gdi,
            UserObjectCount: user,
            WorkingSetMb: Math.Round(current.WorkingSet64 / (1024d * 1024d), 2),
            PrivateMemoryMb: Math.Round(current.PrivateMemorySize64 / (1024d * 1024d), 2),
            ManagedHeapMb: Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024d * 1024d), 2),
            ActiveTrackedWebView2BrowserProcesses: aliveTrackedBrowsers);
    }
}

internal sealed record HandleIdentitySnapshot(
    long ContainerHandle,
    int ContainerHandleCreatedCount,
    int ContainerHandleDestroyedCount,
    long NativeHostHandle,
    int NativeHostHandleCreatedCount,
    int NativeHostHandleDestroyedCount,
    long RootWindowHandle,
    IReadOnlyList<ChildWindowSnapshot> NativeChildWindows,
    int? WebView2BrowserProcessId,
    int? RdpCreateSinkCount,
    int? RdpDetachSinkCount,
    int? RdpNativeConnectedState);

internal sealed record TransferResult(
    bool Succeeded,
    bool RolledBack,
    string SourceWindowId,
    string TargetWindowId,
    double ElapsedMilliseconds,
    HandleIdentitySnapshot Before,
    HandleIdentitySnapshot After,
    bool ContainerHandlePreserved,
    bool NativeHostHandlePreserved,
    bool NativeChildHandlesPreserved,
    bool BrowserProcessPreserved,
    bool SinkPreserved,
    string? ErrorMessage);

internal sealed record CheckResult(
    string Name,
    bool Passed,
    string Details);

internal sealed record AutomatedPoCReport(
    DateTimeOffset ExecutedAtUtc,
    string OsVersion,
    string DotNetVersion,
    string HighDpiMode,
    IReadOnlyList<string> DetectedMonitors,
    string WebView2RuntimeVersion,
    string RdpActiveXClsid,
    int StressTransfersPerTechnology,
    bool OverallPassed,
    IReadOnlyList<CheckResult> Checks,
    IReadOnlyList<ResourceSnapshot> ResourceTimeline,
    IReadOnlyDictionary<string, object?> Metrics);
