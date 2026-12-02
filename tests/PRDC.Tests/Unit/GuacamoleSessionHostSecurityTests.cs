using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PRDC.Tests.Unit;

[TestClass]
[TestCategory("Unit")]
public sealed class GuacamoleSessionHostSecurityTests
{
    private static readonly Uri BaseGuacUri = new("https://guac.example.invalid/guacamole/");
    private static readonly Uri RootGuacUri = new("https://guac.example.invalid/");
    private static readonly Uri CustomPortBaseUri = new("https://guac.example.invalid:8443/guacamole/");

    [TestMethod]
    [DataRow("about:blank", DisplayName = "AboutBlank")]
    [DataRow("https://guac.example.invalid/guacamole/", DisplayName = "ExactBase")]
    [DataRow("https://guac.example.invalid/guacamole/#/client/YWJj", DisplayName = "ClientFragment")]
    [DataRow("HTTPS://GUAC.EXAMPLE.INVALID/GUACAMOLE/api/tokens", DisplayName = "CaseInsensitive")]
    [DataRow("https://guac.example.invalid/guacamole/api/session/tunnels/abc-123/protocol", DisplayName = "TunnelPath")]
    [DataRow("https://guac.example.invalid/guacamole/app.min.js?v=1.5.5", DisplayName = "StaticAssetWithDotsAndQuery")]
    [DataRow("https://guac.example.invalid/guacamole/translations/pt%20BR.json", DisplayName = "SafePercentEncodedSpaceInPath")]
    [DataRow("https://guac.example.invalid/guacamole/translations/usu%C3%A1rio.json", DisplayName = "SafePercentEncodedUtf8InPath")]
    [DataRow("https://guac.example.invalid:443/guacamole/api/tokens", DisplayName = "ExplicitDefaultHttpsPort")]
    [DataRow("https://guac.example.invalid/guacamole/?redirect=%2Fclient%2F..&user=dba@example.invalid#/client/YWJj/..%2fdef", DisplayName = "EncodedSlashesDotsAndAtInQueryAndFragmentAllowed")]
    public void IsAllowedUri_ValidSameOriginAndPrefix_ReturnsTrue(string candidate)
    {
        Assert.IsTrue(GuacamoleSessionHost.IsAllowedUri(BaseGuacUri, candidate));
    }

    [TestMethod]
    [DataRow(null, DisplayName = "NullUri")]
    [DataRow("", DisplayName = "EmptyUri")]
    [DataRow("   ", DisplayName = "WhitespaceUri")]
    [DataRow("not-a-valid-uri", DisplayName = "RelativeOrMalformed")]
    [DataRow("javascript:alert(1)", DisplayName = "JavaScriptScheme")]
    [DataRow("file:///C:/Windows/win.ini", DisplayName = "FileScheme")]
    [DataRow("http://guac.example.invalid/guacamole/", DisplayName = "DowngradedHttpScheme")]
    [DataRow("https://evil.example.invalid/guacamole/", DisplayName = "DifferentHost")]
    [DataRow("https://guac.example.invalid.evil.invalid/guacamole/", DisplayName = "LookalikeSubdomainHost")]
    [DataRow("https://guac.example.invalid:8443/guacamole/", DisplayName = "DifferentPort")]
    [DataRow("https://guac.example.invalid/guacamole", DisplayName = "MissingTrailingSlashPrefix")]
    [DataRow("https://guac.example.invalid/guacamole-evil/index.html", DisplayName = "LookalikePathPrefix")]
    [DataRow("https://guac.example.invalid/guacamole/../admin", DisplayName = "ExplicitDotDotTraversal")]
    [DataRow("https://guac.example.invalid/other/app", DisplayName = "OutsidePathPrefix")]
    public void IsAllowedUri_UnauthorizedOrMalformedUris_ReturnsFalse(string? candidate)
    {
        Assert.IsFalse(GuacamoleSessionHost.IsAllowedUri(BaseGuacUri, candidate));
    }

