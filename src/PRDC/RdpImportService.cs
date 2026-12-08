using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;

namespace PRDC;

internal enum RdpImportItemStatus
{
    Ready,
    Duplicate,
    Blocked,
    Invalid
}

internal sealed class RdpImportPlanItem
{
    public required string SourceFilePath { get; init; }
    public required IReadOnlyList<string> RelativeGroupPath { get; init; }
    public required string DisplayName { get; init; }
    public required string HostName { get; init; }
    public required int Port { get; init; }
    public required RdpImportItemStatus Status { get; init; }
    public string StatusReason { get; init; } = string.Empty;
    public required RdpImportMappingResult Mapping { get; init; }
    public bool IncludeInImport { get; set; }
    public string TargetContainerDisplayPath { get; init; } = string.Empty;

    public string TargetGroupDisplay
    {
        get
        {
            string basePath = string.IsNullOrWhiteSpace(TargetContainerDisplayPath)
                ? "(Raiz de destino)"
                : TargetContainerDisplayPath;

            if (RelativeGroupPath.Count == 0)
            {
                return basePath;
            }

            string rel = string.Join(" / ", RelativeGroupPath);
            return string.IsNullOrWhiteSpace(TargetContainerDisplayPath)
                ? rel
                : $"{TargetContainerDisplayPath} / {rel}";
        }
    }
}

internal sealed class RdpImportPlan
{
    public required IConnectionSource TargetSource { get; init; }
    public required RdgNode TargetContainer { get; init; }
    public required IReadOnlyList<RdpImportPlanItem> Items { get; init; }
    public int SkippedSymlinkOrUnsafeCount { get; init; }

    public int TotalFilesAnalyzed => Items.Count;
    public int EligibleCount => Items.Count(i => i.Status == RdpImportItemStatus.Ready);
    public int DuplicateCount => Items.Count(i => i.Status == RdpImportItemStatus.Duplicate);
    public int BlockedCount => Items.Count(i => i.Status == RdpImportItemStatus.Blocked);
    public int InvalidCount => Items.Count(i => i.Status == RdpImportItemStatus.Invalid);
    public int UnsupportedPropertiesTotal => Items.Sum(i => i.Mapping.UnsupportedCount);
    public int UnsupportedInformativeTotal => Items.Sum(i => i.Mapping.UnsupportedInformativeCount);
    public int UnsupportedCriticalTotal => Items.Sum(i => i.Mapping.UnsupportedCriticalCount);
    public int SecurityBlockedPropertiesTotal => Items.Sum(i => i.Mapping.SecurityBlockedCount);
}

internal sealed record RdpImportSummary(
    int FilesAnalyzed,
    int ConnectionsImported,
    int GroupsCreated,
    int DuplicatesIgnored,
    int InvalidFiles,
    int UnsupportedPropertiesCount,
    int SecurityBlockedPropertiesCount,
    int SkippedUnsafePathsCount,
    int BlockedIncompatibleFiles = 0);

internal sealed record DiscoveredRdpFile(
    string FullPath,
    IReadOnlyList<string> RelativeGroupPath);

internal sealed record RdpDirectoryScanResult(
    IReadOnlyList<DiscoveredRdpFile> Files,
    int SkippedReparseOrUnsafeCount);

internal sealed record PreparedRdpImportCandidate(
    string FullPath,
    IReadOnlyList<string> RelativeGroupPath,
    RdpImportMappingResult Mapping);

internal sealed record PreparedRdpBatch(
    IReadOnlyList<PreparedRdpImportCandidate> Candidates,
    int SkippedUnsafeCount);

/// <summary>
/// Coordena descoberta segura, preparação assíncrona sem mutação, detecção de duplicidades
/// (no destino e intra-lote), bloqueio de conexões incompatíveis e aplicação transacional com rollback.
/// </summary>
internal static class RdpImportService
{
    public const int MaxBatchFiles = 20_000;

