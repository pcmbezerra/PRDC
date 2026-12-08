using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using PRDC;

namespace PRDC.Benchmarks;

internal static class Program
{
    private const int PopulateTreeServerCount = 10_000;
    private const int CatalogConnectionCount = 20_000;
    private const int SourceCount = 4;

    [STAThread]
    private static int Main(string[] args)
    {
        // Modo filho isolado para medição reproduzível de startup de processo novo
        // sem acessar %LOCALAPPDATA%\PRDC real do usuário.
        if (args.Length >= 2 && string.Equals(args[0], "--startup-child", StringComparison.Ordinal))
        {
            return RunStartupChild(args[1], showWindow: args.Contains("--show", StringComparer.Ordinal));
        }

        string? jsonOutputPath = GetArgValue(args, "--json-out");
        if (args.Contains("--rdp-import", StringComparer.Ordinal))
        {
            return RunRdpImportBenchmarks(jsonOutputPath);
        }
        int processIterations = ParsePositiveIntArg(args, "--process-iterations", 15);
        int warmStartupIterations = ParsePositiveIntArg(args, "--warm-iterations", 20);
        int treeIterations = ParsePositiveIntArg(args, "--tree-iterations", 15);
        int indexIterations = ParsePositiveIntArg(args, "--index-iterations", 15);
        int searchIterations = ParsePositiveIntArg(args, "--search-iterations", 30);
        int quickOpenIterations = ParsePositiveIntArg(args, "--quickopen-iterations", 25);

        InitializeWinForms();

        using IsolatedBenchmarkEnvironment env = new();

        List<BenchmarkSuiteResult> results = [];
        Console.Error.WriteLine("[Bench] 1/7 MeasureProcessStartup...");
        results.Add(MeasureProcessStartup(env, warmup: 1, iterations: processIterations));
        Console.Error.WriteLine($"[Bench] 1/7 done (Median={results[^1].MedianP50:F2} ms)");

        Console.Error.WriteLine("[Bench] 2/7 MeasureWarmStartup...");
        results.Add(MeasureWarmStartup(warmup: 3, iterations: warmStartupIterations));
        Console.Error.WriteLine($"[Bench] 2/7 done (Median={results[^1].MedianP50:F2} ms)");

        Console.Error.WriteLine("[Bench] 3/7 MeasurePopulateTree (10k servers)...");
        results.Add(MeasurePopulateTree(env, warmup: 2, iterations: treeIterations));
        Console.Error.WriteLine($"[Bench] 3/7 done (Median={results[^1].MedianP50:F2} ms)");

        Console.Error.WriteLine("[Bench] 4/7 MeasureCatalogIndexing (20k connections)...");
        results.Add(MeasureCatalogIndexing(warmup: 2, iterations: indexIterations));
        Console.Error.WriteLine($"[Bench] 4/7 done (Median={results[^1].MedianP50:F2} ms)");

        Console.Error.WriteLine("[Bench] 5/7 MeasureGlobalSearch (20k connections)...");
        results.Add(MeasureGlobalSearch(warmup: 5, iterations: searchIterations));
        Console.Error.WriteLine($"[Bench] 5/7 done (Median={results[^1].MedianP50:F2} ms)");

        Console.Error.WriteLine("[Bench] 6/7 MeasureQuickOpen (20k connections)...");
        results.Add(MeasureQuickOpen(warmup: 3, iterations: quickOpenIterations));
        Console.Error.WriteLine($"[Bench] 6/7 done (Median={results[^1].MedianP50:F2} ms)");

        Console.Error.WriteLine("[Bench] 7/7 MeasureMemoryProfile (20k connections)...");
        MemorySnapshotResult memorySnapshot = MeasureMemoryProfile();
        Console.Error.WriteLine("[Bench] 7/7 done.");
        EnvironmentSnapshot environmentSnapshot = CollectEnvironmentSnapshot();

        BenchmarkRunReport report = new(
            TimestampUtc: DateTimeOffset.UtcNow,
            Configuration: GetBuildConfiguration(),
            Platform: RuntimeInformation.ProcessArchitecture.ToString(),
            Environment: environmentSnapshot,
            Benchmarks: results,
            Memory: memorySnapshot);

        PrintHumanReadableReport(report);

        if (!string.IsNullOrWhiteSpace(jsonOutputPath))
        {
            string fullOut = Path.GetFullPath(jsonOutputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            JsonSerializerOptions options = new() { WriteIndented = true };
            File.WriteAllText(fullOut, JsonSerializer.Serialize(report, options), Encoding.UTF8);
            Console.WriteLine();
            Console.WriteLine($"JSON report written to: {fullOut}");
        }

        return 0;
    }

    private static int RunStartupChild(string workspacePath, bool showWindow)
    {
        Stopwatch sw = Stopwatch.StartNew();

        string root = Path.GetDirectoryName(Path.GetDirectoryName(workspacePath)!)!;
        WorkspaceManager.SetCustomWorkspaceFilePath(workspacePath);
        GuacamolePortalManager.SetCustomPortalsRootDirectory(Path.Combine(root, "portals"));
        WebView2EnvironmentPool.SetCustomPortalsUserDataRootDirectory(Path.Combine(root, "webview2"));

        InitializeWinForms();
        using MainForm form = new()
        {
            StartHostConnectionOnQuickOpen = false
        };

        if (showWindow)
        {
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Shown += (_, _) =>
            {
                sw.Stop();
                form.Close();
            };
            Application.Run(form);
        }
        else
        {
            form.CreateControl();
            sw.Stop();
        }

        Console.WriteLine(sw.Elapsed.TotalMilliseconds.ToString("R", CultureInfo.InvariantCulture));
        return 0;
    }

    private static void InitializeWinForms()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: false);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
    }

    private static BenchmarkSuiteResult MeasureProcessStartup(IsolatedBenchmarkEnvironment env, int warmup, int iterations)
    {
        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Não foi possível determinar o caminho do executável de benchmark.");

        for (int i = 0; i < warmup; i++)
        {
            _ = InvokeStartupChildProcess(exePath, env.WorkspaceFilePath, showWindow: true);
        }

        List<double> samples = new(iterations);
        for (int i = 0; i < iterations; i++)
        {
            samples.Add(InvokeStartupChildProcess(exePath, env.WorkspaceFilePath, showWindow: true));
        }

        return ComputeStats(
            Name: "ProcessStartup_WarmOsCache",
            Description: "Novo processo OS isolado -> CLR/WinForms -> Initialize -> MainForm -> Show/Handle/DoEvents (cache de disco do SO aquecido; NÃO representa cold OS reboot cache).",
            Unit: "ms",
            WarmupIterations: warmup,
            Samples: samples);
    }

    private static double InvokeStartupChildProcess(string exePath, string workspacePath, bool showWindow)
    {
        ProcessStartInfo psi = new()
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--startup-child");
        psi.ArgumentList.Add(workspacePath);
        if (showWindow)
        {
            psi.ArgumentList.Add("--show");
        }

        Stopwatch wallSw = Stopwatch.StartNew();
        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Falha ao iniciar processo filho de benchmark.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        wallSw.Stop();

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Startup child falhou (exit={proc.ExitCode}): {stderr}");
        }

        return wallSw.Elapsed.TotalMilliseconds;
    }

    private static BenchmarkSuiteResult MeasureWarmStartup(int warmup, int iterations)
    {
        for (int i = 0; i < warmup; i++)
        {
            using MainForm f = new() { StartHostConnectionOnQuickOpen = false };
            f.Opacity = 0;
            f.ShowInTaskbar = false;
            f.Shown += (_, _) => f.Close();
            Application.Run(f);
        }

        List<double> samples = new(iterations);
        for (int i = 0; i < iterations; i++)
        {
            Stopwatch sw = Stopwatch.StartNew();
            using MainForm f = new() { StartHostConnectionOnQuickOpen = false };
            f.Opacity = 0;
            f.ShowInTaskbar = false;
            f.Shown += (_, _) =>
            {
                sw.Stop();
                f.Close();
            };
            Application.Run(f);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        return ComputeStats(
            Name: "WarmStartup_InProcessMainForm",
            Description: "Instanciação de MainForm + InitializeWorkspace + PopulateTree + ApplyCurrentTheme + Application.Run até evento Shown (no mesmo processo STA já aquecido).",
            Unit: "ms",
            WarmupIterations: warmup,
            Samples: samples);
    }

    private static BenchmarkSuiteResult MeasurePopulateTree(IsolatedBenchmarkEnvironment env, int warmup, int iterations)
    {
        // Salva os 4 arquivos .rdg sintéticos no diretório isolado temporário e abre todos no MainForm.
        string rdgDir = Path.Combine(env.RootDirectory, "populate-tree-10k");
        Directory.CreateDirectory(rdgDir);
        IReadOnlyList<IConnectionSource> memSources = CreateSyntheticSources(PopulateTreeServerCount, SourceCount);
        string[] rdgPaths = new string[memSources.Count];
        try
        {
            for (int i = 0; i < memSources.Count; i++)
            {
                string path = Path.Combine(rdgDir, $"tree-source-{i + 1:D2}.rdg");
                memSources[i].Document.Save(path);
                rdgPaths[i] = path;
            }
        }
        finally
        {
            foreach (IConnectionSource src in memSources)
            {
                src.Dispose();
            }
        }

        using MainForm benchForm = new() { StartHostConnectionOnQuickOpen = false };
        foreach (string path in rdgPaths)
        {
            _ = benchForm.OpenDocument(path)
                ?? throw new InvalidOperationException($"Falha ao abrir RDG sintético '{path}'.");
        }

        benchForm.Opacity = 0;
        benchForm.ShowInTaskbar = false;
        benchForm.Show();
        Application.DoEvents();

        int realizedTreeNodes = CountTreeNodesRecursive(benchForm.ConnectionTree.Nodes);

        for (int i = 0; i < warmup; i++)
        {
            benchForm.PopulateTree();
        }

        List<double> samples = new(iterations);
        for (int i = 0; i < iterations; i++)
        {
            Stopwatch sw = Stopwatch.StartNew();
            benchForm.PopulateTree();
            sw.Stop();
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        benchForm.Close();
        Application.DoEvents();

        return ComputeStats(
            Name: "PopulateTree_10kServers",
            Description: $"MainForm.PopulateTree() com handle criado contendo {PopulateTreeServerCount} servidores em {SourceCount} origens ({realizedTreeNodes} TreeNodes totais na TreeView).",
            Unit: "ms",
            WarmupIterations: warmup,
            Samples: samples);
    }

    private static BenchmarkSuiteResult MeasureCatalogIndexing(int warmup, int iterations)
    {
        IReadOnlyList<IConnectionSource> sources = CreateSyntheticSources(CatalogConnectionCount, SourceCount);
        FavoriteManager favorites = CreateSyntheticFavorites(sources, count: 25);
        SearchCatalogManager catalog = new();

        try
        {
            for (int i = 0; i < warmup; i++)
            {
                catalog.BuildCatalog(sources, favorites);
            }

            List<double> samples = new(iterations);
            for (int i = 0; i < iterations; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                catalog.BuildCatalog(sources, favorites);
                sw.Stop();
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }

            if (catalog.Count != CatalogConnectionCount)
            {
                throw new InvalidOperationException($"Contagem inesperada no catálogo: {catalog.Count}");
            }

            return ComputeStats(
                Name: "SearchCatalog_Build_20kConnections",
                Description: $"SearchCatalogManager.BuildCatalog com {CatalogConnectionCount} conexões em {SourceCount} origens e {favorites.Favorites.Count} favoritos.",
                Unit: "ms",
                WarmupIterations: warmup,
                Samples: samples);
        }
        finally
        {
            catalog.Clear();
            foreach (IConnectionSource s in sources)
            {
                s.Dispose();
            }
        }
    }

    private static BenchmarkSuiteResult MeasureGlobalSearch(int warmup, int iterations)
    {
        IReadOnlyList<IConnectionSource> sources = CreateSyntheticSources(CatalogConnectionCount, SourceCount);
        FavoriteManager favorites = CreateSyntheticFavorites(sources, count: 25);
        SearchCatalogManager catalog = new();
        catalog.BuildCatalog(sources, favorites);

        string[] representativeQueries =
        [
            "SQL-SRV-19999",
            "sql prod",
            "192.0.10",
            "ora stage",
            "nonexistent-host-xyz"
        ];

        try
        {
            for (int i = 0; i < warmup; i++)
            {
                foreach (string q in representativeQueries)
                {
                    _ = catalog.Search(q, limit: 20);
                }
            }

            List<double> samples = new(iterations * representativeQueries.Length);
            for (int i = 0; i < iterations; i++)
            {
                foreach (string q in representativeQueries)
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    IReadOnlyList<GlobalSearchResult> hits = catalog.Search(q, limit: 20);
                    sw.Stop();
                    _ = hits.Count;
                    samples.Add(sw.Elapsed.TotalMilliseconds);
                }
            }

            return ComputeStats(
                Name: "GlobalSearch_20kConnections",
                Description: $"SearchCatalogManager.Search(limit=20) em {CatalogConnectionCount} conexões ({iterations}x por consulta: '{string.Join("', '", representativeQueries)}').",
                Unit: "ms",
                WarmupIterations: warmup * representativeQueries.Length,
                Samples: samples);
        }
        finally
        {
            catalog.Clear();
            foreach (IConnectionSource s in sources)
            {
                s.Dispose();
            }
        }
    }

    private static BenchmarkSuiteResult MeasureQuickOpen(int warmup, int iterations)
    {
        IReadOnlyList<IConnectionSource> sources = CreateSyntheticSources(CatalogConnectionCount, SourceCount);
        FavoriteManager favorites = CreateSyntheticFavorites(sources, count: 25);
        SearchCatalogManager catalog = new();
        catalog.BuildCatalog(sources, favorites);

        try
        {
            using MainForm owner = new() { StartHostConnectionOnQuickOpen = false };
            owner.Opacity = 0;
            owner.ShowInTaskbar = false;
            owner.Show();
            Application.DoEvents();

            for (int i = 0; i < warmup; i++)
            {
                using QuickOpenOverlayForm overlay = new(catalog, owner);
                overlay.Opacity = 0;
                overlay.Show(owner);
                overlay.PerformSearch("sql prod");
                overlay.CloseOverlay();
            }

            List<double> samples = new(iterations);
            for (int i = 0; i < iterations; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                using QuickOpenOverlayForm overlay = new(catalog, owner);
                overlay.Opacity = 0;
                overlay.Show(owner);
                overlay.PerformSearch("sql prod");
                sw.Stop();
                samples.Add(sw.Elapsed.TotalMilliseconds);
                overlay.CloseOverlay();
            }

            owner.Close();
            Application.DoEvents();

            return ComputeStats(
                Name: "QuickOpen_OverlayOpenAndFilter_20k",
                Description: $"QuickOpenOverlayForm ctor + Show(owner) + busca 'sql prod' sobre {CatalogConnectionCount} conexões indexadas.",
                Unit: "ms",
                WarmupIterations: warmup,
                Samples: samples);
        }
        finally
        {
            catalog.Clear();
            foreach (IConnectionSource s in sources)
            {
                s.Dispose();
            }
        }
    }

    private static MemorySnapshotResult MeasureMemoryProfile()
    {
        ForceFullGc();
        MemoryMetrics beforeIndexing = CaptureMemoryMetrics();

        IReadOnlyList<IConnectionSource> sources = CreateSyntheticSources(CatalogConnectionCount, SourceCount);
        FavoriteManager favorites = CreateSyntheticFavorites(sources, count: 25);
        SearchCatalogManager catalog = new();
        catalog.BuildCatalog(sources, favorites);
        _ = catalog.Search("sql prod", limit: 20);

        ForceFullGc();
        MemoryMetrics afterIndexing = CaptureMemoryMetrics();

        catalog.Clear();
        favorites.Clear();
        foreach (IConnectionSource src in sources)
        {
            src.Dispose();
        }
        sources = Array.Empty<IConnectionSource>();

        ForceFullGc();
        MemoryMetrics afterRelease = CaptureMemoryMetrics();

        return new MemorySnapshotResult(
            ConnectionsCount: CatalogConnectionCount,
            BeforeIndexing: beforeIndexing,
            AfterIndexing: afterIndexing,
            AfterRelease: afterRelease);
    }

    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static MemoryMetrics CaptureMemoryMetrics()
    {
        using Process current = Process.GetCurrentProcess();
        current.Refresh();
        return new MemoryMetrics(
            ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: true),
            WorkingSetBytes: current.WorkingSet64,
            PrivateMemoryBytes: current.PrivateMemorySize64);
    }

    private static IReadOnlyList<IConnectionSource> CreateSyntheticSources(int totalConnections, int sourceCount)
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

    private static FavoriteManager CreateSyntheticFavorites(IReadOnlyList<IConnectionSource> sources, int count)
    {
        FavoriteManager manager = new();
        int added = 0;
        foreach (IConnectionSource source in sources)
        {
            foreach (RdgNode group in source.Roots[0].Children)
            {
                foreach (RdgNode server in group.Children)
                {
                    if (server.Kind != RdgNodeKind.Server)
                    {
                        continue;
                    }

                    manager.AddFavorite(source, server.Element);
                    added++;
                    if (added >= count)
                    {
                        return manager;
                    }
                }
            }
        }

        return manager;
    }

    private static int CountTreeNodesRecursive(TreeNodeCollection nodes)
    {
        int count = 0;
        foreach (TreeNode node in nodes)
        {
            count++;
            if (node.Nodes.Count > 0)
            {
                count += CountTreeNodesRecursive(node.Nodes);
            }
        }

        return count;
    }

    private static BenchmarkSuiteResult ComputeStats(
        string Name,
        string Description,
        string Unit,
        int WarmupIterations,
        List<double> Samples)
    {
        double[] sorted = Samples.OrderBy(v => v).ToArray();
        double min = sorted[0];
        double max = sorted[^1];
        double mean = sorted.Average();
        double median = PercentileLinearInterpolation(sorted, 0.50);
        double p90 = PercentileLinearInterpolation(sorted, 0.90);
        double? p95 = sorted.Length >= 20 ? PercentileLinearInterpolation(sorted, 0.95) : null;

        return new BenchmarkSuiteResult(
            Name: Name,
            Description: Description,
            Unit: Unit,
            WarmupIterations: WarmupIterations,
            SampleCount: sorted.Length,
            Min: Math.Round(min, 4),
            MedianP50: Math.Round(median, 4),
            P90: Math.Round(p90, 4),
            P95: p95.HasValue ? Math.Round(p95.Value, 4) : null,
            Max: Math.Round(max, 4),
            Mean: Math.Round(mean, 4),
            RawSamples: Samples.Select(v => Math.Round(v, 4)).ToArray());
    }

    private static double PercentileLinearInterpolation(double[] sortedSamples, double percentile)
    {
        if (sortedSamples.Length == 1)
        {
            return sortedSamples[0];
        }

        double position = (sortedSamples.Length - 1) * percentile;
        int lowerIndex = (int)Math.Floor(position);
        int upperIndex = (int)Math.Ceiling(position);
        if (lowerIndex == upperIndex)
        {
            return sortedSamples[lowerIndex];
        }

        double fraction = position - lowerIndex;
        return sortedSamples[lowerIndex] + ((sortedSamples[upperIndex] - sortedSamples[lowerIndex]) * fraction);
    }

    private static EnvironmentSnapshot CollectEnvironmentSnapshot()
    {
        string osDescription = RuntimeInformation.OSDescription;
        string frameworkDescription = RuntimeInformation.FrameworkDescription;
        string architecture = RuntimeInformation.OSArchitecture.ToString();
        int logicalCores = Environment.ProcessorCount;
        string? processorIdentifier = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        GCMemoryInfo gcMem = GC.GetGCMemoryInfo();

        return new EnvironmentSnapshot(
            OsDescription: osDescription,
            OsArchitecture: architecture,
            FrameworkDescription: frameworkDescription,
            LogicalProcessors: logicalCores,
            ProcessorIdentifier: processorIdentifier ?? "Unavailable",
            TotalPhysicalMemoryMb: Math.Round(gcMem.TotalAvailableMemoryBytes / (1024.0 * 1024.0), 1));
    }

    private static string GetBuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static int ParsePositiveIntArg(string[] args, string flag, int defaultValue)
    {
        string? raw = GetArgValue(args, flag);
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
        {
            return parsed;
        }

        return defaultValue;
    }

    private static void PrintHumanReadableReport(BenchmarkRunReport report)
    {
        Console.WriteLine("============================================================");
        Console.WriteLine("PRDC Reproducible Benchmarks Report");
        Console.WriteLine("============================================================");
        Console.WriteLine($"Timestamp (UTC): {report.TimestampUtc:O}");
        Console.WriteLine($"Build Config   : {report.Configuration} {report.Platform}");
        Console.WriteLine($"Runtime        : {report.Environment.FrameworkDescription}");
        Console.WriteLine($"OS             : {report.Environment.OsDescription} ({report.Environment.OsArchitecture})");
        Console.WriteLine($"CPU            : {report.Environment.ProcessorIdentifier} ({report.Environment.LogicalProcessors} logical cores)");
        Console.WriteLine($"RAM Available  : {report.Environment.TotalPhysicalMemoryMb:F1} MB");
        Console.WriteLine();

        foreach (BenchmarkSuiteResult b in report.Benchmarks)
        {
            string p95Display = b.P95.HasValue ? $"{b.P95.Value:F3} {b.Unit}" : "N/A (<20 amostras)";
            Console.WriteLine($"[{b.Name}]");
            Console.WriteLine($"  Desc   : {b.Description}");
            Console.WriteLine($"  Warmup : {b.WarmupIterations} | Samples: {b.SampleCount}");
            Console.WriteLine($"  Min    : {b.Min:F3} {b.Unit} | Median (P50): {b.MedianP50:F3} {b.Unit} | P90: {b.P90:F3} {b.Unit} | P95: {p95Display} | Max: {b.Max:F3} {b.Unit} | Mean: {b.Mean:F3} {b.Unit}");
            Console.WriteLine($"  Raw    : {string.Join(", ", b.RawSamples.Select(v => v.ToString("F3", CultureInfo.InvariantCulture)))}");
            Console.WriteLine();
        }

        Console.WriteLine($"[MemoryProfile ({report.Memory.ConnectionsCount} conexões)]");
        Console.WriteLine($"  Before Indexing : Managed={ToMb(report.Memory.BeforeIndexing.ManagedHeapBytes):F2} MB | WS={ToMb(report.Memory.BeforeIndexing.WorkingSetBytes):F2} MB | Private={ToMb(report.Memory.BeforeIndexing.PrivateMemoryBytes):F2} MB");
        Console.WriteLine($"  After Indexing  : Managed={ToMb(report.Memory.AfterIndexing.ManagedHeapBytes):F2} MB | WS={ToMb(report.Memory.AfterIndexing.WorkingSetBytes):F2} MB | Private={ToMb(report.Memory.AfterIndexing.PrivateMemoryBytes):F2} MB");
        Console.WriteLine($"  After Release   : Managed={ToMb(report.Memory.AfterRelease.ManagedHeapBytes):F2} MB | WS={ToMb(report.Memory.AfterRelease.WorkingSetBytes):F2} MB | Private={ToMb(report.Memory.AfterRelease.PrivateMemoryBytes):F2} MB");
    }

    private static double ToMb(long bytes) => bytes / (1024.0 * 1024.0);

    private sealed class IsolatedBenchmarkEnvironment : IDisposable
    {
        private static readonly string TempBase = Path.Combine(Path.GetTempPath(), "PRDC.Benchmarks");
        private bool _disposed;

        public string RootDirectory { get; }
        public string WorkspaceFilePath { get; }

        public IsolatedBenchmarkEnvironment()
        {
            RootDirectory = Path.Combine(TempBase, Guid.NewGuid().ToString("N"));
            WorkspaceFilePath = Path.Combine(RootDirectory, "workspace", "workspace.json");
            Directory.CreateDirectory(Path.GetDirectoryName(WorkspaceFilePath)!);
            Directory.CreateDirectory(Path.Combine(RootDirectory, "portals"));
            Directory.CreateDirectory(Path.Combine(RootDirectory, "webview2"));

            WorkspaceManager.SetCustomWorkspaceFilePath(WorkspaceFilePath);
            GuacamolePortalManager.SetCustomPortalsRootDirectory(Path.Combine(RootDirectory, "portals"));
            WebView2EnvironmentPool.SetCustomPortalsUserDataRootDirectory(Path.Combine(RootDirectory, "webview2"));
            WebView2EnvironmentPool.ClearPool();

            // Pré-grava workspace isolado para que _workspaceLoadedFromDisk == true e
            // nenhuma migração de cache legado em %LOCALAPPDATA%\PRDC seja acionada.
            WorkspaceManager.SaveWorkspace(new WorkspaceDocument
            {
                WorkspaceId = Guid.NewGuid(),
                SchemaVersion = WorkspaceManager.CurrentSchemaVersion,
                LastModifiedUtc = DateTime.UtcNow
            });
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            WorkspaceManager.ResetCustomWorkspaceFilePath();
            GuacamolePortalManager.ResetCustomPortalsRootDirectory();
            WebView2EnvironmentPool.ResetCustomPortalsUserDataRootDirectory();
            WebView2EnvironmentPool.ClearPool();

            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }
    }

    private static int RunRdpImportBenchmarks(string? jsonOutputPath)
    {
        InitializeWinForms();
        using IsolatedBenchmarkEnvironment env = new();

        int[] batchSizes = [100, 1_000, 10_000];
        List<object> batchReports = [];

        Console.WriteLine("============================================================");
        Console.WriteLine("PRDC RFC-014 RDP Import Benchmarks (100 / 1.000 / 10.000)");
        Console.WriteLine("============================================================");

        foreach (int count in batchSizes)
        {
            string batchDir = Path.Combine(env.RootDirectory, $"rdp-batch-{count}");
            Directory.CreateDirectory(batchDir);

            const int groupBuckets = 10;
            for (int g = 0; g < groupBuckets; g++)
            {
                Directory.CreateDirectory(Path.Combine(batchDir, $"Site-{g:D2}"));
            }

            for (int i = 0; i < count; i++)
            {
                string groupDir = Path.Combine(batchDir, $"Site-{i % groupBuckets:D2}");
                string filePath = Path.Combine(groupDir, $"SRV-{i:D5}.rdp");
                File.WriteAllText(
                    filePath,
                    $"full address:s:10.{(i / 65025) % 256}.{(i / 255) % 256}.{(i % 254) + 1}\r\n" +
                    $"username:s:user{i}\r\ndesktopwidth:i:1920\r\nredirectclipboard:i:1\r\n",
                    Encoding.UTF8);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memBefore = GC.GetTotalMemory(true);

            using MainForm form = new() { StartHostConnectionOnQuickOpen = false };
            RdgFileSource rdg = RdgFileSource.CreateNew($"Import-{count}");
            form.SetSource(rdg);

            Stopwatch swScan = Stopwatch.StartNew();
            RdpDirectoryScanResult scan = RdpImportService.ScanDirectorySafe(batchDir);
            swScan.Stop();

            Stopwatch swPlan = Stopwatch.StartNew();
            RdpImportPlan plan = RdpImportService.BuildPlan(rdg, rdg.Roots[0], scan.Files, scan.SkippedReparseOrUnsafeCount);
            swPlan.Stop();

            Stopwatch swApply = Stopwatch.StartNew();
            RdpImportSummary summary = form.ApplyRdpImportPlan(plan);
            swApply.Stop();

            long memAfter = GC.GetTotalMemory(false);
            double totalMs = swScan.Elapsed.TotalMilliseconds + swPlan.Elapsed.TotalMilliseconds + swApply.Elapsed.TotalMilliseconds;

            Console.WriteLine(
                $"[{count,5} arquivos] Scan={swScan.Elapsed.TotalMilliseconds,7:F2} ms | Plan={swPlan.Elapsed.TotalMilliseconds,7:F2} ms | Apply+Tree+Index={swApply.Elapsed.TotalMilliseconds,7:F2} ms | Total={totalMs,8:F2} ms | Imported={summary.ConnectionsImported} Groups={summary.GroupsCreated} | HeapDelta={(memAfter - memBefore) / (1024d * 1024d):F2} MB");

            batchReports.Add(new
            {
                Files = count,
                ScanMs = Math.Round(swScan.Elapsed.TotalMilliseconds, 2),
                PlanMs = Math.Round(swPlan.Elapsed.TotalMilliseconds, 2),
                ApplyAndUiMs = Math.Round(swApply.Elapsed.TotalMilliseconds, 2),
                TotalMs = Math.Round(totalMs, 2),
                Imported = summary.ConnectionsImported,
                GroupsCreated = summary.GroupsCreated,
                ManagedHeapDeltaMb = Math.Round((memAfter - memBefore) / (1024d * 1024d), 2)
            });

            Directory.Delete(batchDir, recursive: true);
        }

        if (!string.IsNullOrWhiteSpace(jsonOutputPath))
        {
            string fullOut = Path.GetFullPath(jsonOutputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(
                fullOut,
                JsonSerializer.Serialize(new { TimestampUtc = DateTimeOffset.UtcNow, Batches = batchReports }, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
            Console.WriteLine($"JSON report written to: {fullOut}");
        }

        return 0;
    }
}

internal sealed record EnvironmentSnapshot(
    string OsDescription,
    string OsArchitecture,
    string FrameworkDescription,
    int LogicalProcessors,
    string ProcessorIdentifier,
    double TotalPhysicalMemoryMb);

internal sealed record MemoryMetrics(
    long ManagedHeapBytes,
    long WorkingSetBytes,
    long PrivateMemoryBytes);

internal sealed record MemorySnapshotResult(
    int ConnectionsCount,
    MemoryMetrics BeforeIndexing,
    MemoryMetrics AfterIndexing,
    MemoryMetrics AfterRelease);

internal sealed record BenchmarkSuiteResult(
    string Name,
    string Description,
    string Unit,
    int WarmupIterations,
    int SampleCount,
    double Min,
    double MedianP50,
    double P90,
    double? P95,
    double Max,
    double Mean,
    double[] RawSamples);

internal sealed record BenchmarkRunReport(
    DateTimeOffset TimestampUtc,
    string Configuration,
    string Platform,
    EnvironmentSnapshot Environment,
    IReadOnlyList<BenchmarkSuiteResult> Benchmarks,
    MemorySnapshotResult Memory);