    [TestMethod]
    [DataRow("https://guac.example.invalid/guacamole/%2e%2e/admin", DisplayName = "PercentEncodedDotDotTraversal")]
    [DataRow("https://guac.example.invalid/guacamole/%2e%2e%2fadmin", DisplayName = "PercentEncodedDotDotSlashTraversal")]
    [DataRow("https://guac.example.invalid/guacamole/%2E%2E/admin", DisplayName = "PercentEncodedUppercaseDotDot")]
    [DataRow("https://guac.example.invalid/guacamole/%252e%252e%252fadmin", DisplayName = "DoublePercentEncodedTraversal")]
    [DataRow("https://guac.example.invalid/guacamole/%2525252e%2525252e%2525252fadmin", DisplayName = "QuadPercentEncodedTraversalExceedingDecodeLimit")]
    [DataRow("https://guac.example.invalid/guacamole/a%2525252520b", DisplayName = "ResidualPercentEncodingExceedingDecodeLimit")]
    [DataRow("https://guac.example.invalid/guacamole/files/100%25.txt", DisplayName = "ResidualLiteralPercentInPathRejectedFailClosed")]
    [DataRow("https://guac.example.invalid/guacamole/sub/../secret", DisplayName = "RawDotDotSegmentCollapsedInsidePrefix")]
    [DataRow("https://guac.example.invalid/guacamole/./index.html", DisplayName = "RawSingleDotSegmentInPath")]
    [DataRow("https://guac.example.invalid/guacamole/%2e/index.html", DisplayName = "PercentEncodedSingleDotSegmentInPath")]
    [DataRow("https://guac.example.invalid/guacamole/%2e%2e%3bfoo/admin", DisplayName = "PercentEncodedMatrixDotDotSegment")]
    [DataRow("https://guac.example.invalid/guacamole/..%5cadmin", DisplayName = "PercentEncodedBackslashTraversal")]
    [DataRow("https://guac.example.invalid/guacamole\\..\\admin", DisplayName = "LiteralBackslashTraversal")]
    [DataRow("https://guac.example.invalid\\guacamole/", DisplayName = "BackslashImmediatelyAfterAuthority")]
    [DataRow("https://guac.example.invalid/guacamole/..;/manager/html", DisplayName = "ServletMatrixParameterDotDotTraversal")]
    [DataRow("https://guac.example.invalid/guacamole%2f../admin", DisplayName = "EncodedSlashOnPrefixBoundary")]
    [DataRow("https://guac.example.invalid/guacamole/%00/admin", DisplayName = "PercentEncodedNullByteInPath")]
    [DataRow("https://guac.example.invalid/guacamole/%c0%afadmin", DisplayName = "InvalidOverlongUtf8InPath")]
    [DataRow("https://guac.example.invalid/guacamole/%ZZ/admin", DisplayName = "MalformedPercentEscapeInPath")]
    [DataRow("https://attacker:secret@guac.example.invalid/guacamole/", DisplayName = "EmbeddedUserInfoCredentials")]
    [DataRow("https://admin@guac.example.invalid/guacamole/", DisplayName = "EmbeddedUsernameOnly")]
    [DataRow("https://@guac.example.invalid/guacamole/", DisplayName = "EmptyUserInfoAtSignInAuthority")]
    public void IsAllowedUri_EncodedPathTraversalOrEmbeddedUserInfo_ShouldBeRejected(string candidate)
    {
        Assert.IsFalse(
            GuacamoleSessionHost.IsAllowedUri(BaseGuacUri, candidate),
            $"URI potencialmente insegura foi aceita fora do escopo esperado: '{candidate}'.");
    }

    [TestMethod]
    public void IsAllowedUri_CustomPortAndRootPath_RespectsExactPortAndBaseValidation()
    {
        Assert.IsTrue(GuacamoleSessionHost.IsAllowedUri(CustomPortBaseUri, "https://guac.example.invalid:8443/guacamole/api/tokens"));
        Assert.IsFalse(GuacamoleSessionHost.IsAllowedUri(CustomPortBaseUri, "https://guac.example.invalid/guacamole/api/tokens"));
        Assert.IsTrue(GuacamoleSessionHost.IsAllowedUri(RootGuacUri, "https://guac.example.invalid/api/tokens"));
        Assert.IsFalse(GuacamoleSessionHost.IsAllowedUri(new Uri("ftp://guac.example.invalid/guacamole/"), "ftp://guac.example.invalid/guacamole/"));
        Assert.IsFalse(GuacamoleSessionHost.IsAllowedUri(new Uri("https://user:pass@guac.example.invalid/guacamole/"), "https://guac.example.invalid/guacamole/"));
        Assert.IsFalse(GuacamoleSessionHost.IsAllowedUri(new Uri("https://@guac.example.invalid/guacamole/"), "https://guac.example.invalid/guacamole/"));
    }