    public static RdpDirectoryScanResult ScanDirectorySafe(
        string rootDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        string normalizedRoot = Path.GetFullPath(rootDirectory);
        DirectoryInfo rootInfo = new(normalizedRoot);
        if (!rootInfo.Exists)
        {
            throw new DirectoryNotFoundException($"Diretório não encontrado: {normalizedRoot}");
        }

        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("O diretório selecionado é um link simbólico ou junction e não pode ser importado.");
        }

        List<DiscoveredRdpFile> discovered = [];
        HashSet<string> visitedDirectories = new(StringComparer.OrdinalIgnoreCase) { normalizedRoot };
        Queue<(string DirPath, IReadOnlyList<string> RelativeSegments)> queue = new();
        queue.Enqueue((normalizedRoot, Array.Empty<string>()));

        int skippedUnsafe = 0;

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string currentDir, IReadOnlyList<string> segments) = queue.Dequeue();

            IEnumerable<FileInfo> files;
            try
            {
                files = new DirectoryInfo(currentDir)
                    .EnumerateFiles("*.rdp", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skippedUnsafe++;
                continue;
            }

            foreach (FileInfo file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || !IsPathStrictlyInsideRoot(normalizedRoot, file.FullName))
                {
                    skippedUnsafe++;
                    continue;
                }

                if (discovered.Count >= MaxBatchFiles)
                {
                    throw new InvalidOperationException($"O lote excede o limite máximo de {MaxBatchFiles} arquivos .rdp.");
                }

                discovered.Add(new DiscoveredRdpFile(file.FullName, segments));
            }

            IEnumerable<DirectoryInfo> subDirs;
            try
            {
                subDirs = new DirectoryInfo(currentDir)
                    .EnumerateDirectories("*", SearchOption.TopDirectoryOnly)
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skippedUnsafe++;
                continue;
            }

            foreach (DirectoryInfo subDir in subDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0
                    || !IsPathStrictlyInsideRoot(normalizedRoot, subDir.FullName)
                    || !visitedDirectories.Add(subDir.FullName))
                {
                    skippedUnsafe++;
                    continue;
                }

                string[] childSegments = [.. segments, subDir.Name];
                queue.Enqueue((subDir.FullName, childSegments));
            }
        }

        return new RdpDirectoryScanResult(discovered, skippedUnsafe);
    }

    public static PreparedRdpBatch PrepareBatchFromFiles(
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default,
        IProgress<(int Processed, int Total)>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        List<DiscoveredRdpFile> files = [];
        int skippedUnsafe = 0;

        foreach (string rawPath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(rawPath);
            if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                skippedUnsafe++;
                continue;
            }

            if (files.Count >= MaxBatchFiles)
            {
                throw new InvalidOperationException($"O lote excede o limite máximo de {MaxBatchFiles} arquivos .rdp.");
            }

            files.Add(new DiscoveredRdpFile(fullPath, Array.Empty<string>()));
        }

        return PrepareBatch(files, skippedUnsafe, cancellationToken, progress);
    }

    public static PreparedRdpBatch PrepareBatchFromDirectory(
        string rootDirectory,
        CancellationToken cancellationToken = default,
        IProgress<(int Processed, int Total)>? progress = null)
    {
        RdpDirectoryScanResult scan = ScanDirectorySafe(rootDirectory, cancellationToken);
        return PrepareBatch(scan.Files, scan.SkippedReparseOrUnsafeCount, cancellationToken, progress);
    }

    public static PreparedRdpBatch PrepareBatch(
        IReadOnlyList<DiscoveredRdpFile> files,
        int skippedUnsafeCount = 0,
        CancellationToken cancellationToken = default,
        IProgress<(int Processed, int Total)>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(files);

        List<PreparedRdpImportCandidate> candidates = new(files.Count);
        int total = files.Count;

        for (int i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DiscoveredRdpFile entry = files[i];
            RdpParsedFile parsed = RdpFileParser.ParseFile(entry.FullPath);
            RdpImportMappingResult mapping = RdpImportMapper.Map(parsed);
            candidates.Add(new PreparedRdpImportCandidate(entry.FullPath, entry.RelativeGroupPath, mapping));

            if (progress is not null && ((i + 1) % 50 == 0 || i + 1 == total))
            {
                progress.Report((i + 1, total));
            }
        }

        return new PreparedRdpBatch(candidates, skippedUnsafeCount);
    }

    public static RdpImportPlan BuildPlanFromFiles(
        IConnectionSource targetSource,
        RdgNode targetContainer,
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        PreparedRdpBatch batch = PrepareBatchFromFiles(filePaths, cancellationToken);
        return BuildPlanFromPrepared(targetSource, targetContainer, batch, cancellationToken);
    }

    public static RdpImportPlan BuildPlan(
        IConnectionSource targetSource,
        RdgNode targetContainer,
        IReadOnlyList<DiscoveredRdpFile> files,
        int skippedUnsafeCount = 0,
        CancellationToken cancellationToken = default)
    {
        PreparedRdpBatch batch = PrepareBatch(files, skippedUnsafeCount, cancellationToken);
        return BuildPlanFromPrepared(targetSource, targetContainer, batch, cancellationToken);
    }

    public static RdpImportPlan BuildPlanFromPrepared(
        IConnectionSource targetSource,
        RdgNode targetContainer,
        PreparedRdpBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetSource);
        ArgumentNullException.ThrowIfNull(targetContainer);
        ArgumentNullException.ThrowIfNull(batch);

        if (targetContainer.Kind is not (RdgNodeKind.File or RdgNodeKind.Group))
        {
            throw new InvalidOperationException("O nó de destino da importação deve ser um arquivo RDG ou grupo.");
        }

        // Coleta chaves existentes exclusivamente sob o contêiner destino neste RDG (sem colisão entre origens distintas).
        HashSet<(string GroupKey, string HostKey, int Port, string GatewayKey, string LoadBalanceInfo, bool UseRedir)> targetEndpoints = [];
        HashSet<(string GroupKey, string NameKey)> targetNames = [];
        CollectExistingTargets(targetContainer, [], targetEndpoints, targetNames);

        HashSet<(string GroupKey, string HostKey, int Port, string GatewayKey, string LoadBalanceInfo, bool UseRedir)> batchEndpoints = [];
        HashSet<(string GroupKey, string NameKey)> batchNames = [];

        string targetContainerDisplayPath = BuildContainerDisplayPath(targetSource, targetContainer);
        List<RdpImportPlanItem> items = new(batch.Candidates.Count);

        foreach (PreparedRdpImportCandidate candidate in batch.Candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RdpImportMappingResult mapping = candidate.Mapping;

            if (!mapping.IsValid)
            {
                items.Add(new RdpImportPlanItem
                {
                    SourceFilePath = candidate.FullPath,
                    RelativeGroupPath = candidate.RelativeGroupPath,
                    TargetContainerDisplayPath = targetContainerDisplayPath,
                    DisplayName = mapping.DisplayName,
                    HostName = string.Empty,
                    Port = RdpFileParser.DefaultRdpPort,
                    Status = RdpImportItemStatus.Invalid,
                    StatusReason = mapping.ValidationError ?? "Arquivo .rdp inválido.",
                    Mapping = mapping,
                    IncludeInImport = false
                });
                continue;
            }

            if (mapping.HasCriticalIncompatibility)
            {
                items.Add(new RdpImportPlanItem
                {
                    SourceFilePath = candidate.FullPath,
                    RelativeGroupPath = candidate.RelativeGroupPath,
                    TargetContainerDisplayPath = targetContainerDisplayPath,
                    DisplayName = mapping.DisplayName,
                    HostName = mapping.HostName,
                    Port = mapping.Port,
                    Status = RdpImportItemStatus.Blocked,
                    StatusReason = mapping.CriticalBlockReason ?? "Conexão incompatível com requisitos críticos de destino, transporte ou segurança.",
                    Mapping = mapping,
                    IncludeInImport = false
                });
                continue;
            }

            string groupKey = BuildGroupKey(candidate.RelativeGroupPath);
            string hostKey = RdpFileParser.NormalizeHostForComparison(mapping.HostName);
            string gatewayKey = mapping.GatewaySettings.Enabled
                ? RdpFileParser.NormalizeHostForComparison(mapping.GatewaySettings.HostName)
                : string.Empty;
            string lbiKey = mapping.RoutingSettings.LoadBalanceInfo;
            bool useRedirKey = mapping.RoutingSettings.UseRedirectionServerName;
            string nameKey = mapping.DisplayName.Trim().ToUpperInvariant();

            bool existsInTarget = targetEndpoints.Contains((groupKey, hostKey, mapping.Port, gatewayKey, lbiKey, useRedirKey))
                || targetNames.Contains((groupKey, nameKey));
            bool duplicateInBatch = !existsInTarget
                && (batchEndpoints.Contains((groupKey, hostKey, mapping.Port, gatewayKey, lbiKey, useRedirKey))
                    || batchNames.Contains((groupKey, nameKey)));

            if (existsInTarget || duplicateInBatch)
            {
                items.Add(new RdpImportPlanItem
                {
                    SourceFilePath = candidate.FullPath,
                    RelativeGroupPath = candidate.RelativeGroupPath,
                    TargetContainerDisplayPath = targetContainerDisplayPath,
                    DisplayName = mapping.DisplayName,
                    HostName = mapping.HostName,
                    Port = mapping.Port,
                    Status = RdpImportItemStatus.Duplicate,
                    StatusReason = existsInTarget
                        ? "Conexão equivalente já existe no grupo de destino."
                        : "Duplicidade detectada dentro do próprio lote de importação.",
                    Mapping = mapping,
                    IncludeInImport = false
                });
            }
            else
            {
                batchEndpoints.Add((groupKey, hostKey, mapping.Port, gatewayKey, lbiKey, useRedirKey));
                batchNames.Add((groupKey, nameKey));

                List<string> transportNotes = [];
                if (mapping.GatewaySettings.Enabled)
                {
                    transportNotes.Add($"RD Gateway: {mapping.GatewaySettings.HostName}");
                }

                if (!string.IsNullOrEmpty(mapping.RoutingSettings.LoadBalanceInfo))
                {
                    transportNotes.Add("RD Broker");
                }

                if (mapping.RoutingSettings.UseRedirectionServerName)
                {
                    transportNotes.Add("Redir. Servidor");
                }

                string notePrefix = transportNotes.Count > 0 ? string.Join(" + ", transportNotes) : string.Empty;
                string readyReason = mapping.UnsupportedInformativeCount > 0 || mapping.SecurityBlockedCount > 0
                    ? $"{(notePrefix.Length > 0 ? notePrefix + " | " : string.Empty)}Pronto ({mapping.UnsupportedInformativeCount} aviso(s) informativo(s), {mapping.SecurityBlockedCount} descartada(s) por segurança)."
                    : (notePrefix.Length > 0 ? $"Pronto ({notePrefix})." : "Pronto para importar.");

                items.Add(new RdpImportPlanItem
                {
                    SourceFilePath = candidate.FullPath,
                    RelativeGroupPath = candidate.RelativeGroupPath,
                    TargetContainerDisplayPath = targetContainerDisplayPath,
                    DisplayName = mapping.DisplayName,
                    HostName = mapping.HostName,
                    Port = mapping.Port,
                    Status = RdpImportItemStatus.Ready,
                    StatusReason = readyReason,
                    Mapping = mapping,
                    IncludeInImport = true
                });
            }
        }

        return new RdpImportPlan
        {
            TargetSource = targetSource,
            TargetContainer = targetContainer,
            Items = items,
            SkippedSymlinkOrUnsafeCount = batch.SkippedUnsafeCount
        };
    }

    public static RdpImportSummary ApplyPlan(
        RdpImportPlan plan,
        CancellationToken cancellationToken = default,
        int? injectFailureAfterImportedCount = null)
    {
        (RdpImportSummary summary, _) = ApplyPlanTransactional(plan, cancellationToken, injectFailureAfterImportedCount);
        return summary;
    }

    internal static (RdpImportSummary Summary, Action Rollback) ApplyPlanTransactional(
        RdpImportPlan plan,
        CancellationToken cancellationToken = default,
        int? injectFailureAfterImportedCount = null)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.TargetSource.IsReadOnly)
        {
            throw new InvalidOperationException("A origem de destino é somente leitura.");
        }

        if (plan.TargetSource is RdgFileSource { IsMissing: true })
        {
            throw new InvalidOperationException("O arquivo RDG de destino não está disponível no disco.");
        }

        List<XElement> createdElements = [];
        bool previousDocDirty = plan.TargetSource.Document.IsDirty;
        RdgFileSource? rdgSource = plan.TargetSource as RdgFileSource;
        bool previousSourceExplicitDirty = rdgSource?.IsExplicitlyDirty ?? false;
        int importedCount = 0;
        int createdGroupsCount = 0;

        // Cache local de grupos sob o targetContainer para evitar buscas lineares repetidas em lotes grandes.
        Dictionary<(XElement Parent, string GroupName), RdgNode> groupCache = new(GroupLookupComparer.Instance);
        SeedGroupCache(plan.TargetContainer, groupCache);

        void RollbackChanges()
        {
            for (int i = createdElements.Count - 1; i >= 0; i--)
            {
                XElement element = createdElements[i];
                if (element.Parent is not null)
                {
                    element.Remove();
                }
            }

            if (rdgSource is not null)
            {
                rdgSource.RestoreDirtyState(previousSourceExplicitDirty, previousDocDirty);
            }
            else
            {
                plan.TargetSource.Document.RestoreDirtyState(previousDocDirty);
            }
        }

        try
        {
            foreach (RdpImportPlanItem item in plan.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!item.IncludeInImport
                    || item.Status is RdpImportItemStatus.Invalid or RdpImportItemStatus.Blocked)
                {
                    continue;
                }

                RdgNode currentParent = plan.TargetContainer;
                foreach (string segment in item.RelativeGroupPath)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string trimmedSegment = segment.Trim();
                    if (trimmedSegment.Length == 0)
                    {
                        continue;
                    }

                    if (!groupCache.TryGetValue((currentParent.Element, trimmedSegment), out RdgNode? existingGroup))
                    {
                        existingGroup = plan.TargetSource.Document.AddGroup(currentParent, trimmedSegment);
                        createdElements.Add(existingGroup.Element);
                        groupCache[(currentParent.Element, trimmedSegment)] = existingGroup;
                        createdGroupsCount++;
                    }

                    currentParent = existingGroup;
                }

                RdgNode createdServer = plan.TargetSource.Document.AddServer(
                    currentParent,
                    item.DisplayName,
                    item.HostName,
                    item.Mapping.GatewaySettings,
                    item.Mapping.RoutingSettings);
                createdElements.Add(createdServer.Element);
                importedCount++;

                if (injectFailureAfterImportedCount.HasValue && importedCount >= injectFailureAfterImportedCount.Value)
                {
                    throw new InvalidOperationException("Falha controlada injetada durante a aplicação em lote da importação RDP.");
                }
            }

            if (importedCount > 0 || createdGroupsCount > 0)
            {
                plan.TargetSource.MarkModified();
            }

            int duplicatesIgnored = plan.Items.Count(i => i.Status == RdpImportItemStatus.Duplicate && !i.IncludeInImport);
            RdpImportSummary summary = new(
                FilesAnalyzed: plan.TotalFilesAnalyzed,
                ConnectionsImported: importedCount,
                GroupsCreated: createdGroupsCount,
                DuplicatesIgnored: duplicatesIgnored,
                InvalidFiles: plan.InvalidCount,
                UnsupportedPropertiesCount: plan.UnsupportedPropertiesTotal,
                SecurityBlockedPropertiesCount: plan.SecurityBlockedPropertiesTotal,
                SkippedUnsafePathsCount: plan.SkippedSymlinkOrUnsafeCount,
                BlockedIncompatibleFiles: plan.BlockedCount);

            return (summary, RollbackChanges);
        }
        catch
        {
            RollbackChanges();
            throw;
        }
    }

    private static void CollectExistingTargets(
        RdgNode container,
        List<string> relativeSegments,
        HashSet<(string GroupKey, string HostKey, int Port, string GatewayKey, string LoadBalanceInfo, bool UseRedir)> endpoints,
        HashSet<(string GroupKey, string NameKey)> names)
    {
        string groupKey = BuildGroupKey(relativeSegments);
        foreach (RdgNode child in container.Children)
        {
            if (child.Kind == RdgNodeKind.Server)
            {
                string host = RdpFileParser.NormalizeHostForComparison(child.HostName);
                string name = child.Name.Trim().ToUpperInvariant();
                RdpGatewaySettings existingGw = child.EffectiveGatewaySettings;
                string gwKey = existingGw.Enabled && !existingGw.HasUnsupportedConfiguration
                    ? RdpFileParser.NormalizeHostForComparison(existingGw.HostName)
                    : string.Empty;
                RdpConnectionRoutingSettings existingRouting = child.EffectiveRoutingSettings;
                string lbiKey = !existingRouting.HasUnsupportedConfiguration
                    ? existingRouting.LoadBalanceInfo
                    : string.Empty;
                bool useRedirKey = !existingRouting.HasUnsupportedConfiguration
                    && existingRouting.UseRedirectionServerName;

                if (host.Length > 0)
                {
                    endpoints.Add((groupKey, host, RdpFileParser.DefaultRdpPort, gwKey, lbiKey, useRedirKey));
                }

                if (name.Length > 0)
                {
                    names.Add((groupKey, name));
                }
            }
            else if (child.Kind == RdgNodeKind.Group)
            {
                relativeSegments.Add(child.Name);
                CollectExistingTargets(child, relativeSegments, endpoints, names);
                relativeSegments.RemoveAt(relativeSegments.Count - 1);
            }
        }
    }

    private static string BuildContainerDisplayPath(IConnectionSource targetSource, RdgNode targetContainer)
    {
        if (targetContainer.Kind == RdgNodeKind.File)
        {
            return $"(Raiz: {targetSource.DisplayName})";
        }

        Stack<string> segments = new();
        XElement? current = targetContainer.Element;
        while (current is not null)
        {
            RdgNode? node = RdgNode.Create(current);
            if (node is null || node.Kind == RdgNodeKind.File)
            {
                break;
            }

            if (node.Kind == RdgNodeKind.Group)
            {
                segments.Push(node.Name);
            }

            current = current.Parent;
        }

        return segments.Count > 0
            ? string.Join(" / ", segments)
            : $"(Raiz: {targetSource.DisplayName})";
    }

    private static void SeedGroupCache(
        RdgNode container,
        Dictionary<(XElement Parent, string GroupName), RdgNode> cache)
    {
        foreach (RdgNode child in container.Children)
        {
            if (child.Kind == RdgNodeKind.Group)
            {
                cache[(container.Element, child.Name.Trim())] = child;
                SeedGroupCache(child, cache);
            }
        }
    }

    private static string BuildGroupKey(IReadOnlyList<string> segments)
    {
        return segments.Count == 0
            ? string.Empty
            : string.Join("/", segments.Select(s => s.Trim().ToUpperInvariant()));
    }

    private static bool IsPathStrictlyInsideRoot(string normalizedRoot, string candidatePath)
    {
        string fullCandidate = Path.GetFullPath(candidatePath);
        string rootWithSeparator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class GroupLookupComparer : IEqualityComparer<(XElement Parent, string GroupName)>
    {
        public static readonly GroupLookupComparer Instance = new();

        public bool Equals((XElement Parent, string GroupName) x, (XElement Parent, string GroupName) y)
        {
            return ReferenceEquals(x.Parent, y.Parent)
                && string.Equals(x.GroupName, y.GroupName, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode((XElement Parent, string GroupName) obj)
        {
            return HashCode.Combine(
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Parent),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.GroupName));
        }
    }
}
