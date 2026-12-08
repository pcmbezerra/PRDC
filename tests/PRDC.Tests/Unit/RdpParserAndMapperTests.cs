using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PRDC.Tests.Helpers;

namespace PRDC.Tests.Unit;

[TestClass]
public sealed class RdpParserAndMapperTests
{
    [TestMethod]
    public void ParseFile_SupportsEncodingsLineEndingsAndColonsInValues()
    {
        using IsolatedTestEnvironment env = new();
        string dir = Path.Combine(env.RootDirectory, "rdp-enc");
        Directory.CreateDirectory(dir);

        string sample = "full address:s:[2001:db8::1]:3390\nusername:s:CONTOSO\\dba\nredirectclipboard:i:1\n";

        Encoding[] encodings =
        [
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            new UnicodeEncoding(bigEndian: false, byteOrderMark: false),
            Encoding.Latin1
        ];

        for (int i = 0; i < encodings.Length; i++)
        {
            string path = Path.Combine(dir, $"srv-{i}.rdp");
            File.WriteAllBytes(path, encodings[i].GetBytes(sample.Replace("\n", i % 2 == 0 ? "\r\n" : "\n", StringComparison.Ordinal)));

            RdpParsedFile parsed = RdpFileParser.ParseFile(path);
            Assert.IsTrue(parsed.IsSuccess, $"Encoding index {i} ({parsed.DetectedEncodingName}) falhou: {parsed.ErrorMessage}");
            Assert.AreEqual("2001:db8::1", parsed.Host);
            Assert.AreEqual(3390, parsed.Port);
            Assert.IsTrue(parsed.HasExplicitPort);
            Assert.AreEqual(@"CONTOSO\dba", parsed.Properties["username"].RawValue);
        }
    }

