using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Integration;

[TestClass]
[TestCategory("WinForms")]
public sealed class RdpImportIntegrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void DirectoryImport_ConvertsFoldersToGroupsIgnoresDuplicatesByDefaultAndPreservesOriginals()
    {
        using IsolatedTestEnvironment env = new();
        string importRoot = Path.Combine(env.RootDirectory, "rdp-import");
        string prodDbDir = Path.Combine(importRoot, "Prod", "SQL");
        string homolDir = Path.Combine(importRoot, "Homol");
        Directory.CreateDirectory(prodDbDir);
        Directory.CreateDirectory(homolDir);

        string sql1 = Path.Combine(prodDbDir, "SQL-01.rdp");
        string sql2 = Path.Combine(prodDbDir, "SQL-DUP.rdp");
        string app1 = Path.Combine(homolDir, "APP-01.rdp");
        string bad1 = Path.Combine(homolDir, "CORRUPT.rdp");

        File.WriteAllText(sql1, "full address:s:192.0.2.10\nredirectclipboard:i:1\npassword 51:b:DEADBEEF\n");
        File.WriteAllText(sql2, "full address:s:192.0.2.10\n"); // Mesmo endereço no mesmo grupo -> duplicidade
        File.WriteAllText(app1, "full address:s:198.51.100.20\n");
        File.WriteAllText(bad1, "username:s:no_host\n");

        string originalSql1Content = File.ReadAllText(sql1);

        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);
        RdgFileSource targetRdg = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "corp.rdg", doc =>
        {
            doc.UpdateGroup(doc.Roots[0], "Corp");
            RdgNode existingGroup = doc.AddGroup(doc.Roots[0], "Existing");
            doc.AddServer(existingGroup, "PRE-EXISTING", "192.0.2.250");
        });
        targetRdg.MarkClean();

        // Outra origem com servidor homônimo NÃO deve causar falsa duplicidade global.
        RdgFileSource otherRdg = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "other.rdg", doc =>
        {
            RdgNode grp = doc.AddGroup(doc.Roots[0], "Homol");
            doc.AddServer(grp, "APP-01", "198.51.100.20");
        });

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.OpenDocument(otherRdg.Document.FilePath!);
        IConnectionSource? openedTarget = form.OpenDocument(targetRdg.Document.FilePath!);
        Assert.IsNotNull(openedTarget);
        RdgFileSource liveTarget = (RdgFileSource)openedTarget;

        // Favorita o servidor existente para validar preservação após importação em lote.
        XElement existingServer = SyntheticDataFactory.FindServerElementByDisplayName(liveTarget.Document, "PRE-EXISTING");
        TreeNode? existingTreeNode = WinFormsTestHelper.FindTreeNodeForServer(form.ConnectionTree.Nodes, existingServer);
        Assert.IsNotNull(existingTreeNode);
        form.ConnectionTree.SelectedNode = existingTreeNode;
        form.ToggleFavoriteForSelectedNode();
        FavoriteEntry favBefore = form.FavoriteManager.Favorites.Single();

        RdpDirectoryScanResult scan = RdpImportService.ScanDirectorySafe(importRoot, TestContext.CancellationToken);
        Assert.HasCount(4, scan.Files);

        RdpImportPlan plan = RdpImportService.BuildPlan(liveTarget, liveTarget.Roots[0], scan.Files, scan.SkippedReparseOrUnsafeCount);
        Assert.AreEqual(4, plan.TotalFilesAnalyzed);
        Assert.AreEqual(2, plan.EligibleCount);
        Assert.AreEqual(1, plan.DuplicateCount);
        Assert.AreEqual(1, plan.InvalidCount);
        Assert.IsFalse(liveTarget.IsDirty); // Planejamento não muta o RDG.

        RdpImportSummary summary = form.ApplyRdpImportPlan(plan);
        Assert.AreEqual(4, summary.FilesAnalyzed);
        Assert.AreEqual(2, summary.ConnectionsImported);
        Assert.AreEqual(3, summary.GroupsCreated); // Prod, SQL, Homol
        Assert.AreEqual(1, summary.DuplicatesIgnored);
        Assert.AreEqual(1, summary.InvalidFiles);
        Assert.IsTrue(liveTarget.IsDirty);

        // Quick Open / SearchCatalog atualizado imediatamente.
        Assert.IsNotEmpty(form.SearchCatalog.Search("SQL-01"));
        Assert.IsNotEmpty(form.SearchCatalog.Search("APP-01"));
        Assert.IsEmpty(form.SearchCatalog.Search("SQL-DUP"));

        // Favorito preexistente e identidade XML preservados.
        FavoriteResolutionResult favRes = form.FavoriteManager.ResolveFavorite(favBefore, form.Sources);
        Assert.IsTrue(favRes.IsValid);
        Assert.AreSame(existingServer, favRes.ServerElement);

        // Arquivo original não modificado nem copiado para o workspace.
        Assert.AreEqual(originalSql1Content, File.ReadAllText(sql1));

        // Salvar e reabrir em novo MainForm confirma persistência completa dos grupos e servidores importados.
        liveTarget.Save();
        form.SaveCurrentWorkspace();
        string savedPath = liveTarget.FilePath!;

        using RdgFileSource reloaded = RdgFileSource.Load(savedPath);
        XElement reloadedSql = SyntheticDataFactory.FindServerElementByDisplayName(reloaded.Document, "SQL-01");
        Assert.AreEqual("192.0.2.10", RdgNode.Create(reloadedSql)!.HostName);
        XElement reloadedApp = SyntheticDataFactory.FindServerElementByDisplayName(reloaded.Document, "APP-01");
        Assert.AreEqual("198.51.100.20", RdgNode.Create(reloadedApp)!.HostName);
    }

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void ApplyPlan_RollbackOnFailure_RestoresXmlAndDirtyStateAndPreservesExistingElements()
    {
        using IsolatedTestEnvironment env = new();
        string dir = Path.Combine(env.RootDirectory, "rdp-rb");
        Directory.CreateDirectory(dir);

        string f1 = Path.Combine(dir, "RB-01.rdp");
        string f2 = Path.Combine(dir, "RB-02.rdp");
        File.WriteAllText(f1, "full address:s:192.0.2.11\n");
        File.WriteAllText(f2, "full address:s:192.0.2.12\n");

        string rdgDir = Path.Combine(env.RootDirectory, "rdg");
        Directory.CreateDirectory(rdgDir);
        RdgFileSource rdg = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "rb.rdg", doc =>
        {
            RdgNode grp = doc.AddGroup(doc.Roots[0], "Base");
            doc.AddServer(grp, "KEEP-ME", "192.0.2.1");
        });
        rdg.MarkClean();
        rdg.Document.RestoreDirtyState(false);

        XElement keepElement = SyntheticDataFactory.FindServerElementByDisplayName(rdg.Document, "KEEP-ME");

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        RdgFileSource opened = (RdgFileSource)form.OpenDocument(rdg.Document.FilePath!)!;
        XElement keepAfterOpen = SyntheticDataFactory.FindServerElementByDisplayName(opened.Document, "KEEP-ME");
        Assert.IsFalse(opened.IsDirty);

        RdpImportPlan plan = RdpImportService.BuildPlanFromFiles(opened, opened.Roots[0], [f1, f2]);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            form.ApplyRdpImportPlan(plan, injectFailureAfterImportedCount: 1));

        // Rollback completo: nenhum servidor novo criado, documento limpo, elemento original preservado.
        Assert.IsFalse(opened.IsDirty);
        Assert.IsEmpty(form.SearchCatalog.Search("RB-01"));
        Assert.IsEmpty(form.SearchCatalog.Search("RB-02"));
        Assert.AreSame(keepAfterOpen, SyntheticDataFactory.FindServerElementByDisplayName(opened.Document, "KEEP-ME"));
        Assert.HasCount(1, opened.Roots[0].Children);
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(20_000, CooperativeCancellation = true)]
    public async Task BatchImport_PreservesActiveSessionsAcrossMainAndSecondaryWindows()
    {
        using IsolatedTestEnvironment env = new();
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Live",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("g1", "GUAC-LIVE-01", "203.0.113.10"));

        string rdpDir = Path.Combine(env.RootDirectory, "rdp-files");
        Directory.CreateDirectory(rdpDir);
        string[] paths = Enumerable.Range(1, 250)
            .Select(i =>
            {
                string p = Path.Combine(rdpDir, $"SRV-BATCH-{i:D3}.rdp");
                File.WriteAllText(p, $"full address:s:192.0.{(i / 250) + 1}.{(i % 250) + 1}\n");
                return p;
            })
            .ToArray();

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.RegisterOrReplaceGuacamoleSource(portal);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        RdpSession liveSession = form.GetOrCreateSession(RdgNode.Create(
            SyntheticDataFactory.FindServerElementByDisplayName(portal.Document, "GUAC-LIVE-01"))!);
        SessionWindowForm? secondary = form.DetachSessionToNewWindow(liveSession);
        Assert.IsNotNull(secondary);
        IntPtr containerHwnd = liveSession.Container.Handle;
        Guid sessionId = liveSession.Context!.SessionId;

        var (rdgSource, rdgContainer) = form.EnsureWritableRdgTargetForImport();
        RdpImportPlan plan = RdpImportService.BuildPlanFromFiles(rdgSource, rdgContainer, paths);
        RdpImportSummary summary = form.ApplyRdpImportPlan(plan);

        Assert.AreEqual(250, summary.ConnectionsImported);
        Assert.HasCount(1, form.SearchCatalog.Search("SRV-BATCH-250"));

        // Sessão aberta na janela secundária permanece intacta após importação em lote.
        Assert.IsFalse(liveSession.IsDisposed);
        Assert.AreSame(secondary, form.WindowManager.GetWindowForSession(liveSession));
        Assert.AreEqual(containerHwnd, liveSession.Container.Handle);
        Assert.AreEqual(sessionId, liveSession.Context.SessionId);

        rdgSource.MarkClean();
        rdgSource.Document.RestoreDirtyState(false);
        form.Close();
        Application.DoEvents();
    }

    [TestMethod]
    public void ScanDirectorySafe_RejectsReparsePointsAndTraversal()
    {
        using IsolatedTestEnvironment env = new();
        string root = Path.Combine(env.RootDirectory, "scan-safe");
        string sub = Path.Combine(root, "Sub");
        Directory.CreateDirectory(sub);
        string validFile = Path.Combine(sub, "OK.rdp");
        File.WriteAllText(validFile, "full address:s:192.0.2.5\n");

        // Cria um arquivo fora da raiz para tentar symlink/junction se o SO permitir sem elevação.
        string outsideDir = Path.Combine(env.RootDirectory, "outside");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "SECRET.rdp"), "full address:s:192.0.2.99\n");

        string linkDir = Path.Combine(root, "LinkedOutside");
        bool linkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, outsideDir);
            linkCreated = true;
        }
        catch
        {
            // Em sistemas sem Developer Mode/privilégio de symlink, testamos ao menos o fluxo normal + raiz inválida.
        }

        RdpDirectoryScanResult scan = RdpImportService.ScanDirectorySafe(root);
        Assert.HasCount(1, scan.Files);
        Assert.AreEqual(validFile, scan.Files[0].FullPath);
        if (linkCreated)
        {
            Assert.IsGreaterThanOrEqualTo(1, scan.SkippedReparseOrUnsafeCount);
        }

        // Incluir duplicidade explicitamente no plano funciona quando autorizado pelo usuário.
        using RdgFileSource rdg = RdgFileSource.CreateNew("ExplicitDup");
        rdg.Document.AddServer(rdg.Roots[0], "OK", "192.0.2.5");
        RdpImportPlan dupPlan = RdpImportService.BuildPlanFromFiles(rdg, rdg.Roots[0], [validFile]);
        Assert.AreEqual(1, dupPlan.DuplicateCount);
        Assert.IsFalse(dupPlan.Items[0].IncludeInImport);

        dupPlan.Items[0].IncludeInImport = true;
        RdpImportSummary summary = RdpImportService.ApplyPlan(dupPlan);
        Assert.AreEqual(1, summary.ConnectionsImported);
        Assert.AreEqual(0, summary.DuplicatesIgnored);
    }

    [STATestMethod(UseSTASynchronizationContext = true)]
    [Timeout(25_000, CooperativeCancellation = true)]
    public async Task InteractivePreviewFlow_CancelDuringScanAndCancelAfterStagedNewRdg_ProducesZeroMutations()
    {
        using IsolatedTestEnvironment env = new();
        string rdpDir = Path.Combine(env.RootDirectory, "rdp-staged");
        Directory.CreateDirectory(rdpDir);
        string okFile = Path.Combine(rdpDir, "SRV-OK.rdp");
        string blockedFile = Path.Combine(rdpDir, "SRV-PORT3395.rdp");
        File.WriteAllText(okFile, "full address:s:192.0.2.77\n");
        File.WriteAllText(blockedFile, "full address:s:192.0.2.78:3395\n");

        // Cenário 1: Workspace sem RDG aberto (apenas Guacamole); cancelamento durante o progresso NÃO cria RDG órfão.
        GuacamoleInventorySource portal = await WinFormsTestHelper.SaveAndMaterializeIsolatedGuacamolePortalAsync(
            Guid.NewGuid(),
            "Portal-Only",
            SyntheticDataFactory.DefaultGuacamoleBaseUrl,
            TestContext.CancellationToken,
            ("g1", "GUAC-01", "203.0.113.50"));

        using MainForm formNoRdg = WinFormsTestHelper.CreateIsolatedMainForm(env);
        formNoRdg.RegisterOrReplaceGuacamoleSource(portal);
        formNoRdg.Opacity = 0;
        formNoRdg.ShowInTaskbar = false;
        formNoRdg.Show();
        Application.DoEvents();

        int sourcesBeforeCancel = formNoRdg.Sources.Count;
        Assert.AreEqual(1, sourcesBeforeCancel);

        RdpImportSummary? canceledScanResult = await formNoRdg.ExecuteRdpImportFlowForTestingAsync(
            "Analisando lote...",
            prepareBatch: (ct, _) =>
            {
                while (!ct.IsCancellationRequested)
                {
                    Thread.Sleep(10);
                }

                ct.ThrowIfCancellationRequested();
                return default!;
            },
            onProgressShown: progressDlg =>
            {
                // Simula usuário fechando a janela de progresso (X / Alt+F4 / Cancelar).
                progressDlg.BeginInvoke(new Action(progressDlg.Close));
            });

        Assert.IsNull(canceledScanResult);
        Assert.HasCount(1, formNoRdg.Sources);
        Assert.AreSame(portal, formNoRdg.Sources[0]);
        Assert.IsEmpty(formNoRdg.SearchCatalog.Search("SRV-OK"));

        // Cenário 2: Workspace com RDG existente; usuário escolhe '<Novo arquivo RDG...>' na prévia e depois CANCELA.
        string rdgDir = Path.Combine(env.RootDirectory, "rdg-existing");
        Directory.CreateDirectory(rdgDir);
        RdgFileSource savedRdg = SyntheticDataFactory.CreateSavedRdgFileSource(rdgDir, "prod.rdg", doc =>
        {
            doc.AddServer(doc.Roots[0], "PROD-BASE", "192.0.2.1");
        });
        savedRdg.MarkClean();
        savedRdg.Document.RestoreDirtyState(false);

        using MainForm formWithRdg = WinFormsTestHelper.CreateIsolatedMainForm(env);
        RdgFileSource openedRdg = (RdgFileSource)formWithRdg.OpenDocument(savedRdg.Document.FilePath!)!;
        formWithRdg.Opacity = 0;
        formWithRdg.ShowInTaskbar = false;
        formWithRdg.Show();
        Application.DoEvents();

        RdpImportSummary? canceledPreviewResult = await formWithRdg.ExecuteRdpImportFlowForTestingAsync(
            "Analisando arquivos...",
            prepareBatch: (ct, progress) => RdpImportService.PrepareBatchFromFiles([okFile, blockedFile], ct, progress),
            previewInteractionOverride: preview =>
            {
                Assert.AreEqual(2, preview.PreviewRowCount);
                Assert.AreEqual(1, preview.CurrentPlan.EligibleCount);
                Assert.AreEqual(1, preview.CurrentPlan.BlockedCount);

                // Troca para '<Novo arquivo RDG...>' e em seguida cancela o diálogo!
                preview.SelectCreateNewSourceOptionForTesting();
                Assert.AreNotSame(openedRdg, preview.CurrentPlan.TargetSource);
                return DialogResult.Cancel;
            });

        Assert.IsNull(canceledPreviewResult);
        Assert.HasCount(1, formWithRdg.Sources);
        Assert.AreSame(openedRdg, formWithRdg.ActiveSource);
        Assert.IsFalse(openedRdg.IsDirty);
        Assert.IsEmpty(formWithRdg.SearchCatalog.Search("SRV-OK"));

        // Cenário 3: Confirmação com '<Novo arquivo RDG...>' registra efetivamente apenas na confirmação bem-sucedida.
        RdpImportSummary? committedNewRdgResult = await formWithRdg.ExecuteRdpImportFlowForTestingAsync(
            "Analisando arquivos...",
            prepareBatch: (ct, progress) => RdpImportService.PrepareBatchFromFiles([okFile, blockedFile], ct, progress),
            previewInteractionOverride: preview =>
            {
                preview.SelectCreateNewSourceOptionForTesting();
                return DialogResult.OK;
            });

        Assert.IsNotNull(committedNewRdgResult);
        Assert.AreEqual(1, committedNewRdgResult.ConnectionsImported);
        Assert.AreEqual(1, committedNewRdgResult.BlockedIncompatibleFiles);
        Assert.HasCount(2, formWithRdg.Sources);
        Assert.HasCount(1, formWithRdg.SearchCatalog.Search("SRV-OK"));
        Assert.IsEmpty(formWithRdg.SearchCatalog.Search("SRV-PORT3395"));

        foreach (RdgFileSource src in formWithRdg.Sources.OfType<RdgFileSource>())
        {
            src.RestoreDirtyState(false, false);
        }

        formNoRdg.Close();
        formWithRdg.Close();
        Application.DoEvents();
    }

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void TransactionalIntegrity_IntraBatchDuplicatesRdgInheritanceAndCatalogConsistencyAfterFailure()
    {
        using IsolatedTestEnvironment env = new();
        string rdgPath = Path.Combine(env.RootDirectory, "inherited.rdg");

        // RDG com propriedades herdadas reais do RDCMan (logonCredentials, connectionSettings, gatewaySettings)
        string inheritedRdgXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <RDCMan programVersion="2.93" schemaVersion="3">
              <file>
                <credentialsProfiles />
                <properties>
                  <expanded>True</expanded>
                  <name>InheritedCorp</name>
                </properties>
                <logonCredentials inherit="None">
                  <profileName scope="Local">Custom</profileName>
                  <userName>corp_ops</userName>
                  <domain>CORP</domain>
                </logonCredentials>
                <group>
                  <properties>
                    <expanded>True</expanded>
                    <name>DB</name>
                  </properties>
                  <connectionSettings inherit="None">
                    <connectToConsole>False</connectToConsole>
                    <port>3389</port>
                  </connectionSettings>
                  <server>
                    <properties>
                      <displayName>EXISTING-IPV6</displayName>
                      <name>2001:0db8:0000:0000:0000:0000:0000:0001</name>
                    </properties>
                  </server>
                </group>
              </file>
            </RDCMan>
            """;
        File.WriteAllText(rdgPath, inheritedRdgXml);

        string batchDir = Path.Combine(env.RootDirectory, "batch");
        string dbSubDir = Path.Combine(batchDir, "DB");
        Directory.CreateDirectory(dbSubDir);

        // 1. Item bloqueado (porta 3391) com mesmo nome/IP de um item válido posterior NÃO deve mascarar o válido como duplicidade!
        File.WriteAllText(Path.Combine(dbSubDir, "01-BLOCKED.rdp"), "full address:s:192.0.2.88:3391\n");
        // 2. Duplicata IPv6 canônica contra EXISTING-IPV6 no destino (2001:db8::1 == 2001:0db8::0001)
        File.WriteAllText(Path.Combine(dbSubDir, "02-DUP-TARGET-IPV6.rdp"), "full address:s:[2001:db8::1]:3389\n");
        // 3. Item válido 1
        File.WriteAllText(Path.Combine(dbSubDir, "03-NEW-SQL-A.rdp"), "full address:s:192.0.2.88\n");
        // 4. Duplicata intra-lote (mesmo host 192.0.2.88 no mesmo grupo DB)
        File.WriteAllText(Path.Combine(dbSubDir, "04-DUP-BATCH.rdp"), "full address:s:192.0.2.88\n");
        // 5. Item válido 2
        File.WriteAllText(Path.Combine(dbSubDir, "05-NEW-SQL-B.rdp"), "full address:s:192.0.2.89\n");

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        RdgFileSource opened = (RdgFileSource)form.OpenDocument(rdgPath)!;
        XElement existingIpv6Element = SyntheticDataFactory.FindServerElementByDisplayName(opened.Document, "EXISTING-IPV6");
        Assert.IsFalse(opened.IsDirty);

        RdpDirectoryScanResult scan = RdpImportService.ScanDirectorySafe(batchDir);
        RdpImportPlan plan = RdpImportService.BuildPlan(opened, opened.Roots[0], scan.Files);

        Assert.AreEqual(5, plan.TotalFilesAnalyzed);
        Assert.AreEqual(1, plan.BlockedCount);
        Assert.AreEqual(2, plan.DuplicateCount);
        Assert.AreEqual(2, plan.EligibleCount);

        RdpImportPlanItem targetDup = plan.Items.Single(i => i.DisplayName == "02-DUP-TARGET-IPV6");
        Assert.Contains("destino", targetDup.StatusReason, StringComparison.OrdinalIgnoreCase);

        RdpImportPlanItem batchDup = plan.Items.Single(i => i.DisplayName == "04-DUP-BATCH");
        Assert.Contains("lote", batchDup.StatusReason, StringComparison.OrdinalIgnoreCase);

        // Falha no 2º item válido: deve reverter XML, IsDirty, manter árvore e catálogo limpos e preservar elementos herdados!
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            form.ApplyRdpImportPlan(plan, injectFailureAfterImportedCount: 2));

        Assert.IsFalse(opened.IsDirty);
        Assert.IsFalse(opened.Document.IsDirty);
        Assert.AreSame(existingIpv6Element, SyntheticDataFactory.FindServerElementByDisplayName(opened.Document, "EXISTING-IPV6"));
        Assert.IsEmpty(form.SearchCatalog.Search("03-NEW-SQL-A"));
        Assert.IsEmpty(form.SearchCatalog.Search("05-NEW-SQL-B"));

        // Agora aplica sem falha e verifica preservação integral das tags herdadas do RDCMan.
        RdpImportSummary summary = form.ApplyRdpImportPlan(plan);
        Assert.AreEqual(2, summary.ConnectionsImported);
        Assert.AreEqual(0, summary.GroupsCreated); // Reutilizou o grupo DB existente sem duplicar!
        Assert.AreEqual(1, summary.BlockedIncompatibleFiles);
        Assert.AreEqual(2, summary.DuplicatesIgnored);

        string savedCheckPath = Path.Combine(env.RootDirectory, "inherited-saved.rdg");
        opened.SaveAs(savedCheckPath);
        string savedXml = File.ReadAllText(savedCheckPath);
        Assert.Contains("<logonCredentials inherit=\"None\">", savedXml, StringComparison.Ordinal);
        Assert.Contains("<connectionSettings inherit=\"None\">", savedXml, StringComparison.Ordinal);
        Assert.Contains("03-NEW-SQL-A", savedXml, StringComparison.Ordinal);
        Assert.Contains("05-NEW-SQL-B", savedXml, StringComparison.Ordinal);
        Assert.DoesNotContain("01-BLOCKED", savedXml, StringComparison.Ordinal);
    }

    [STATestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void UiResponsiveness_LargeBatch1000Files_AsyncPreparationInMemoryRebuildAndSinglePassTreeUpdate()
    {
        using IsolatedTestEnvironment env = new();
        string batchDir = Path.Combine(env.RootDirectory, "batch-1000");
        for (int g = 0; g < 5; g++)
        {
            Directory.CreateDirectory(Path.Combine(batchDir, $"Cluster-{g:D2}"));
        }

        for (int i = 0; i < 1000; i++)
        {
            string sub = Path.Combine(batchDir, $"Cluster-{i % 5:D2}");
            File.WriteAllText(
                Path.Combine(sub, $"NODE-{i:D4}.rdp"),
                $"full address:s:10.20.{(i / 250) % 256}.{(i % 250) + 1}\r\ndesktopwidth:i:1920\r\n");
        }

        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        form.OpenDocument(CreateSavedEmptyRdg(env.RootDirectory, "target-b.rdg"));

        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();

        int progressReports = 0;
        long inMemoryRebuildElapsedMs = 0;

        RdpImportSummary? summary = form.ExecuteRdpImportFlowForTestingAsync(
            "Analisando 1.000 arquivos...",
            prepareBatch: (ct, progress) =>
            {
                RdpDirectoryScanResult scan = RdpImportService.ScanDirectorySafe(batchDir, ct);
                return RdpImportService.PrepareBatch(
                    scan.Files,
                    scan.SkippedReparseOrUnsafeCount,
                    ct,
                    new SyncCounterProgress(r =>
                    {
                        Interlocked.Increment(ref progressReports);
                        progress.Report(r);
                    }));
            },
            previewInteractionOverride: preview =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                preview.SelectCreateNewSourceOptionForTesting();
                sw.Stop();
                inMemoryRebuildElapsedMs = sw.ElapsedMilliseconds;
                return DialogResult.OK;
            }).GetAwaiter().GetResult();

        Assert.IsNotNull(summary);
        Assert.AreEqual(1000, summary.ConnectionsImported);
        Assert.AreEqual(5, summary.GroupsCreated);
        Assert.IsGreaterThan(0, progressReports);
        Assert.IsLessThan(500, inMemoryRebuildElapsedMs, $"Rebuild em memória na UI levou {inMemoryRebuildElapsedMs} ms.");
        Assert.HasCount(1, form.SearchCatalog.Search("NODE-0999"));

        foreach (RdgFileSource src in form.Sources.OfType<RdgFileSource>())
        {
            src.RestoreDirtyState(false, false);
        }

        form.Close();
        Application.DoEvents();
    }

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void Bug10_PreviewDialog_ImportAndCancelButtonsRemainVisibleAccessibleAndEnabledAcrossResizeAndThemes()
    {
        using IsolatedTestEnvironment env = new();
        string rdpDir = Path.Combine(env.RootDirectory, "bug10-rdp");
        Directory.CreateDirectory(rdpDir);

        string validFile = Path.Combine(rdpDir, "VALID-01.rdp");
        string blockedFile = Path.Combine(rdpDir, "BLOCKED-PORT.rdp");
        File.WriteAllText(validFile, "full address:s:192.0.2.40\ndesktopwidth:i:1920\nredirectdrives:i:1\n");
        File.WriteAllText(blockedFile, "full address:s:192.0.2.41:3399\n");

        using RdgFileSource rdg = RdgFileSource.CreateNew("PreviewLayoutTarget");
        PreparedRdpBatch mixedBatch = RdpImportService.PrepareBatchFromFiles([validFile, blockedFile]);
        RdpImportPlan mixedPlan = RdpImportService.BuildPlanFromPrepared(rdg, rdg.Roots[0], mixedBatch);

        using (RdpImportPreviewDialog preview = new(
            [rdg],
            mixedPlan,
            (src, container) => RdpImportService.BuildPlanFromPrepared(src, container, mixedBatch)))
        {
            preview.Opacity = 0;
            preview.ShowInTaskbar = false;
            preview.Show();
            Application.DoEvents();

            Assert.AreSame(preview.ImportButtonControl, preview.AcceptButton);
            Assert.AreSame(preview.CancelButtonControl, preview.CancelButton);
            Assert.IsTrue(preview.ImportButtonControl.Enabled);
            Assert.IsTrue(preview.CancelButtonControl.Enabled);

            Size[] testSizes = [preview.MinimumSize, new Size(1040, 620), new Size(1280, 720)];
            foreach (Size size in testSizes)
            {
                preview.Size = size;
                preview.PerformLayout();
                Application.DoEvents();

                AssertButtonsFullyVisibleWithoutOverlap(preview);
            }

            // Valida preservação sob reaplicação de tema.
            ThemeManager.ApplyTheme(preview);
            Application.DoEvents();
            AssertButtonsFullyVisibleWithoutOverlap(preview);

            preview.Close();
        }

        // Quando só há itens bloqueados, o botão Importar continua visível porém desabilitado.
        PreparedRdpBatch blockedOnlyBatch = RdpImportService.PrepareBatchFromFiles([blockedFile]);
        RdpImportPlan blockedOnlyPlan = RdpImportService.BuildPlanFromPrepared(rdg, rdg.Roots[0], blockedOnlyBatch);

        using (RdpImportPreviewDialog blockedPreview = new(
            [rdg],
            blockedOnlyPlan,
            (src, container) => RdpImportService.BuildPlanFromPrepared(src, container, blockedOnlyBatch)))
        {
            blockedPreview.Opacity = 0;
            blockedPreview.ShowInTaskbar = false;
            blockedPreview.Show();
            Application.DoEvents();

            Assert.IsFalse(blockedPreview.ImportButtonControl.Enabled);
            Assert.IsTrue(blockedPreview.CancelButtonControl.Enabled);
            AssertButtonsFullyVisibleWithoutOverlap(blockedPreview);

            blockedPreview.Close();
        }
    }

    private static void AssertButtonsFullyVisibleWithoutOverlap(RdpImportPreviewDialog preview)
    {
        Button importBtn = preview.ImportButtonControl;
        Button cancelBtn = preview.CancelButtonControl;

        Assert.IsTrue(importBtn.Visible, "Botão Importar deve estar visível.");
        Assert.IsTrue(cancelBtn.Visible, "Botão Cancelar deve estar visível.");
        Assert.IsGreaterThan(0, importBtn.Width);
        Assert.IsGreaterThan(0, importBtn.Height);
        Assert.IsGreaterThan(0, cancelBtn.Width);
        Assert.IsGreaterThan(0, cancelBtn.Height);

        Rectangle importRect = preview.RectangleToClient(importBtn.RectangleToScreen(importBtn.ClientRectangle));
        Rectangle cancelRect = preview.RectangleToClient(cancelBtn.RectangleToScreen(cancelBtn.ClientRectangle));
        Rectangle clientRect = preview.ClientRectangle;

        Assert.IsTrue(clientRect.Contains(importRect), $"Botão Importar ({importRect}) fora da área visível ({clientRect}).");
        Assert.IsTrue(clientRect.Contains(cancelRect), $"Botão Cancelar ({cancelRect}) fora da área visível ({clientRect}).");
        Assert.IsFalse(importRect.IntersectsWith(cancelRect), $"Botões Importar ({importRect}) e Cancelar ({cancelRect}) se sobrepõem.");
    }

    private static string CreateSavedEmptyRdg(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        RdgDocument doc = RdgDocument.CreateNew();
        doc.Save(path);
        return path;
    }

    private sealed class SyncCounterProgress(Action<(int Processed, int Total)> callback) : IProgress<(int Processed, int Total)>
    {
        public void Report((int Processed, int Total) value) => callback(value);
    }
}
