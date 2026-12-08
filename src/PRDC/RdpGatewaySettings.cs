using System;
using System.Globalization;
using System.Xml.Linq;

namespace PRDC;

/// <summary>
/// Configurações não secretas de RD Gateway resolvidas de arquivos .rdp ou .rdg (RDCMan)
/// e aplicadas via IMsRdpClientTransportSettings / IMsRdpClientTransportSettings2.
/// </summary>
internal sealed record RdpGatewaySettings
{
    public const uint UsageModeNoneDirect = 0;
    public const uint UsageModeDirect = 1;
    public const uint UsageModeDetect = 2;
    public const uint UsageModeDefault = 3;
    public const uint UsageModeNoneDetect = 4;

    public const uint ProfileModeDefault = 0;
    public const uint ProfileModeExplicit = 1;

    public const uint CredsSourceUserPass = 0;
    public const uint CredsSourceSmartCard = 1;
    public const uint CredsSourceAny = 4;
    public const uint CredsSourceCookie = 5;

    public static RdpGatewaySettings Disabled { get; } = new()
    {
        Enabled = false,
        HostName = string.Empty,
        UsageMethod = UsageModeNoneDirect,
        ProfileUsageMethod = ProfileModeDefault,
        CredentialsSource = CredsSourceAny,
        CredentialSharing = false
    };

    public bool Enabled { get; init; }
    public string HostName { get; init; } = string.Empty;
    public uint UsageMethod { get; init; } = UsageModeNoneDirect;
    public uint ProfileUsageMethod { get; init; } = ProfileModeDefault;
    public uint CredentialsSource { get; init; } = CredsSourceAny;
    public bool CredentialSharing { get; init; }
    public bool HasUnsupportedConfiguration { get; init; }
    public string? UnsupportedReason { get; init; }

    public static RdpGatewaySettings CreateMandatoryExplicit(
        string hostName,
        uint credentialsSource = CredsSourceAny,
        bool credentialSharing = false)
    {
        if (!TryValidateGatewayHostname(hostName, out string normalizedHost, out string? hostError))
        {
            throw new ArgumentException(hostError ?? "Hostname de RD Gateway inválido.", nameof(hostName));
        }

        if (!IsSupportedCredentialsSource(credentialsSource))
        {
            throw new ArgumentOutOfRangeException(
                nameof(credentialsSource),
                $"Método de autenticação de RD Gateway ({credentialsSource}) não suportado.");
        }

        return new RdpGatewaySettings
        {
            Enabled = true,
            HostName = normalizedHost,
            UsageMethod = UsageModeDirect,
            ProfileUsageMethod = ProfileModeExplicit,
            CredentialsSource = credentialsSource,
            CredentialSharing = credentialSharing
        };
    }

    public static bool IsSupportedCredentialsSource(uint value)
    {
        return value is CredsSourceUserPass or CredsSourceSmartCard or CredsSourceAny;
    }