    [TestMethod]
    public void ParseAddressAndPort_HandlesIpv4Ipv6HostnamePortsAndInvalidCases()
    {
        Assert.IsTrue(RdpFileParser.TryParseAddressAndPort("192.0.2.10", out string h1, out int p1, out bool exp1, out _));
        Assert.AreEqual("192.0.2.10", h1);
        Assert.AreEqual(3389, p1);
        Assert.IsFalse(exp1);

        Assert.IsTrue(RdpFileParser.TryParseAddressAndPort("192.0.2.10:3395", out string h2, out int p2, out bool exp2, out _));
        Assert.AreEqual("192.0.2.10", h2);
        Assert.AreEqual(3395, p2);
        Assert.IsTrue(exp2);

        Assert.IsTrue(RdpFileParser.TryParseAddressAndPort("2001:db8::5", out string h3, out int p3, out bool exp3, out _));
        Assert.AreEqual("2001:db8::5", h3);
        Assert.AreEqual(3389, p3);
        Assert.IsFalse(exp3);

        Assert.IsTrue(RdpFileParser.TryParseAddressAndPort("[2001:db8::5]:4000", out string h4, out int p4, out bool exp4, out _));
        Assert.AreEqual("2001:db8::5", h4);
        Assert.AreEqual(4000, p4);
        Assert.IsTrue(exp4);

        Assert.IsTrue(RdpFileParser.TryParseAddressAndPort("sql-prod.corp.internal:3389", out string h5, out int p5, out bool exp5, out _));
        Assert.AreEqual("sql-prod.corp.internal", h5);
        Assert.AreEqual(3389, p5);
        Assert.IsTrue(exp5);

        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort(string.Empty, out _, out _, out _, out _));
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("host:99999", out _, out _, out _, out _));
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("host:0", out _, out _, out _, out _));
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("[2001:db8::1", out _, out _, out _, out _));
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("host:abc", out _, out _, out _, out _));
    }

    [TestMethod]
    public void ParseContent_HandlesDuplicatePropertiesMalformedLinesEmptyAndOversizedFiles()
    {
        using IsolatedTestEnvironment env = new();
        string emptyPath = Path.Combine(env.RootDirectory, "empty.rdp");
        File.WriteAllText(emptyPath, string.Empty);
        RdpParsedFile emptyParsed = RdpFileParser.ParseFile(emptyPath);
        Assert.IsFalse(emptyParsed.IsSuccess);

        string hugePath = Path.Combine(env.RootDirectory, "huge.rdp");
        File.WriteAllBytes(hugePath, new byte[RdpFileParser.MaxFileSizeBytes + 1]);
        RdpParsedFile hugeParsed = RdpFileParser.ParseFile(hugePath);
        Assert.IsFalse(hugeParsed.IsSuccess);

        string content = """
            full address:s:old-host.invalid
            malformed line without colons
            unknown:z:123
            full address:s:final-host.invalid
            desktopwidth:i:1920
            desktopwidth:i:2560
            """;

        RdpParsedFile parsed = RdpFileParser.ParseContent("test.rdp", "test", "UTF-8", content);
        Assert.IsTrue(parsed.IsSuccess);
        Assert.AreEqual("final-host.invalid", parsed.Host);
        Assert.AreEqual("2560", parsed.Properties["desktopwidth"].RawValue);
        Assert.HasCount(2, parsed.DuplicateProperties);
        Assert.HasCount(2, parsed.MalformedLines);
    }

    [TestMethod]
    public void Mapper_ClassifiesSupportedUnsupportedInvalidAndSecurityBlockedWithoutExposingCredentials()
    {
        const string secretHexBlob = "01000000D08C9DDF0115D1118C7A00C04FC297EB";
        string content = $"""
            full address:s:db-prod-01.corp.invalid:3391
            username:s:dba_user
            domain:s:CORP
            desktopwidth:i:1920
            desktopheight:i:1080
            screen mode id:i:2
            redirectclipboard:i:1
            redirectprinters:i:0
            redirectdrives:i:1
            drivestoredirect:s:C:\
            audiomode:i:0
            administrativesession:i:1
            gatewayhostname:s:rdgw.corp.invalid
            gatewayusagemethod:i:1
            gatewaycredentialssource:i:4
            authentication level:i:0
            enablecredsspsupport:i:0
            password 51:b:{secretHexBlob}
            alternate shell:s:cmd.exe
            remoteapplicationprogram:s:||notepad
            customunknown:s:value
            bad_line
            """;

        RdpParsedFile parsed = RdpFileParser.ParseContent("db-prod-01.rdp", "db-prod-01", "UTF-8", content);
        Assert.IsTrue(parsed.IsSuccess);

        // O valor sensível nunca deve ser retido na propriedade parseada.
        Assert.IsTrue(parsed.Properties["password 51"].IsSensitive);
        Assert.AreEqual(string.Empty, parsed.Properties["password 51"].RawValue);

        RdpImportMappingResult mapped = RdpImportMapper.Map(parsed);
        Assert.IsTrue(mapped.IsValid);
        Assert.AreEqual("db-prod-01", mapped.DisplayName);
        Assert.AreEqual("db-prod-01.corp.invalid", mapped.HostName);
        Assert.AreEqual(3391, mapped.Port);

        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "full address" && p.Classification == RdpPropertyClassification.SupportedImported));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "password 51" && p.Classification == RdpPropertyClassification.SecurityBlocked));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "authentication level" && p.Classification == RdpPropertyClassification.SecurityBlocked));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "enablecredsspsupport" && p.Classification == RdpPropertyClassification.SecurityBlocked));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "alternate shell" && p.Classification == RdpPropertyClassification.SecurityBlocked));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "remoteapplicationprogram" && p.Classification == RdpPropertyClassification.SecurityBlocked));

        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "port" && p.Classification == RdpPropertyClassification.Unsupported));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "gatewayhostname" && p.Classification == RdpPropertyClassification.SupportedImported));
        Assert.IsTrue(mapped.Properties.Any(p => p.PropertyName == "customunknown" && p.Classification == RdpPropertyClassification.Unsupported));
        Assert.IsGreaterThanOrEqualTo(1, mapped.InvalidCount);

        // Nenhuma razão gerada pode vazar o blob secreto.
        Assert.IsFalse(mapped.Properties.Any(p => p.Reason.Contains(secretHexBlob, StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void CriticalIncompatibilities_PortGatewayClipboardAuthCredSspAndRestrictedModes_BlockImportByDefault()
    {
        (string Name, string Content, bool ExpectBlocked)[] cases =
        [
            ("port-url-nondefault", "full address:s:sql01.corp.invalid:3390\n", true),
            ("server-port-nondefault", "full address:s:sql01.corp.invalid\nserver port:i:3392\n", true),
            ("port-conflict", "full address:s:sql01.corp.invalid:3389\nserver port:i:3392\n", true),
            ("port-invalid", "full address:s:sql01.corp.invalid\nserver port:i:70000\n", true),
            ("port-default-explicit", "full address:s:sql01.corp.invalid:3389\nserver port:i:3389\n", false),
            ("gateway-mandatory-1", "full address:s:sql01.corp.invalid\ngatewayusagemethod:i:1\ngatewayhostname:s:gw.corp.invalid\n", false),
            ("gateway-mandatory-missing-host", "full address:s:sql01.corp.invalid\ngatewayusagemethod:i:1\n", true),
            ("gateway-detect-2", "full address:s:sql01.corp.invalid\ngatewayusagemethod:i:2\n", true),
            ("gateway-default-3", "full address:s:sql01.corp.invalid\ngatewayusagemethod:i:3\n", true),
            ("gateway-host-without-disable", "full address:s:sql01.corp.invalid\ngatewayhostname:s:gw.corp.invalid\n", true),
            ("gateway-disabled-4-with-residual-host", "full address:s:sql01.corp.invalid\ngatewayusagemethod:i:4\ngatewayhostname:s:gw.corp.invalid\n", false),
            ("gateway-disabled-0-empty-host", "full address:s:sql01.corp.invalid\ngatewayusagemethod:i:0\ngatewayhostname:s:\n", false),
            ("kdcproxy-active", "full address:s:sql01.corp.invalid\nkdcproxyname:s:kdc.corp.invalid\n", true),
            ("clipboard-disabled", "full address:s:sql01.corp.invalid\nredirectclipboard:i:0\n", true),
            ("clipboard-enabled", "full address:s:sql01.corp.invalid\nredirectclipboard:i:1\n", false),
            ("auth-stricter-level-1", "full address:s:sql01.corp.invalid\nauthentication level:i:1\n", true),
            ("auth-compatible-level-2", "full address:s:sql01.corp.invalid\nauthentication level:i:2\n", false),
            ("auth-weaker-upgraded-level-0", "full address:s:sql01.corp.invalid\nauthentication level:i:0\n", false),
            ("credssp-disabled", "full address:s:sql01.corp.invalid\nenablecredsspsupport:i:0\n", true),
            ("credssp-enabled", "full address:s:sql01.corp.invalid\nenablecredsspsupport:i:1\n", false),
            ("tls-negotiate-disabled", "full address:s:sql01.corp.invalid\nnegotiate security layer:i:0\n", true),
            ("restricted-admin-required", "full address:s:sql01.corp.invalid\nrestrictedadmin mode:i:1\n", true),
            ("remote-cred-guard-required", "full address:s:sql01.corp.invalid\nredirectedauthentication:i:1\n", true),
            ("entra-aad-required", "full address:s:sql01.corp.invalid\nenablerdsaadauth:i:1\n", true),
            ("remoteapp-mode", "full address:s:sql01.corp.invalid\nremoteapplicationmode:i:1\n", true),
            ("alternate-shell", "full address:s:sql01.corp.invalid\nalternate shell:s:powershell.exe\n", true),
            ("informative-only-props", "full address:s:sql01.corp.invalid\nusername:s:admin\ndomain:s:CORP\ndesktopwidth:i:1920\nredirectdrives:i:1\n", false)
        ];

        using RdgFileSource target = RdgFileSource.CreateNew("CheckMatrix");

        foreach ((string name, string content, bool expectBlocked) in cases)
        {
            RdpParsedFile parsed = RdpFileParser.ParseContent($"{name}.rdp", name, "UTF-8", content);
            Assert.IsTrue(parsed.IsSuccess, $"Case '{name}' deveria fazer parse com sucesso.");

            RdpImportMappingResult mapped = RdpImportMapper.Map(parsed);
            Assert.AreEqual(expectBlocked, mapped.HasCriticalIncompatibility, $"Case '{name}' falhou em HasCriticalIncompatibility. Motivo: {mapped.CriticalBlockReason}");

            PreparedRdpBatch batch = new([new PreparedRdpImportCandidate($"{name}.rdp", [], mapped)], 0);
            RdpImportPlan plan = RdpImportService.BuildPlanFromPrepared(target, target.Roots[0], batch);
            RdpImportPlanItem item = plan.Items.Single();

            if (expectBlocked)
            {
                Assert.AreEqual(RdpImportItemStatus.Blocked, item.Status, $"Case '{name}' deveria ficar Blocked.");
                Assert.IsFalse(item.IncludeInImport, $"Case '{name}' não pode ser incluído por padrão.");
                Assert.IsFalse(string.IsNullOrWhiteSpace(item.StatusReason), $"Case '{name}' deve expor motivo na prévia.");

                // Mesmo se forçado manualmente em código, ApplyPlan jamais deve importar item Blocked.
                item.IncludeInImport = true;
                RdpImportSummary blockedSummary = RdpImportService.ApplyPlan(plan);
                Assert.AreEqual(0, blockedSummary.ConnectionsImported, $"Case '{name}' não pode ser importado em ApplyPlan.");
            }
            else
            {
                Assert.AreEqual(RdpImportItemStatus.Ready, item.Status, $"Case '{name}' deveria ficar Ready. Motivo: {item.StatusReason}");
                Assert.IsTrue(item.IncludeInImport, $"Case '{name}' deveria estar selecionado por padrão.");
            }
        }
    }

    [TestMethod]
    public void Ipv6CanonicalizationAmbiguousHostsAndZeroSecretRetention_AreEnforcedEndToEnd()
    {
        // Rejeita inteiros puros e IPv4 incompleto/entre colchetes que causariam destino ambíguo.
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("3232235777", out _, out _, out _, out _));
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("10.1", out _, out _, out _, out _));
        Assert.IsFalse(RdpFileParser.TryParseAddressAndPort("[192.0.2.10]", out _, out _, out _, out _));

        // Suporta IPv6 comprimido, expandido, loopback e link-local com ScopeId numérico.
        Assert.IsTrue(RdpFileParser.TryParseAddressAndPort("[fe80::1%12]:3389", out string linkLocalHost, out int linkLocalPort, out _, out _));
        Assert.AreEqual("fe80::1%12", linkLocalHost);
        Assert.AreEqual(3389, linkLocalPort);

        Assert.AreEqual(
            RdpFileParser.NormalizeHostForComparison("2001:0db8:0000:0000:0000:0000:0000:0001"),
            RdpFileParser.NormalizeHostForComparison("[2001:db8::1]"));

        // Segredos variados e blobs binários jamais podem permanecer em modelo, XML ou mensagens.
        const string clearSecret = "MySup3rS3cretP@ss!";
        const string tokenSecret = "BearerJwtTokenXYZ987654";
        const string pcbSecret = "HyperVPreconnectionSecret";
        const string binSecret = "AABBCCDDEEFF001122334455";
        const string pinSecret = "948271";
        const string accountUser = "svc_SensitiveAccountName";
        const string accountDomain = "CORPSECRET";

        string rdpContent = $"""
            full address:s:[2001:db8::42]:3389
            username:s:{accountUser}
            domain:s:{accountDomain}
            clear password:s:{clearSecret}
            gatewayaccesstoken:s:{tokenSecret}
            pcb:s:{pcbSecret}
            custombinary:b:{binSecret}
            smartcard pin:s:{pinSecret}
            """;

        RdpParsedFile parsed = RdpFileParser.ParseContent("ipv6-sec.rdp", "IPV6-SEC", "UTF-8", rdpContent);
        Assert.IsTrue(parsed.IsSuccess);
        Assert.AreEqual("2001:db8::42", parsed.Host);

        foreach (string secret in new[] { clearSecret, tokenSecret, pcbSecret, binSecret, pinSecret })
        {
            Assert.IsFalse(parsed.Properties.Values.Any(p => p.RawValue.Contains(secret, StringComparison.Ordinal)));
        }

        RdpImportMappingResult mapped = RdpImportMapper.Map(parsed);
        Assert.IsFalse(mapped.HasCriticalIncompatibility);

        using RdgFileSource rdg = RdgFileSource.CreateNew("SecCheck");
        PreparedRdpBatch batch = new([new PreparedRdpImportCandidate("ipv6-sec.rdp", [], mapped)], 0);
        RdpImportPlan plan = RdpImportService.BuildPlanFromPrepared(rdg, rdg.Roots[0], batch);
        RdpImportSummary summary = RdpImportService.ApplyPlan(plan);
        Assert.AreEqual(1, summary.ConnectionsImported);

        string xmlText = rdg.Roots[0].Element.Document!.ToString();
        Assert.Contains("2001:db8::42", xmlText, StringComparison.Ordinal);
        foreach (string forbiddenInXml in new[] { clearSecret, tokenSecret, pcbSecret, binSecret, pinSecret, accountUser, accountDomain })
        {
            Assert.DoesNotContain(forbiddenInXml, xmlText, StringComparison.OrdinalIgnoreCase);
            Assert.IsFalse(mapped.Properties.Any(p => p.Reason.Contains(forbiddenInXml, StringComparison.OrdinalIgnoreCase)));
        }
    }
}
