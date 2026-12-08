using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
public sealed class RdpGatewayTests
{
    [TestMethod]
    public void GatewayImport_MandatoryExplicitMode_MapsPersistsAndReloadsWithoutSecrets()
    {
        using IsolatedTestEnvironment env = new();
        string rdpDir = Path.Combine(env.RootDirectory, "rdp-gw");
        Directory.CreateDirectory(rdpDir);

        string gwDefaultSharingPath = Path.Combine(rdpDir, "GW-NO-SHARING.rdp");
        File.WriteAllText(gwDefaultSharingPath, """
            full address:s:sql-internal.corp.invalid
            gatewayhostname:s:rdgw.corp.invalid:443
            gatewayusagemethod:i:1
            gatewayprofileusagemethod:i:1
            gatewaycredentialssource:i:0
            password 51:b:DEADBEEF01020304
            username:s:CONTOSO\dba
            """);

        string gwExplicitSharingPath = Path.Combine(rdpDir, "GW-SHARING.rdp");
        File.WriteAllText(gwExplicitSharingPath, """
            full address:s:app-internal.corp.invalid
            gatewayhostname:s:rdgw.corp.invalid
            gatewayusagemethod:i:1
            gatewayprofileusagemethod:i:1
            gatewaycredentialssource:i:4
            promptcredentialonce:i:1
            """);

        using RdgFileSource target = RdgFileSource.CreateNew("GatewayCorp");
        RdpImportPlan plan = RdpImportService.BuildPlanFromFiles(target, target.Roots[0], [gwDefaultSharingPath, gwExplicitSharingPath]);

        Assert.AreEqual(2, plan.EligibleCount);
        Assert.AreEqual(0, plan.BlockedCount);

        RdpImportSummary summary = RdpImportService.ApplyPlan(plan);
        Assert.AreEqual(2, summary.ConnectionsImported);

        string rdgPath = Path.Combine(env.RootDirectory, "gateway-corp.rdg");
        target.SaveAs(rdgPath);

        string rawXml = File.ReadAllText(rdgPath);
        Assert.DoesNotContain("DEADBEEF", rawXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CONTOSO", rawXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<password", rawXml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<userName", rawXml, StringComparison.OrdinalIgnoreCase);

        using RdgFileSource reloaded = RdgFileSource.Load(rdgPath);
        RdgNode noSharingNode = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(reloaded.Document, "GW-NO-SHARING"))!;
        RdpGatewaySettings gw1 = noSharingNode.EffectiveGatewaySettings;
        Assert.IsTrue(gw1.Enabled);
        Assert.IsFalse(gw1.HasUnsupportedConfiguration);
        Assert.AreEqual("rdgw.corp.invalid:443", gw1.HostName);
        Assert.AreEqual(RdpGatewaySettings.UsageModeDirect, gw1.UsageMethod);
        Assert.AreEqual(RdpGatewaySettings.ProfileModeExplicit, gw1.ProfileUsageMethod);
        Assert.AreEqual(RdpGatewaySettings.CredsSourceUserPass, gw1.CredentialsSource);
        Assert.IsFalse(gw1.CredentialSharing); // Nunca compartilha automaticamente sem promptcredentialonce=1

        RdgNode sharingNode = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(reloaded.Document, "GW-SHARING"))!;
        RdpGatewaySettings gw2 = sharingNode.EffectiveGatewaySettings;
        Assert.IsTrue(gw2.Enabled);
        Assert.AreEqual("rdgw.corp.invalid", gw2.HostName);
        Assert.AreEqual(RdpGatewaySettings.CredsSourceAny, gw2.CredentialsSource);
        Assert.IsTrue(gw2.CredentialSharing);
    }

    [TestMethod]
    public void GatewayInheritance_GroupGatewayInheritedAndDirectImportDoesNotInheritInadvertently()
    {
        using IsolatedTestEnvironment env = new();
        string rdgPath = Path.Combine(env.RootDirectory, "gw-inherit.rdg");

        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <RDCMan programVersion="2.93" schemaVersion="3">
              <file>
                <credentialsProfiles />
                <properties>
                  <expanded>True</expanded>
                  <name>Corp</name>
                </properties>
                <group>
                  <properties>
                    <expanded>True</expanded>
                    <name>DMZ</name>
                  </properties>
                  <gatewaySettings inherit="None">
                    <userName>ignored_legacy_user</userName>
                    <password storeAsClearText="True">ignored_legacy_pass</password>
                    <enabled>True</enabled>
                    <hostName>rdgw-dmz.corp.invalid</hostName>
                    <logonMethod>1</logonMethod>
                    <localBypass>False</localBypass>
                    <credSharing>False</credSharing>
                  </gatewaySettings>
                  <server>
                    <properties>
                      <displayName>INHERITED-SRV</displayName>
                      <name>10.0.10.1</name>
                    </properties>
                  </server>
                  <server>
                    <properties>
                      <displayName>LEGACY-BYPASS-SRV</displayName>
                      <name>10.0.10.2</name>
                    </properties>
                    <gatewaySettings inherit="None">
                      <enabled>True</enabled>
                      <hostName>rdgw-bypass.corp.invalid</hostName>
                      <localBypass>True</localBypass>
                    </gatewaySettings>
                  </server>
                </group>
              </file>
            </RDCMan>
            """;
        File.WriteAllText(rdgPath, xml);

        using RdgFileSource rdg = RdgFileSource.Load(rdgPath);
        RdgNode dmzGroup = rdg.Roots[0].Children.Single(c => c.Kind == RdgNodeKind.Group && c.Name == "DMZ");

        // 1. Servidor filho existente herda o Gateway do grupo DMZ (SmartCard = 1).
        RdgNode inheritedSrv = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(rdg.Document, "INHERITED-SRV"))!;
        Assert.IsTrue(inheritedSrv.EffectiveGatewaySettings.Enabled);
        Assert.AreEqual("rdgw-dmz.corp.invalid", inheritedSrv.EffectiveGatewaySettings.HostName);
        Assert.AreEqual(RdpGatewaySettings.CredsSourceSmartCard, inheritedSrv.EffectiveGatewaySettings.CredentialsSource);

        // 2. Servidor legado com localBypass=True é sinalizado como não suportado (fail-closed).
        RdgNode bypassSrv = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(rdg.Document, "LEGACY-BYPASS-SRV"))!;
        Assert.IsTrue(bypassSrv.EffectiveGatewaySettings.Enabled);
        Assert.IsTrue(bypassSrv.EffectiveGatewaySettings.HasUnsupportedConfiguration);

        // 3. Importar uma conexão .rdp DIRETA dentro do grupo DMZ grava inherit="None" + enabled="False"
        //    impedindo herança inadvertida do Gateway do grupo!
        string directFile = Path.Combine(env.RootDirectory, "DIRECT-IN-DMZ.rdp");
        File.WriteAllText(directFile, "full address:s:192.0.2.55\ngatewayusagemethod:i:0\n");

        string overrideGwFile = Path.Combine(env.RootDirectory, "CUSTOM-GW-IN-DMZ.rdp");
        File.WriteAllText(overrideGwFile, "full address:s:192.0.2.56\ngatewayusagemethod:i:1\ngatewayhostname:s:rdgw-custom.corp.invalid\n");

        RdpImportPlan plan = RdpImportService.BuildPlanFromFiles(rdg, dmzGroup, [directFile, overrideGwFile]);
        Assert.AreEqual(2, plan.EligibleCount);
        RdpImportService.ApplyPlan(plan);

        RdgNode directImported = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(rdg.Document, "DIRECT-IN-DMZ"))!;
        Assert.IsFalse(directImported.EffectiveGatewaySettings.Enabled);

        RdgNode overrideImported = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(rdg.Document, "CUSTOM-GW-IN-DMZ"))!;
        Assert.IsTrue(overrideImported.EffectiveGatewaySettings.Enabled);
        Assert.AreEqual("rdgw-custom.corp.invalid", overrideImported.EffectiveGatewaySettings.HostName);
    }

    [TestMethod]
    public void GatewayAdvancedRdWebAndInvalidConfigs_RemainBlockedFailClosed()
    {
        (string Name, string Content)[] blockedCases =
        [
            ("rdweb-brokering-1", "full address:s:farm.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\ngatewaybrokeringtype:i:1\n"),
            ("rdweb-alternate-host", "full address:s:farm1.corp.invalid\nalternate full address:s:farm2.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\n"),
            ("rdweb-cookie-creds-5", "full address:s:farm.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\ngatewaycredentialssource:i:5\n"),
            ("rdweb-access-token", "full address:s:farm.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\ngatewayaccesstoken:s:eyJhbGciOiJSUzI1NiJ9.secret\n"),
            ("gw-profile-default-0", "full address:s:srv.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\ngatewayprofileusagemethod:i:0\n"),
            ("gw-host-invalid-url", "full address:s:srv.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:https://gw.corp.invalid/rdg\n"),
            ("gw-rdg-as-kdc", "full address:s:srv.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\nrdgiskdcproxy:i:1\n"),
            ("gw-invalid-promptonce", "full address:s:srv.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\npromptcredentialonce:i:9\n"),
            ("broker-invalid-use-redir", "full address:s:farm.corp.invalid\nuse redirection server name:i:2\n")
        ];

        using RdgFileSource target = RdgFileSource.CreateNew("BlockedRdWeb");
        foreach ((string name, string content) in blockedCases)
        {
            RdpParsedFile parsed = RdpFileParser.ParseContent($"{name}.rdp", name, "UTF-8", content);
            RdpImportMappingResult mapped = RdpImportMapper.Map(parsed);
            Assert.IsTrue(mapped.HasCriticalIncompatibility, $"Case '{name}' deveria ser bloqueado fail-closed.");
            Assert.IsFalse(mapped.GatewaySettings.Enabled, $"Case '{name}' não deve produzir GatewaySettings ativo.");
        }
    }

    [TestMethod]
    public void TransportSettings_ConfigureBeforeConnect_EnforcesFailClosedAndSecurityPreservation()
    {
        RdpGatewaySettings validGw = RdpGatewaySettings.CreateMandatoryExplicit(
            "rdgw.corp.invalid:443",
            RdpGatewaySettings.CredsSourceUserPass,
            credentialSharing: true);

        // 1. Sucesso completo + preservação de AuthenticationLevel=2 e EnableCredSspSupport=true.
        FakeRdpComClient goodClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 1);
        RdpClientHost.ConfigureClientBeforeConnect(goodClient, "sql-01.corp.invalid", new Size(1280, 720), validGw);

        Assert.AreEqual("sql-01.corp.invalid", goodClient.Server);
        Assert.AreEqual(2, goodClient.AdvancedSettings9.AuthenticationLevel);
        Assert.IsTrue(goodClient.AdvancedSettings9.EnableCredSspSupport);
        Assert.IsTrue(goodClient.AdvancedSettings9.RedirectClipboard);
        Assert.AreEqual(1u, goodClient.TransportSettings!.GatewayProfileUsageMethod);
        Assert.AreEqual(1u, goodClient.TransportSettings.GatewayUsageMethod);
        Assert.AreEqual("rdgw.corp.invalid:443", goodClient.TransportSettings.GatewayHostname);
        Assert.AreEqual(0u, goodClient.TransportSettings.GatewayCredsSource);
        Assert.AreEqual(1u, goodClient.TransportSettings2!.GatewayCredSharing);
        Assert.IsFalse(goodClient.ConnectCalled);

        // 2. Isolamento: sessão direta no mesmo objeto COM limpa todo estado residual de Gateway.
        RdpClientHost.ConfigureClientBeforeConnect(goodClient, "direct-01.corp.invalid", new Size(1280, 720), RdpGatewaySettings.Disabled);
        Assert.AreEqual(0u, goodClient.TransportSettings.GatewayUsageMethod);
        Assert.AreEqual(0u, goodClient.TransportSettings.GatewayProfileUsageMethod);
        Assert.AreEqual(string.Empty, goodClient.TransportSettings.GatewayHostname);
        Assert.AreEqual(0u, goodClient.TransportSettings2.GatewayCredSharing);

        // 3. Fail-closed: ActiveX sem TransportSettings.
        FakeRdpComClient noTransportClient = new(includeTransport: false, includeTransport2: false, gatewaySupported: 0);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureTransportSettings(noTransportClient, validGw));

        // 4. Fail-closed: GatewayIsSupported == 0.
        FakeRdpComClient unsupportedClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 0);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureTransportSettings(unsupportedClient, validGw));

        // 5. Fail-closed: erro COM ao gravar propriedade obrigatória nunca é engolido.
        FakeRdpComClient comErrorClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 1, throwComOnHostname: true);
        Assert.Throws<Exception>(() =>
            RdpClientHost.ConfigureTransportSettings(comErrorClient, validGw));

        // 6. Fail-closed: CredentialSharing=true sem TransportSettings2.
        FakeRdpComClient noTs2Client = new(includeTransport: true, includeTransport2: false, gatewaySupported: 1);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureTransportSettings(noTs2Client, validGw));

        // 7. Fail-closed: read-back divergente (ex.: ActiveX rejeitou silenciosamente GatewayUsageMethod=1).
        FakeRdpComClient silentDropClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 1, ignoreUsageWrite: true);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureTransportSettings(silentDropClient, validGw));
    }

    [STATestMethod]
    public void TransportSettings_RealActiveXComProbe_ConfiguresAndResetsWithoutConnecting()
    {
        if (!RdpClientHost.IsRdpAvailable)
        {
            Assert.Inconclusive("Controle ActiveX mstscax.dll não disponível neste ambiente.");
            return;
        }

        Guid clsid = Guid.Parse(RdpClientHost.ActiveClassId);
        Type? comType = Type.GetTypeFromCLSID(clsid, throwOnError: false);
        Assert.IsNotNull(comType);

        object? comClient = Activator.CreateInstance(comType);
        Assert.IsNotNull(comClient);
        try
        {
            RdpGatewaySettings gw = RdpGatewaySettings.CreateMandatoryExplicit(
                "rdgw-local-probe.invalid",
                RdpGatewaySettings.CredsSourceAny,
                credentialSharing: true);

            // Configura antes de Connect() sem estabelecer nenhuma conexão de rede.
            RdpClientHost.ConfigureClientBeforeConnect(comClient, "host-probe.invalid", new Size(1024, 768), gw);

            // Reset para sessão direta confirma isolamento no próprio objeto COM real.
            RdpClientHost.ConfigureClientBeforeConnect(comClient, "host-direct.invalid", new Size(1024, 768), RdpGatewaySettings.Disabled);
        }
        finally
        {
            if (Marshal.IsComObject(comClient))
            {
                Marshal.ReleaseComObject(comClient);
            }
        }
    }

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void ReconnectAndSessionIsolation_PreservesGatewaySettingsForGatewaySessionAndDirectForDirectSession()
    {
        using IsolatedTestEnvironment env = new();
        using RdgFileSource rdg = RdgFileSource.CreateNew("SessionIso");
        RdpGatewaySettings gw = RdpGatewaySettings.CreateMandatoryExplicit("rdgw-session.invalid", RdpGatewaySettings.CredsSourceUserPass, credentialSharing: true);

        RdgNode gwServer = rdg.Document.AddServer(rdg.Roots[0], "SRV-VIA-GW", "10.10.0.1", gw);
        RdgNode directServer = rdg.Document.AddServer(rdg.Roots[0], "SRV-DIRECT", "10.10.0.2", RdpGatewaySettings.Disabled);

        using RdpSession gwSession = new(gwServer.Element, gwServer.Name);
        using RdpSession directSession = new(directServer.Element, directServer.Name);

        // Simula troca de controle nativo durante reconexão (ReplaceNativeHost)
        gwSession.ReplaceNativeHost();
        directSession.ReplaceNativeHost();

        RdpGatewaySettings resolvedGwAfterReplace = RdpGatewaySettings.ResolveEffective(gwSession.ServerElement);
        RdpGatewaySettings resolvedDirectAfterReplace = RdpGatewaySettings.ResolveEffective(directSession.ServerElement);

        Assert.IsTrue(resolvedGwAfterReplace.Enabled);
        Assert.AreEqual("rdgw-session.invalid", resolvedGwAfterReplace.HostName);
        Assert.AreEqual(RdpGatewaySettings.CredsSourceUserPass, resolvedGwAfterReplace.CredentialsSource);
        Assert.IsTrue(resolvedGwAfterReplace.CredentialSharing);

        Assert.IsFalse(resolvedDirectAfterReplace.Enabled);
    }

    [TestMethod]
    public void BrokerAndServerRedirection_ImportPersistReloadDeduplicateAndGroupDisplay_WorksEndToEnd()
    {
        using IsolatedTestEnvironment env = new();
        string rdpDir = Path.Combine(env.RootDirectory, "rdp-broker");
        Directory.CreateDirectory(rdpDir);

        // Comprimento ímpar (45 chars) simulando exatamente o formato tsv:// corporativo.
        const string opaqueLbiA = "tsv://MS Terminal Services Plugin.1.SYNTH_001";
        const string opaqueLbiB = "tsv://MS Terminal Services Plugin.1.SYNTH_002";

        string f1 = Path.Combine(rdpDir, "WORK-RES-A.rdp");
        File.WriteAllText(f1, $"""
            redirectclipboard:i:1
            redirectprinters:i:1
            redirectdrives:i:1
            session bpp:i:32
            prompt for credentials on client:i:1
            server port:i:3389
            allow font smoothing:i:1
            promptcredentialonce:i:1
            gatewayusagemethod:i:1
            gatewayprofileusagemethod:i:1
            gatewaycredentialssource:i:0
            full address:s:farm-broker.corp.invalid
            alternate full address:s:farm-broker.corp.invalid
            gatewayhostname:s:rdgw.corp.invalid
            workspace id:s:farm-broker.corp.invalid
            use redirection server name:i:1
            loadbalanceinfo:s:{opaqueLbiA}
            signscope:s:Full Address,LoadBalanceInfo
            signature:s:AQAB_SYNTHETIC_SIGNATURE_BLOB
            """);

        // Mesmo host + mesmo gateway, mas coleção/loadbalanceinfo diferente -> NÃO deve colidir como duplicidade!
        string f2 = Path.Combine(rdpDir, "WORK-RES-B.rdp");
        File.WriteAllText(f2, $"""
            full address:s:farm-broker.corp.invalid
            gatewayusagemethod:i:1
            gatewayprofileusagemethod:i:1
            gatewaycredentialssource:i:0
            gatewayhostname:s:rdgw.corp.invalid
            use redirection server name:i:1
            loadbalanceinfo:s:{opaqueLbiB}
            """);

        using RdgFileSource rdg = RdgFileSource.CreateNew("CorpWorkspace");
        RdgNode prodGroup = rdg.Document.AddGroup(rdg.Roots[0], "Producao");
        RdgNode sqlGroup = rdg.Document.AddGroup(prodGroup, "SQL");

        RdpImportPlan plan = RdpImportService.BuildPlanFromFiles(rdg, sqlGroup, [f1, f2]);
        Assert.AreEqual(2, plan.EligibleCount);
        Assert.AreEqual(0, plan.BlockedCount);
        Assert.AreEqual(0, plan.DuplicateCount);

        // Valida correção da divergência visual: TargetGroupDisplay reflete o grupo selecionado no destino!
        Assert.AreEqual("Producao / SQL", plan.Items[0].TargetGroupDisplay);
        Assert.AreEqual("Producao / SQL", plan.Items[1].TargetGroupDisplay);

        RdpImportSummary summary = RdpImportService.ApplyPlan(plan);
        Assert.AreEqual(2, summary.ConnectionsImported);

        string rdgPath = Path.Combine(env.RootDirectory, "broker-corp.rdg");
        rdg.SaveAs(rdgPath);

        string rawXml = File.ReadAllText(rdgPath);
        Assert.DoesNotContain("AQAB_SYNTHETIC_SIGNATURE_BLOB", rawXml, StringComparison.Ordinal);

        using RdgFileSource reloaded = RdgFileSource.Load(rdgPath);
        RdgNode nodeA = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(reloaded.Document, "WORK-RES-A"))!;
        Assert.IsTrue(nodeA.EffectiveGatewaySettings.Enabled);
        Assert.AreEqual("rdgw.corp.invalid", nodeA.EffectiveGatewaySettings.HostName);
        Assert.IsTrue(nodeA.EffectiveGatewaySettings.CredentialSharing);
        Assert.IsTrue(nodeA.EffectiveRoutingSettings.HasRouting);
        Assert.AreEqual(opaqueLbiA, nodeA.EffectiveRoutingSettings.LoadBalanceInfo);
        Assert.IsTrue(nodeA.EffectiveRoutingSettings.UseRedirectionServerName);

        // Herança RDG: importar conexão direta sob um grupo que tem <connectionSettings> herdado com Broker
        // NÃO deve herdar inadvertidamente o Broker do grupo!
        RdgNode inheritedBrokerGroup = reloaded.Document.AddGroup(reloaded.Roots[0], "BrokerGroup");
        inheritedBrokerGroup.Element.Add(RdpConnectionRoutingSettings.CreateRdgElement(
            RdpConnectionRoutingSettings.Create(opaqueLbiA, true)));

        string directFile = Path.Combine(rdpDir, "DIRECT-NO-BROKER.rdp");
        File.WriteAllText(directFile, "full address:s:192.0.2.90\n");

        RdpImportPlan directPlan = RdpImportService.BuildPlanFromFiles(reloaded, inheritedBrokerGroup, [directFile]);
        Assert.AreEqual("BrokerGroup", directPlan.Items[0].TargetGroupDisplay);
        RdpImportService.ApplyPlan(directPlan);

        RdgNode directNode = RdgNode.Create(SyntheticDataFactory.FindServerElementByDisplayName(reloaded.Document, "DIRECT-NO-BROKER"))!;
        Assert.IsFalse(directNode.EffectiveRoutingSettings.HasRouting);
        Assert.AreEqual(string.Empty, directNode.EffectiveRoutingSettings.LoadBalanceInfo);
        Assert.IsFalse(directNode.EffectiveRoutingSettings.UseRedirectionServerName);
    }

    [TestMethod]
    public void RoutingSettings_ConfigureBeforeConnect_EnforcesFailClosedReadBackAndIsolation()
    {
        const string opaqueOdd = "tsv://MS Terminal Services Plugin.1.SYNTH_ODD";
        RdpGatewaySettings gw = RdpGatewaySettings.CreateMandatoryExplicit("rdgw.corp.invalid", RdpGatewaySettings.CredsSourceUserPass, credentialSharing: true);
        RdpConnectionRoutingSettings routing = RdpConnectionRoutingSettings.Create(opaqueOdd, useRedirectionServerName: true);

        // 1. Sucesso: preserva valor opaco + CRLF sem adicionar espaço indevido ao nome da coleção,
        //    configura UseRedirectionServerName=true, RD Gateway e controles de segurança.
        FakeRdpComClient goodClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 1);
        RdpClientHost.ConfigureClientBeforeConnect(goodClient, "farm.corp.invalid", new Size(1280, 720), gw, routing);

        string expectedComLbi = RdpConnectionRoutingSettings.FormatLoadBalanceInfoForCom(opaqueOdd);
        Assert.AreEqual(opaqueOdd + "\r\n", expectedComLbi);
        Assert.AreEqual(expectedComLbi, goodClient.AdvancedSettings9.LoadBalanceInfo);
        Assert.IsFalse(goodClient.AdvancedSettings9.LoadBalanceInfo.Contains(" \r\n", StringComparison.Ordinal));
        Assert.IsTrue(goodClient.UseRedirectionServerName);
        Assert.AreEqual(2, goodClient.AdvancedSettings9.AuthenticationLevel);
        Assert.IsTrue(goodClient.AdvancedSettings9.EnableCredSspSupport);
        Assert.AreEqual(1u, goodClient.TransportSettings!.GatewayUsageMethod);
        Assert.IsFalse(goodClient.ConnectCalled);

        // 2. Isolamento: sessão direta limpa LoadBalanceInfo e UseRedirectionServerName.
        RdpClientHost.ConfigureClientBeforeConnect(goodClient, "direct.corp.invalid", new Size(1280, 720), RdpGatewaySettings.Disabled, RdpConnectionRoutingSettings.None);
        Assert.AreEqual(string.Empty, goodClient.AdvancedSettings9.LoadBalanceInfo);
        Assert.IsFalse(goodClient.UseRedirectionServerName);

        // 3. Fail-closed: AdvancedSettings ausente com LoadBalanceInfo obrigatório.
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureRoutingSettings(goodClient, advancedSettings: null, routing));

        // 4. Fail-closed: LoadBalanceInfo diverge no read-back.
        FakeRdpComClient badLbiClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 1, ignoreLoadBalanceWrite: true);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureClientBeforeConnect(badLbiClient, "farm.corp.invalid", new Size(1280, 720), gw, routing));

        // 5. Fail-closed: ActiveX não implementa IMsRdpPreferredRedirectionInfo quando UseRedirectionServerName=true.
        FakeClientWithoutPreferredRedirection noPrefClient = new();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureRoutingSettings(noPrefClient, noPrefClient.AdvancedSettings9, routing));

        // 6. Fail-closed: UseRedirectionServerName diverge no read-back.
        FakeRdpComClient badRedirClient = new(includeTransport: true, includeTransport2: true, gatewaySupported: 1, ignoreRedirWrite: true);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RdpClientHost.ConfigureClientBeforeConnect(badRedirClient, "farm.corp.invalid", new Size(1280, 720), gw, routing));
    }

    [STATestMethod]
    public void RoutingSettings_RealActiveXComProbe_ConfiguresLoadBalanceAndRedirectionWithoutConnecting()
    {
        if (!RdpClientHost.IsRdpAvailable)
        {
            Assert.Inconclusive("Controle ActiveX mstscax.dll não disponível neste ambiente.");
            return;
        }

        Guid clsid = Guid.Parse(RdpClientHost.ActiveClassId);
        Type? comType = Type.GetTypeFromCLSID(clsid, throwOnError: false);
        Assert.IsNotNull(comType);

        object? comClient = Activator.CreateInstance(comType);
        Assert.IsNotNull(comClient);
        try
        {
            RdpGatewaySettings gw = RdpGatewaySettings.CreateMandatoryExplicit(
                "rdgw-broker-probe.invalid",
                RdpGatewaySettings.CredsSourceUserPass,
                credentialSharing: true);

            // 1. Token TSV de comprimento UTF-8 ÍMPAR (45 chars -> 47 bytes exatos com CRLF, ZERO espaço de padding).
            const string odd45 = "tsv://MS Terminal Services Plugin.1.SYNTH_001";
            Assert.AreEqual(45, System.Text.Encoding.UTF8.GetByteCount(odd45));
            RdpConnectionRoutingSettings oddRouting = RdpConnectionRoutingSettings.Create(odd45, useRedirectionServerName: true);

            object adv9 = comClient.GetType().InvokeMember("AdvancedSettings9", System.Reflection.BindingFlags.GetProperty, null, comClient, null)!;

            // Repete 25 ciclos para validar determinismo e liberação correta de BSTR/VARIANT COM (SysFreeString/VariantClear).
            for (int i = 0; i < 25; i++)
            {
                RdpClientHost.ConfigureClientBeforeConnect(comClient, "farm-probe.invalid", new Size(1024, 768), gw, oddRouting);
                byte[] rbOddBytes = RdpClientHost.ReadLoadBalanceInfoRawBytesForTesting(adv9);
                Assert.HasCount(47, rbOddBytes);
                Assert.AreEqual(odd45 + "\r\n", System.Text.Encoding.UTF8.GetString(rbOddBytes));
                Assert.IsFalse(System.Text.Encoding.UTF8.GetString(rbOddBytes).Contains(" \r\n", StringComparison.Ordinal));
            }

            // 2. Token TSV de comprimento UTF-8 PAR (46 chars -> 48 bytes exatos com CRLF).
            const string even46 = "tsv://MS Terminal Services Plugin.1.SYNTH_0012";
            Assert.AreEqual(46, System.Text.Encoding.UTF8.GetByteCount(even46));
            RdpConnectionRoutingSettings evenRouting = RdpConnectionRoutingSettings.Create(even46, useRedirectionServerName: true);
            RdpClientHost.ConfigureClientBeforeConnect(comClient, "farm-probe.invalid", new Size(1024, 768), gw, evenRouting);
            byte[] rbEvenBytes = RdpClientHost.ReadLoadBalanceInfoRawBytesForTesting(adv9);
            Assert.HasCount(48, rbEvenBytes);
            Assert.AreEqual(even46 + "\r\n", System.Text.Encoding.UTF8.GetString(rbEvenBytes));

            // 3. Reset completo para conexão direta confirma isolamento no objeto COM real (0 bytes em LoadBalanceInfo).
            RdpClientHost.ConfigureClientBeforeConnect(comClient, "direct-probe.invalid", new Size(1024, 768), RdpGatewaySettings.Disabled, RdpConnectionRoutingSettings.None);
            byte[] rbResetBytes = RdpClientHost.ReadLoadBalanceInfoRawBytesForTesting(adv9);
            Assert.IsEmpty(rbResetBytes);
        }
        finally
        {
            if (Marshal.IsComObject(comClient))
            {
                Marshal.ReleaseComObject(comClient);
            }
        }
    }

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void ReconnectIsolation_PreservesGatewayAndBrokerAcrossReplaceNativeHost()
    {
        using IsolatedTestEnvironment env = new();
        using RdgFileSource rdg = RdgFileSource.CreateNew("BrokerSessionIso");

        RdpGatewaySettings gw = RdpGatewaySettings.CreateMandatoryExplicit("rdgw.corp.invalid", RdpGatewaySettings.CredsSourceUserPass, credentialSharing: true);
        RdpConnectionRoutingSettings routing = RdpConnectionRoutingSettings.Create("tsv://MS Terminal Services Plugin.1.COLL_A", useRedirectionServerName: true);

        RdgNode brokerServer = rdg.Document.AddServer(rdg.Roots[0], "SRV-BROKER", "farm.corp.invalid", gw, routing);
        RdgNode gwOnlyServer = rdg.Document.AddServer(rdg.Roots[0], "SRV-GW-ONLY", "host.corp.invalid", gw, RdpConnectionRoutingSettings.None);
        RdgNode directServer = rdg.Document.AddServer(rdg.Roots[0], "SRV-DIRECT", "10.10.0.5", RdpGatewaySettings.Disabled, RdpConnectionRoutingSettings.None);

        using RdpSession brokerSession = new(brokerServer.Element, brokerServer.Name);
        using RdpSession gwSession = new(gwOnlyServer.Element, gwOnlyServer.Name);
        using RdpSession directSession = new(directServer.Element, directServer.Name);

        brokerSession.ReplaceNativeHost();
        gwSession.ReplaceNativeHost();
        directSession.ReplaceNativeHost();

        RdpConnectionRoutingSettings brokerAfter = RdpConnectionRoutingSettings.ResolveEffective(brokerSession.ServerElement);
        Assert.AreEqual("tsv://MS Terminal Services Plugin.1.COLL_A", brokerAfter.LoadBalanceInfo);
        Assert.IsTrue(brokerAfter.UseRedirectionServerName);
        Assert.IsTrue(RdpGatewaySettings.ResolveEffective(brokerSession.ServerElement).Enabled);

        Assert.IsFalse(RdpConnectionRoutingSettings.ResolveEffective(gwSession.ServerElement).HasRouting);
        Assert.IsTrue(RdpGatewaySettings.ResolveEffective(gwSession.ServerElement).Enabled);

        Assert.IsFalse(RdpConnectionRoutingSettings.ResolveEffective(directSession.ServerElement).HasRouting);
        Assert.IsFalse(RdpGatewaySettings.ResolveEffective(directSession.ServerElement).Enabled);
    }

    [TestMethod]
    public void Bug09_LoadBalanceInfoBstrPackingAndDisconnectDiagnostics_PreserveParityAndFormatMessages()
    {
        // Comprimento ímpar (45 bytes) -> 47 bytes exatos UTF-8 com CRLF (ZERO espaço adicionado ao nome da coleção).
        const string odd45 = "tsv://MS Terminal Services Plugin.1.SYNTH_001";
        Assert.AreEqual(45, System.Text.Encoding.UTF8.GetByteCount(odd45));
        byte[] oddBytes = RdpConnectionRoutingSettings.FormatLoadBalanceInfoBytesForCom(odd45);
        Assert.HasCount(47, oddBytes);
        Assert.AreEqual(odd45 + "\r\n", System.Text.Encoding.UTF8.GetString(oddBytes));
        Assert.IsFalse(System.Text.Encoding.UTF8.GetString(oddBytes).Contains(" \r\n", StringComparison.Ordinal));

        // Comprimento par (46 bytes) -> 48 bytes exatos UTF-8 com CRLF.
        const string even46 = "tsv://MS Terminal Services Plugin.1.SYNTH_0012";
        Assert.AreEqual(46, System.Text.Encoding.UTF8.GetByteCount(even46));
        byte[] evenBytes = RdpConnectionRoutingSettings.FormatLoadBalanceInfoBytesForCom(even46);
        Assert.HasCount(48, evenBytes);
        Assert.AreEqual(even46 + "\r\n", System.Text.Encoding.UTF8.GetString(evenBytes));

        // XML RDG preserva o valor opaco original sem espaços extras e sem CRLF.
        XElement xml = RdpConnectionRoutingSettings.CreateRdgElement(RdpConnectionRoutingSettings.Create(odd45, true));
        Assert.AreEqual(odd45, xml.Element("loadBalanceInfo")?.Value);

        // Formatação diagnóstica sanitizada de desconexão.
        Assert.AreEqual("Sessão RDP desconectada.", RdpClientHost.BuildDisconnectMessage(0, 0, null));
        string withExt = RdpClientHost.BuildDisconnectMessage(2308, 1040, "Connection Broker não consegue validar as configurações.");
        Assert.Contains("2308", withExt, StringComparison.Ordinal);
        Assert.Contains("1040", withExt, StringComparison.Ordinal);
        Assert.Contains("Connection Broker", withExt, StringComparison.Ordinal);
    }

    [STATestMethod]
    [Timeout(20_000, CooperativeCancellation = true)]
    public void Bug11_RdpReconnectShortcut_WorksWithActiveXFocusInPrimaryFullScreenAndSecondaryWindows()
    {
        // 1. Apenas atalhos locais do PRDC são interceptados no RdpClientHost; teclas remotas normais passam intactas.
        Assert.IsTrue(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.R));
        Assert.IsTrue(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.D));
        Assert.IsTrue(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.W));
        Assert.IsTrue(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.P));
        Assert.IsTrue(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.F11));

        Assert.IsFalse(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.A));
        Assert.IsFalse(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.C));
        Assert.IsFalse(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.R));
        Assert.IsFalse(RdpClientHost.IsHostManagedShortcut(System.Windows.Forms.Keys.Alt | System.Windows.Forms.Keys.Tab));

        using IsolatedTestEnvironment env = new();
        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        RdgFileSource rdg = RdgFileSource.CreateNew("Bug11");
        RdgNode srv = rdg.Document.AddServer(rdg.Roots[0], "SRV-BUG11", "192.0.2.120");
        form.SetSource(rdg);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        System.Windows.Forms.Application.DoEvents();

        RdpSession session = form.GetOrCreateSession(srv);
        form.ActivateSession(session);
        System.Windows.Forms.Application.DoEvents();

        // 2. Janela principal (inclusive em modo FullScreen com MainMenuStrip.Visible == false):
        //    Ctrl+Shift+R, Ctrl+Shift+D, Ctrl+W devem ser tratados por ProcessCmdKey mesmo com menu oculto.
        var processCmdKey = typeof(System.Windows.Forms.Control).GetMethod(
            "ProcessCmdKey",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        // Entra em tela cheia (oculta MainMenuStrip) e valida Ctrl+Shift+R via RdpClientHost -> MainForm
        System.Windows.Forms.Message msgF11 = default;
        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgF11, System.Windows.Forms.Keys.F11])!);
        Assert.IsFalse(form.MainMenuStrip!.Visible);

        System.Windows.Forms.Message msgReconnect = default;
        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgReconnect, System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.R])!);
        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgReconnect, System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.D])!);

        // Sai da tela cheia com F11
        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgF11, System.Windows.Forms.Keys.F11])!);
        Assert.IsTrue(form.MainMenuStrip.Visible);

        // 3. Janela secundária (SessionWindowForm): Ctrl+Shift+R, Ctrl+Shift+D e Ctrl+W também funcionam via RdpClientHost -> SessionWindowForm.
        SessionWindowForm? secondary = form.DetachSessionToNewWindow(session);
        Assert.IsNotNull(secondary);
        secondary.Opacity = 0;
        System.Windows.Forms.Application.DoEvents();

        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgReconnect, System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.R])!);
        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgReconnect, System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.D])!);
        Assert.IsTrue((bool)processCmdKey.Invoke(session.RdpHost!, [msgReconnect, System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.W])!);
        System.Windows.Forms.Application.DoEvents();

        rdg.RestoreDirtyState(false, false);
        form.Close();
        System.Windows.Forms.Application.DoEvents();
    }

    [STATestMethod]
    [Timeout(25_000, CooperativeCancellation = true)]
    public void Bug11_NativeInputWindowInterceptor_CapturesCtrlShiftRAndD_WithoutDoubleTriggerOrRemoteLeak()
    {
        // 1. Apenas Ctrl+Shift+R e Ctrl+Shift+D são interceptados na janela nativa IHWindowClass;
        //    demais teclas e combinações (incluindo Ctrl+R, Ctrl+D, Ctrl+Shift+Alt+R, Ctrl+C, Alt+Tab) passam intactas.
        Assert.IsTrue(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.R));
        Assert.IsTrue(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.D));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.R));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.D));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.Alt | System.Windows.Forms.Keys.R));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.C));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.W));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.A));
        Assert.IsFalse(RdpClientHost.IsNativeInputManagedShortcut(System.Windows.Forms.Keys.Alt | System.Windows.Forms.Keys.Tab));

        using System.Windows.Forms.Form hostForm = new()
        {
            Width = 400,
            Height = 300,
            Opacity = 0,
            ShowInTaskbar = false,
            StartPosition = System.Windows.Forms.FormStartPosition.Manual,
            Left = -32000,
            Top = -32000
        };
        using RdpClientHost rdpHost = new();
        hostForm.Controls.Add(rdpHost);
        hostForm.Show();
        System.Windows.Forms.Application.DoEvents();

        System.Windows.Forms.Keys simulatedModifiers = System.Windows.Forms.Keys.None;
        rdpHost.SetModifierKeysProviderForTesting(() => simulatedModifiers);

        List<System.Windows.Forms.Keys> intercepted = [];
        rdpHost.LocalShortcutRequested += (_, keyData) => intercepted.Add(keyData);

        // Inicia conexão contra TEST-NET-1 (RFC 5737, não-roteável) para materializar IHWindowClass real na mstscax.dll.
        rdpHost.ConnectTo("192.0.2.120");
        IntPtr ihHwnd = WaitForAttachedInputWindow(rdpHost, TimeSpan.FromSeconds(5));
        Assert.AreNotEqual(IntPtr.Zero, ihHwnd, "RdpClientHost deve anexar o interceptador ao HWND nativo IHWindowClass.");

        uint staThreadId = GetCurrentThreadId();
        uint ihThreadId = GetWindowThreadProcessId(ihHwnd, out _);
        Assert.AreNotEqual(staThreadId, ihThreadId, "IHWindowClass da mstscax.dll opera em thread nativa dedicada fora do loop STA.");

        // 2. Teclas normais e modificadores incompletos/extras não são interceptados.
        simulatedModifiers = System.Windows.Forms.Keys.None;
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.A, IntPtr.Zero);
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.R, IntPtr.Zero);
        simulatedModifiers = System.Windows.Forms.Keys.Control;
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.R, IntPtr.Zero);
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.C, IntPtr.Zero);
        simulatedModifiers = System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.Alt;
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.R, IntPtr.Zero);
        PumpEventsBriefly(120);
        Assert.AreEqual(0, intercepted.Count, "Teclas comuns ou modificadores distintos não devem disparar atalhos locais.");

        // 3. Ctrl+Shift+R dispara exatamente 1 vez; auto-repeat (bit 30 em lParam) não duplica o acionamento.
        simulatedModifiers = System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift;
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.R, IntPtr.Zero);
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.R, (IntPtr)(1L << 30));
        WaitUntil(() => intercepted.Count >= 1, TimeSpan.FromSeconds(3));
        PumpEventsBriefly(100);
        Assert.AreEqual(1, intercepted.Count, "Ctrl+Shift+R com auto-repeat deve executar exatamente uma vez.");
        Assert.AreEqual(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.R, intercepted[0]);

        // 4. Ctrl+Shift+D dispara exatamente 1 vez.
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.D, IntPtr.Zero);
        PostMessage(ihHwnd, 0x0100, (IntPtr)System.Windows.Forms.Keys.D, (IntPtr)(1L << 30));
        WaitUntil(() => intercepted.Count >= 2, TimeSpan.FromSeconds(3));
        PumpEventsBriefly(100);
        Assert.AreEqual(2, intercepted.Count, "Ctrl+Shift+D deve executar exatamente uma vez.");
        Assert.AreEqual(System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift | System.Windows.Forms.Keys.D, intercepted[1]);

        // 5. Desconexão e descarte removem o interceptador sem referências residuais.
        rdpHost.DisconnectSession();
        Assert.AreEqual(IntPtr.Zero, rdpHost.AttachedInputWindowHandle, "DisconnectSession deve liberar o handle do interceptador nativo.");
        hostForm.Close();
        System.Windows.Forms.Application.DoEvents();
    }

    [STATestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void Bug11_NativeInputWindowInterceptor_IsolatesSessionsAcrossPrimaryAndSecondaryWindows()
    {
        using IsolatedTestEnvironment env = new();
        using MainForm form = WinFormsTestHelper.CreateIsolatedMainForm(env);
        RdgFileSource rdg = RdgFileSource.CreateNew("Bug11Isolation");
        RdgNode srvPrimary = rdg.Document.AddServer(rdg.Roots[0], "SRV-PRIMARY", "192.0.2.121");
        RdgNode srvBackground = rdg.Document.AddServer(rdg.Roots[0], "SRV-BACKGROUND", "192.0.2.122");
        RdgNode srvSecondary = rdg.Document.AddServer(rdg.Roots[0], "SRV-SECONDARY", "192.0.2.123");
        form.SetSource(rdg);
        form.Opacity = 0;
        form.ShowInTaskbar = false;
        form.Show();
        System.Windows.Forms.Application.DoEvents();

        RdpSession sessionPrimary = form.GetOrCreateSession(srvPrimary);
        RdpSession sessionBackground = form.GetOrCreateSession(srvBackground);
        RdpSession sessionSecondary = form.GetOrCreateSession(srvSecondary);

        // Destaca sessionSecondary para janela secundária e mantém sessionPrimary selecionada na janela principal.
        SessionWindowForm? secondaryWindow = form.DetachSessionToNewWindow(sessionSecondary);
        Assert.IsNotNull(secondaryWindow);
        secondaryWindow.Opacity = 0;
        form.ActivateSession(sessionPrimary);
        System.Windows.Forms.Application.DoEvents();

        // Conecta as três sessões contra TEST-NET-1 para obter IHWindowClass nativos reais.
        sessionPrimary.RdpHost!.ConnectTo("192.0.2.121");
        sessionBackground.RdpHost!.ConnectTo("192.0.2.122");
        sessionSecondary.RdpHost!.ConnectTo("192.0.2.123");

        IntPtr ihPrimary = WaitForAttachedInputWindow(sessionPrimary.RdpHost, TimeSpan.FromSeconds(5));
        IntPtr ihBackground = WaitForAttachedInputWindow(sessionBackground.RdpHost, TimeSpan.FromSeconds(5));
        IntPtr ihSecondary = WaitForAttachedInputWindow(sessionSecondary.RdpHost, TimeSpan.FromSeconds(5));
        Assert.AreNotEqual(IntPtr.Zero, ihPrimary);
        Assert.AreNotEqual(IntPtr.Zero, ihBackground);
        Assert.AreNotEqual(IntPtr.Zero, ihSecondary);

        System.Windows.Forms.Keys ctrlShift = System.Windows.Forms.Keys.Control | System.Windows.Forms.Keys.Shift;
        sessionPrimary.RdpHost.SetModifierKeysProviderForTesting(() => ctrlShift);
        sessionBackground.RdpHost.SetModifierKeysProviderForTesting(() => ctrlShift);
        sessionSecondary.RdpHost.SetModifierKeysProviderForTesting(() => ctrlShift);

        // 1. Atalho em aba não selecionada (sessionBackground) é ignorado e não afeta nenhuma sessão.
        PostMessage(ihBackground, 0x0100, (IntPtr)System.Windows.Forms.Keys.D, IntPtr.Zero);
        PumpEventsBriefly(150);
        Assert.AreNotEqual(RdpConnectionState.Disconnected, sessionBackground.ConnectionState, "Aba em segundo plano não deve disparar desconexão.");
        Assert.AreNotEqual(RdpConnectionState.Disconnected, sessionPrimary.ConnectionState);
        Assert.AreNotEqual(RdpConnectionState.Disconnected, sessionSecondary.ConnectionState);

        // 2. Ctrl+Shift+D em sessionSecondary (janela secundária) desconecta exclusivamente sessionSecondary.
        PostMessage(ihSecondary, 0x0100, (IntPtr)System.Windows.Forms.Keys.D, IntPtr.Zero);
        WaitUntil(() => sessionSecondary.ConnectionState == RdpConnectionState.Disconnected, TimeSpan.FromSeconds(5));
        Assert.AreEqual(RdpConnectionState.Disconnected, sessionSecondary.ConnectionState);
        Assert.AreEqual(IntPtr.Zero, sessionSecondary.RdpHost.AttachedInputWindowHandle);
        Assert.AreNotEqual(RdpConnectionState.Disconnected, sessionPrimary.ConnectionState, "Desconexão na janela secundária não deve afetar a janela principal.");

        // 3. Ctrl+Shift+R em sessionPrimary (janela principal) reconecta exclusivamente sessionPrimary,
        //    substituindo o RdpClientHost antigo (com descarte limpo do interceptador) e reanexando o novo host.
        RdpClientHost originalPrimaryHost = sessionPrimary.RdpHost;
        PostMessage(ihPrimary, 0x0100, (IntPtr)System.Windows.Forms.Keys.R, IntPtr.Zero);
        WaitUntil(() => !ReferenceEquals(originalPrimaryHost, sessionPrimary.RdpHost), TimeSpan.FromSeconds(5));
        Assert.AreEqual(IntPtr.Zero, originalPrimaryHost.AttachedInputWindowHandle, "Host substituído na reconexão deve descartar o interceptador.");
        Assert.AreEqual(RdpConnectionState.Disconnected, sessionSecondary.ConnectionState, "Reconexão na janela principal não deve alterar a janela secundária.");

        // Limpeza final: desconecta e fecha todas as sessões e confirma descarte sem handles residuais.
        RdpClientHost? replacedPrimaryHost = sessionPrimary.RdpHost;
        RdpClientHost? backgroundHost = sessionBackground.RdpHost;
        sessionPrimary.Disconnect();
        sessionBackground.Disconnect();
        rdg.RestoreDirtyState(false, false);
        form.Close();
        System.Windows.Forms.Application.DoEvents();

        Assert.AreEqual(IntPtr.Zero, replacedPrimaryHost?.AttachedInputWindowHandle ?? IntPtr.Zero);
        Assert.AreEqual(IntPtr.Zero, backgroundHost?.AttachedInputWindowHandle ?? IntPtr.Zero);
    }

    private static IntPtr WaitForAttachedInputWindow(RdpClientHost host, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            host.EnsureInputWindowAttached();
            if (host.AttachedInputWindowHandle != IntPtr.Zero)
            {
                return host.AttachedInputWindowHandle;
            }

            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(20);
        }

        return host.AttachedInputWindowHandle;
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(20);
        }
    }

    private static void PumpEventsBriefly(int milliseconds)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private sealed class FakeRdpComClient : IMsRdpPreferredRedirectionInfo
    {
        private readonly bool _ignoreRedirWrite;
        private bool _useRedirectionServerName;

        public string Server { get; set; } = string.Empty;
        public int DesktopWidth { get; set; }
        public int DesktopHeight { get; set; }
        public int ColorDepth { get; set; }
        public string ConnectingText { get; set; } = string.Empty;
        public string ConnectedStatusText { get; set; } = string.Empty;
        public string DisconnectedText { get; set; } = string.Empty;
        public FakeSecuredSettings SecuredSettings2 { get; } = new();
        public FakeAdvancedSettings AdvancedSettings9 { get; }
        public FakeTransportSettings? TransportSettings { get; }
        public FakeTransportSettings2? TransportSettings2 { get; }

        public bool UseRedirectionServerName
        {
            get => _useRedirectionServerName;
            set => _useRedirectionServerName = !_ignoreRedirWrite && value;
        }

        public bool ConnectCalled { get; private set; }
        public void Connect() => ConnectCalled = true;

        public FakeRdpComClient(
            bool includeTransport,
            bool includeTransport2,
            int gatewaySupported,
            bool throwComOnHostname = false,
            bool ignoreUsageWrite = false,
            bool ignoreLoadBalanceWrite = false,
            bool ignoreRedirWrite = false)
        {
            _ignoreRedirWrite = ignoreRedirWrite;
            AdvancedSettings9 = new FakeAdvancedSettings(ignoreLoadBalanceWrite);
            if (includeTransport2)
            {
                TransportSettings2 = new FakeTransportSettings2(gatewaySupported, throwComOnHostname, ignoreUsageWrite);
                TransportSettings = includeTransport ? TransportSettings2 : null;
            }
            else if (includeTransport)
            {
                TransportSettings = new FakeTransportSettings(gatewaySupported, throwComOnHostname, ignoreUsageWrite);
            }
        }
    }

    private sealed class FakeClientWithoutPreferredRedirection
    {
        public FakeAdvancedSettings AdvancedSettings9 { get; } = new(ignoreLoadBalanceWrite: false);
    }

    private sealed class FakeSecuredSettings
    {
        public int KeyboardHookMode { get; set; }
    }

    private sealed class FakeAdvancedSettings(bool ignoreLoadBalanceWrite = false)
    {
        private string _loadBalanceInfo = string.Empty;

        public bool SmartSizing { get; set; }
        public int AuthenticationLevel { get; set; }
        public bool EnableCredSspSupport { get; set; }
        public bool GrabFocusOnConnect { get; set; }
        public bool RedirectClipboard { get; set; }
        public string LoadBalanceInfo
        {
            get => _loadBalanceInfo;
            set => _loadBalanceInfo = ignoreLoadBalanceWrite ? string.Empty : value;
        }
    }

    private class FakeTransportSettings(int supported, bool throwComOnHostname, bool ignoreUsageWrite)
    {
        private uint _usageMethod;
        private string _hostname = string.Empty;

        public int GatewayIsSupported => supported;
        public uint GatewayProfileUsageMethod { get; set; }
        public uint GatewayUsageMethod
        {
            get => _usageMethod;
            set => _usageMethod = ignoreUsageWrite ? 0u : value;
        }
        public string GatewayHostname
        {
            get => _hostname;
            set
            {
                if (throwComOnHostname)
                {
                    throw new COMException("Falha simulada COM em GatewayHostname.", unchecked((int)0x80004005));
                }

                _hostname = value;
            }
        }
        public uint GatewayCredsSource { get; set; }
    }

    private sealed class FakeTransportSettings2(int supported, bool throwComOnHostname, bool ignoreUsageWrite)
        : FakeTransportSettings(supported, throwComOnHostname, ignoreUsageWrite)
    {
        public uint GatewayCredSharing { get; set; }
    }
}