    public static bool TryValidateGatewayHostname(
        string? rawHostname,
        out string normalizedHostname,
        out string? error)
    {
        normalizedHostname = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawHostname))
        {
            error = "Hostname de RD Gateway ausente ou vazio.";
            return false;
        }

        string candidate = rawHostname.Trim();
        if (!RdpFileParser.TryParseAddressAndPort(candidate, out string parsedHost, out int parsedPort, out bool hasExplicitPort, out string? parseError))
        {
            error = parseError ?? "Hostname de RD Gateway inválido.";
            return false;
        }

        // Preserva porta explícita se informada (ex.: rdgw.corp.invalid:443 ou [2001:db8::1]:443).
        if (hasExplicitPort)
        {
            normalizedHostname = parsedHost.Contains(':')
                ? $"[{parsedHost}]:{parsedPort}"
                : $"{parsedHost}:{parsedPort}";
        }
        else
        {
            normalizedHostname = parsedHost;
        }

        return true;
    }

    /// <summary>
    /// Resolve a configuração efetiva de RD Gateway para um elemento RDG (server, group ou file),
    /// respeitando a herança hierárquica (inherit="FromParent" vs inherit="None") e ignorando
    /// quaisquer elementos de credenciais/senhas eventualmente presentes em arquivos RDG legados.
    /// </summary>
    public static RdpGatewaySettings ResolveEffective(XElement? element)
    {
        XElement? current = element;
        while (current is not null)
        {
            if (current.Name.LocalName is "server" or "group" or "file")
            {
                XElement? gatewayNode = RdgNode.FindChild(current, "gatewaySettings");
                if (gatewayNode is not null)
                {
                    string? inheritAttr = gatewayNode.Attribute("inherit")?.Value?.Trim();
                    bool inheritsFromParent = string.Equals(inheritAttr, "FromParent", StringComparison.OrdinalIgnoreCase)
                        || (string.IsNullOrEmpty(inheritAttr) && RdgNode.FindChild(gatewayNode, "enabled") is null);

                    if (!inheritsFromParent)
                    {
                        return ParseRdgGatewayElement(gatewayNode);
                    }
                }
            }

            current = current.Parent;
        }

        return Disabled;
    }

    /// <summary>
    /// Cria o elemento XML &lt;gatewaySettings inherit="None"&gt; compatível com RDCMan schemaVersion 3,
    /// gravando exclusivamente propriedades não secretas.
    /// </summary>
    public static XElement CreateRdgElement(RdpGatewaySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.Enabled)
        {
            return new XElement("gatewaySettings",
                new XAttribute("inherit", "None"),
                new XElement("enabled", "False"));
        }

        if (settings.HasUnsupportedConfiguration)
        {
            throw new InvalidOperationException(
                settings.UnsupportedReason ?? "Configuração de RD Gateway inválida para persistência RDG.");
        }

        if (!TryValidateGatewayHostname(settings.HostName, out string validHost, out string? hostError)
            || !IsSupportedCredentialsSource(settings.CredentialsSource))
        {
            throw new InvalidOperationException(
                hostError ?? "Configuração de RD Gateway inválida para persistência RDG.");
        }

        return new XElement("gatewaySettings",
            new XAttribute("inherit", "None"),
            new XElement("enabled", "True"),
            new XElement("hostName", validHost),
            new XElement("logonMethod", settings.CredentialsSource.ToString(CultureInfo.InvariantCulture)),
            new XElement("localBypass", "False"),
            new XElement("credSharing", settings.CredentialSharing ? "True" : "False"));
    }

    private static RdpGatewaySettings ParseRdgGatewayElement(XElement gatewayNode)
    {
        string? enabledText = RdgNode.FindChild(gatewayNode, "enabled")?.Value?.Trim();
        if (!bool.TryParse(enabledText, out bool enabled) || !enabled)
        {
            return Disabled;
        }

        string? localBypassText = RdgNode.FindChild(gatewayNode, "localBypass")?.Value?.Trim();
        if (bool.TryParse(localBypassText, out bool localBypass) && localBypass)
        {
            return new RdpGatewaySettings
            {
                Enabled = true,
                HasUnsupportedConfiguration = true,
                UnsupportedReason = "O arquivo RDG configura bypass local de RD Gateway (localBypass=True), que não é suportado no modo obrigatório sem fallback direto."
            };
        }

        string? hostRaw = RdgNode.FindChild(gatewayNode, "hostName")?.Value?.Trim();
        if (!TryValidateGatewayHostname(hostRaw, out string normalizedHost, out string? hostError))
        {
            return new RdpGatewaySettings
            {
                Enabled = true,
                HasUnsupportedConfiguration = true,
                UnsupportedReason = hostError ?? "Hostname de RD Gateway inválido no arquivo RDG."
            };
        }

        uint logonMethod = CredsSourceAny;
        string? logonText = RdgNode.FindChild(gatewayNode, "logonMethod")?.Value?.Trim();
        if (!string.IsNullOrEmpty(logonText))
        {
            if (!uint.TryParse(logonText, NumberStyles.None, CultureInfo.InvariantCulture, out uint parsedLogon)
                || !IsSupportedCredentialsSource(parsedLogon))
            {
                return new RdpGatewaySettings
                {
                    Enabled = true,
                    HostName = normalizedHost,
                    HasUnsupportedConfiguration = true,
                    UnsupportedReason = $"Método de autenticação de RD Gateway no RDG (logonMethod={logonText}) não é suportado."
                };
            }

            logonMethod = parsedLogon;
        }

        bool credSharing = false;
        string? credSharingText = RdgNode.FindChild(gatewayNode, "credSharing")?.Value?.Trim();
        if (!string.IsNullOrEmpty(credSharingText) && bool.TryParse(credSharingText, out bool parsedSharing))
        {
            credSharing = parsedSharing;
        }

        return CreateMandatoryExplicit(normalizedHost, logonMethod, credSharing);
    }
}