    [TestMethod]
    public void IsTunnelProtocolUri_ValidAndInvalidEndpoints_ClassifiedAccurately()
    {
        Assert.IsTrue(GuacamoleSessionHost.IsTunnelProtocolUri(
            BaseGuacUri,
            "https://guac.example.invalid/guacamole/api/session/tunnels/550e8400-e29b-41d4-a716-446655440000/protocol"));

        Assert.IsTrue(GuacamoleSessionHost.IsTunnelProtocolUri(
            RootGuacUri,
            "https://guac.example.invalid/api/session/tunnels/550e8400-e29b-41d4-a716-446655440000/protocol"));

        // Casos negativos
        Assert.IsFalse(GuacamoleSessionHost.IsTunnelProtocolUri(
            BaseGuacUri,
            "https://guac.example.invalid/guacamole/api/session/tunnels//protocol"));
        Assert.IsFalse(GuacamoleSessionHost.IsTunnelProtocolUri(
            BaseGuacUri,
            "https://guac.example.invalid/guacamole/api/session/tunnels/abc/def/protocol"));
        Assert.IsFalse(GuacamoleSessionHost.IsTunnelProtocolUri(
            BaseGuacUri,
            "https://evil.example.invalid/guacamole/api/session/tunnels/550e8400-e29b-41d4-a716-446655440000/protocol"));
        Assert.IsFalse(GuacamoleSessionHost.IsTunnelProtocolUri(
            BaseGuacUri,
            "https://guac.example.invalid/guacamole/api/session/tunnels/550e8400/status"));
    }

    [TestMethod]
    public void IsTokensUri_ValidAndInvalidEndpoints_ClassifiedAccurately()
    {
        Assert.IsTrue(GuacamoleSessionHost.IsTokensUri(BaseGuacUri, "https://guac.example.invalid/guacamole/api/tokens"));
        Assert.IsTrue(GuacamoleSessionHost.IsTokensUri(BaseGuacUri, "https://guac.example.invalid/guacamole/API/TOKENS"));
        Assert.IsTrue(GuacamoleSessionHost.IsTokensUri(RootGuacUri, "https://guac.example.invalid/api/tokens"));

        Assert.IsFalse(GuacamoleSessionHost.IsTokensUri(BaseGuacUri, "https://guac.example.invalid/guacamole/api/tokens/extra"));
        Assert.IsFalse(GuacamoleSessionHost.IsTokensUri(BaseGuacUri, "https://evil.example.invalid/guacamole/api/tokens"));
        Assert.IsFalse(GuacamoleSessionHost.IsTokensUri(BaseGuacUri, "https://guac.example.invalid:8443/guacamole/api/tokens"));
    }

    [TestMethod]
    public void GuacamoleConnectionReference_BuildClientUri_EncodesIdentifierAndValidatesBaseUri()
    {
        GuacamoleConnectionReference reference = new(
            new Uri("https://guac.example.invalid/guacamole"),
            "postgresql",
            "42",
            "SQL-GUAC-01",
            "rdp");

        Uri clientUri = reference.BuildClientUri();
        Assert.AreEqual("https://guac.example.invalid/guacamole/", reference.BaseUri.AbsoluteUri);
        Assert.StartsWith("https://guac.example.invalid/guacamole/#/client/", clientUri.AbsoluteUri);
        Assert.IsTrue(GuacamoleSessionHost.IsAllowedUri(reference.BaseUri, clientUri.AbsoluteUri));

        Assert.ThrowsExactly<ArgumentException>(() =>
            new GuacamoleConnectionReference(new Uri("ftp://guac.example.invalid/"), "pg", "1", "Invalid", "rdp"));
    }
}
