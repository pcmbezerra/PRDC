using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PRDC;

internal enum RdpPropertyClassification
{
    SupportedImported,
    Unsupported,
    Invalid,
    SecurityBlocked
}

internal enum RdpPropertyImpact
{
    Compatible,
    Informational,
    CriticalBlocking
}

internal sealed record RdpMappedPropertyInfo(
    string PropertyName,
    RdpPropertyClassification Classification,
    string Reason,
    RdpPropertyImpact Impact = RdpPropertyImpact.Informational);

internal sealed class RdpImportMappingResult
{
    public required bool IsValid { get; init; }
    public string? ValidationError { get; init; }
    public bool HasCriticalIncompatibility { get; init; }
    public string? CriticalBlockReason { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string HostName { get; init; } = string.Empty;
    public int Port { get; init; } = RdpFileParser.DefaultRdpPort;
    public RdpGatewaySettings GatewaySettings { get; init; } = RdpGatewaySettings.Disabled;
    public RdpConnectionRoutingSettings RoutingSettings { get; init; } = RdpConnectionRoutingSettings.None;
    public required IReadOnlyList<RdpMappedPropertyInfo> Properties { get; init; }

    public int SupportedCount { get; init; }
    public int UnsupportedCount { get; init; }
    public int UnsupportedInformativeCount { get; init; }
    public int UnsupportedCriticalCount { get; init; }
    public int InvalidCount { get; init; }
    public int SecurityBlockedCount { get; init; }
}

/// <summary>
/// Mapeia propriedades de arquivos .rdp para o modelo RDG atual do PRDC, suportando
/// RD Gateway explícito obrigatório (RFC-014.1) e bloqueando por padrão incompatibilidades
/// críticas de destino, transporte, roteamento/broker ou segurança.
/// </summary>
internal static class RdpImportMapper
{
    private static readonly HashSet<string> CredentialPromptProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "prompt for credentials",
        "prompt for credentials on client",
        "disableconnectionsharing"
    };

    private static readonly HashSet<string> InformativeSessionProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktopwidth",
        "desktopheight",
        "screen mode id",
        "smart sizing",
        "session bpp",
        "winposstr",
        "compression",
        "bitmapcachepersistenable",
        "redirectprinters",
        "redirectdrives",
        "drivestoredirect",
        "devicestoredirect",
        "redirectcomports",
        "redirectsmartcards",
        "redirectposdevices",
        "audiomode",
        "audiocapturemode",
        "videoplaybackmode",
        "allow font smoothing",
        "keyboardhook",
        "administrativesession",
        "connect to console",
        "autoreconnection enabled",
        "connection type",
        "networkautodetect",
        "bandwidthautodetect",
        "displayconnectionbar",
        "pinconnectionbar",
        "use multimon",
        "selectedmonitors",
        "span monitors",
        "workspace id"
    };

    private static readonly HashSet<string> AccountIdentifierProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "username",
        "domain"
    };

    public static RdpImportMappingResult Map(RdpParsedFile parsed)
    {
        ArgumentNullException.ThrowIfNull(parsed);

        List<RdpMappedPropertyInfo> mapped = [];

        foreach (RdpMalformedLine badLine in parsed.MalformedLines)
        {
            mapped.Add(new RdpMappedPropertyInfo(
                $"linha {badLine.LineNumber}",
                RdpPropertyClassification.Invalid,
                badLine.Reason,
                RdpPropertyImpact.Informational));
        }

        if (!parsed.IsSuccess || string.IsNullOrWhiteSpace(parsed.Host))
        {
            return new RdpImportMappingResult
            {
                IsValid = false,
                ValidationError = parsed.ErrorMessage ?? "Arquivo .rdp inválido.",
                HasCriticalIncompatibility = true,
                CriticalBlockReason = parsed.ErrorMessage ?? "Arquivo .rdp inválido.",
                DisplayName = parsed.FileNameWithoutExtension,
                HostName = string.Empty,
                Port = RdpFileParser.DefaultRdpPort,
                GatewaySettings = RdpGatewaySettings.Disabled,
                Properties = mapped,
                InvalidCount = mapped.Count
            };
        }

        GatewayEvalContext gatewayContext = EvaluateGatewayContext(parsed);

        if (parsed.HasPortConflictOrInvalidServerPort)
        {
            mapped.Add(new RdpMappedPropertyInfo(
                "port",
                RdpPropertyClassification.Invalid,
                parsed.PortValidationError ?? "Configuração de porta inválida ou conflitante.",
                RdpPropertyImpact.CriticalBlocking));
        }
        else if (parsed.HasExplicitPort
            && parsed.Port != RdpFileParser.DefaultRdpPort
            && !parsed.Properties.ContainsKey("server port"))
        {
            mapped.Add(new RdpMappedPropertyInfo(
                "port",
                RdpPropertyClassification.Unsupported,
                $"Porta TCP {parsed.Port} incompatível: o RdpClientHost atual conecta exclusivamente na porta padrão 3389.",
                RdpPropertyImpact.CriticalBlocking));
        }

        // Se gatewayusagemethod=1 foi declarado mas gatewayhostname está ausente do arquivo, registrar bloqueio explícito.
        if (gatewayContext.IsMandatoryExplicitRequested && !parsed.Properties.ContainsKey("gatewayhostname"))
        {
            mapped.Add(new RdpMappedPropertyInfo(
                "gatewayhostname",
                RdpPropertyClassification.Invalid,
                "RD Gateway obrigatório (gatewayusagemethod=1) exige 'gatewayhostname' válido.",
                RdpPropertyImpact.CriticalBlocking));
        }

        foreach (RdpParsedProperty prop in parsed.Properties.Values)
        {
            mapped.Add(ClassifyProperty(prop, parsed, gatewayContext));
        }

        int supported = 0;
        int unsupported = 0;
        int unsupportedInformative = 0;
        int unsupportedCritical = 0;
        int invalid = 0;
        int blocked = 0;
        List<string> criticalReasons = [];

        foreach (RdpMappedPropertyInfo item in mapped)
        {
            switch (item.Classification)
            {
                case RdpPropertyClassification.SupportedImported:
                    supported++;
                    break;
                case RdpPropertyClassification.Unsupported:
                    unsupported++;
                    if (item.Impact == RdpPropertyImpact.CriticalBlocking)
                    {
                        unsupportedCritical++;
                    }
                    else
                    {
                        unsupportedInformative++;
                    }

                    break;
                case RdpPropertyClassification.Invalid:
                    invalid++;
                    break;
                case RdpPropertyClassification.SecurityBlocked:
                    blocked++;
                    break;
            }

            if (item.Impact == RdpPropertyImpact.CriticalBlocking)
            {
                criticalReasons.Add(item.Reason);
            }
        }

        string displayName = string.IsNullOrWhiteSpace(parsed.FileNameWithoutExtension)
            ? parsed.Host
            : parsed.FileNameWithoutExtension.Trim();

        bool hasCritical = criticalReasons.Count > 0;
        string? criticalReasonText = hasCritical
            ? string.Join(" ", criticalReasons.Distinct(StringComparer.Ordinal))
            : null;

        RdpGatewaySettings effectiveGateway = !hasCritical && gatewayContext.ResolvedGateway is not null
            ? gatewayContext.ResolvedGateway
            : RdpGatewaySettings.Disabled;

        RdpConnectionRoutingSettings effectiveRouting = !hasCritical
            ? ResolveRoutingSettings(parsed)
            : RdpConnectionRoutingSettings.None;

        return new RdpImportMappingResult
        {
            IsValid = true,
            HasCriticalIncompatibility = hasCritical,
            CriticalBlockReason = criticalReasonText,
            DisplayName = displayName,
            HostName = parsed.Host,
            Port = parsed.Port,
            GatewaySettings = effectiveGateway,
            RoutingSettings = effectiveRouting,
            Properties = mapped,
            SupportedCount = supported,
            UnsupportedCount = unsupported,
            UnsupportedInformativeCount = unsupportedInformative,
            UnsupportedCriticalCount = unsupportedCritical,
            InvalidCount = invalid,
            SecurityBlockedCount = blocked
        };
    }

    private static RdpConnectionRoutingSettings ResolveRoutingSettings(RdpParsedFile parsed)
    {
        string opaqueLbi = string.Empty;
        if (parsed.Properties.TryGetValue("loadbalanceinfo", out RdpParsedProperty? lbiProp)
            && !string.IsNullOrEmpty(lbiProp.RawValue)
            && RdpConnectionRoutingSettings.TryValidateLoadBalanceInfo(lbiProp.RawValue, out string validLbi, out _))
        {
            opaqueLbi = validLbi;
        }

        bool useRedir = false;
        if (parsed.Properties.TryGetValue("use redirection server name", out RdpParsedProperty? redirProp)
            && redirProp.Type == RdpPropertyType.Integer
            && int.TryParse(redirProp.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int parsedRedir)
            && parsedRedir == 1)
        {
            useRedir = true;
        }

        return RdpConnectionRoutingSettings.Create(opaqueLbi, useRedir);
    }

    private static GatewayEvalContext EvaluateGatewayContext(RdpParsedFile parsed)
    {
        bool hasUsageMethod = parsed.Properties.TryGetValue("gatewayusagemethod", out RdpParsedProperty? methodProp);
        uint? usageMethod = null;
        if (hasUsageMethod
            && methodProp!.Type == RdpPropertyType.Integer
            && uint.TryParse(methodProp.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint parsedMethod)
            && parsedMethod <= 4)
        {
            usageMethod = parsedMethod;
        }

        bool isExplicitlyDisabled = usageMethod is RdpGatewaySettings.UsageModeNoneDirect or RdpGatewaySettings.UsageModeNoneDetect;
        bool isMandatoryExplicit = usageMethod == RdpGatewaySettings.UsageModeDirect;

        string? normalizedHost = null;
        if (parsed.Properties.TryGetValue("gatewayhostname", out RdpParsedProperty? hostProp)
            && RdpGatewaySettings.TryValidateGatewayHostname(hostProp.RawValue, out string validHost, out _))
        {
            normalizedHost = validHost;
        }

        uint credsSource = RdpGatewaySettings.CredsSourceAny;
        bool credsSourceValid = true;
        if (parsed.Properties.TryGetValue("gatewaycredentialssource", out RdpParsedProperty? credsProp))
        {
            if (credsProp.Type == RdpPropertyType.Integer
                && uint.TryParse(credsProp.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint parsedCreds)
                && RdpGatewaySettings.IsSupportedCredentialsSource(parsedCreds))
            {
                credsSource = parsedCreds;
            }
            else
            {
                credsSourceValid = false;
            }
        }

        bool profileValidForExplicit = true;
        if (parsed.Properties.TryGetValue("gatewayprofileusagemethod", out RdpParsedProperty? profileProp))
        {
            if (profileProp.Type != RdpPropertyType.Integer
                || !uint.TryParse(profileProp.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint parsedProfile)
                || parsedProfile != RdpGatewaySettings.ProfileModeExplicit)
            {
                profileValidForExplicit = false;
            }
        }

        bool credSharing = false;
        bool credSharingValid = true;
        if (parsed.Properties.TryGetValue("promptcredentialonce", out RdpParsedProperty? sharingProp))
        {
            if (sharingProp.Type == RdpPropertyType.Integer
                && uint.TryParse(sharingProp.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint parsedSharing)
                && parsedSharing is 0 or 1)
            {
                credSharing = parsedSharing == 1;
            }
            else
            {
                credSharingValid = false;
            }
        }

        RdpGatewaySettings? resolvedGateway = null;
        if (isMandatoryExplicit
            && normalizedHost is not null
            && credsSourceValid
            && profileValidForExplicit
            && credSharingValid)
        {
            resolvedGateway = RdpGatewaySettings.CreateMandatoryExplicit(normalizedHost, credsSource, credSharing);
        }

        return new GatewayEvalContext(
            UsageMethod: usageMethod,
            IsExplicitlyDisabled: isExplicitlyDisabled,
            IsMandatoryExplicitRequested: isMandatoryExplicit,
            NormalizedGatewayHost: normalizedHost,
            ResolvedGateway: resolvedGateway);
    }

    private static RdpMappedPropertyInfo ClassifyProperty(
        RdpParsedProperty prop,
        RdpParsedFile parsed,
        GatewayEvalContext gw)
    {
        if (string.Equals(prop.Name, "full address", StringComparison.OrdinalIgnoreCase))
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SupportedImported,
                $"Mapeado para server/properties/name ('{parsed.Host}').",
                RdpPropertyImpact.Compatible);
        }

        // Token de pré-autenticação de RD Gateway quando Gateway está ativo bloqueia importação fail-closed.
        if (string.Equals(prop.Name, "gatewayaccesstoken", StringComparison.OrdinalIgnoreCase)
            && gw.IsMandatoryExplicitRequested)
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SecurityBlocked,
                "Pré-autenticação via token de RD Gateway ('gatewayaccesstoken') não é suportada e foi descartada por segurança.",
                RdpPropertyImpact.CriticalBlocking);
        }

        if (prop.IsSensitive)
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SecurityBlocked,
                "Credencial ou blob sensível descartado por segurança (nunca importado nem armazenado).",
                RdpPropertyImpact.Informational);
        }

        if (CredentialPromptProperties.Contains(prop.Name))
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SecurityBlocked,
                "Política de prompt de credenciais controlada pelo cliente PRDC/Windows.",
                RdpPropertyImpact.Informational);
        }

        // Execução de comandos / RemoteApp
        if (string.Equals(prop.Name, "alternate shell", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(prop.RawValue)
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sem shell alternativo configurado.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Execução de 'alternate shell' bloqueada por segurança e incompatível com sessão desktop padrão.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "remoteapplicationmode", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int raMode)
                || raMode is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'remoteapplicationmode'.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return raMode == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sessão desktop padrão (remoteapplicationmode=0).", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Modo RemoteApp (remoteapplicationmode=1) bloqueado e não suportado pelo PRDC.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "remoteapplicationprogram", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(prop.RawValue)
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SecurityBlocked, "Propriedade RemoteApp vazia ignorada.", RdpPropertyImpact.Informational)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Execução de programa RemoteApp bloqueada por segurança.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "shell working directory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prop.Name, "remoteapplicationcmdline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prop.Name, "remoteapplicationname", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prop.Name, "remoteapplicationfile", StringComparison.OrdinalIgnoreCase))
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SecurityBlocked,
                "Parâmetro auxiliar de shell/RemoteApp bloqueado por segurança.",
                RdpPropertyImpact.Informational);
        }

        // Roteamento / Connection Broker / Redirecionamento (RFC-014.2)
        if (string.Equals(prop.Name, "loadbalanceinfo", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(prop.RawValue))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sem token de Connection Broker.", RdpPropertyImpact.Compatible);
            }

            if (prop.Type != RdpPropertyType.String)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Tipo inválido para 'loadbalanceinfo' (esperado string).",
                    RdpPropertyImpact.CriticalBlocking);
            }

            if (!RdpConnectionRoutingSettings.TryValidateLoadBalanceInfo(prop.RawValue, out _, out string? lbiError))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    lbiError ?? "Valor inválido para 'loadbalanceinfo'.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SupportedImported,
                "Roteamento via RD Connection Broker ('loadbalanceinfo') preservado como dado opaco em connectionSettings/loadBalanceInfo.",
                RdpPropertyImpact.Compatible);
        }

        if (string.Equals(prop.Name, "use redirection server name", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int useRedir)
                || useRedir is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.Invalid, "Valor inválido para 'use redirection server name'.", RdpPropertyImpact.CriticalBlocking);
            }

            return useRedir == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sem redirecionamento de nome de servidor.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SupportedImported,
                    "Redirecionamento de nome de servidor ('use redirection server name=1') mapeado para IMsRdpPreferredRedirectionInfo.",
                    RdpPropertyImpact.Compatible);
        }

        if (string.Equals(prop.Name, "signature", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prop.Name, "signscope", StringComparison.OrdinalIgnoreCase))
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.Unsupported,
                "Assinatura digital do arquivo .rdp não é transportada para o formato .rdg; a validação TLS/CredSSP da sessão permanece ativa.",
                RdpPropertyImpact.Informational);
        }

        if (string.Equals(prop.Name, "alternate full address", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(prop.RawValue))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sem endereço alternativo.", RdpPropertyImpact.Compatible);
            }

            bool matchesPrimary = RdpFileParser.TryParseAddressAndPort(prop.RawValue, out string altHost, out int altPort, out _, out _)
                && string.Equals(
                    RdpFileParser.NormalizeHostForComparison(altHost),
                    RdpFileParser.NormalizeHostForComparison(parsed.Host!),
                    StringComparison.Ordinal)
                && altPort == parsed.Port;

            return matchesPrimary
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Endereço alternativo coincide com 'full address'.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Endereço alternativo de roteamento ('alternate full address') diferente do destino principal não é suportado.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        // Políticas de autenticação do servidor
        if (string.Equals(prop.Name, "authentication level", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int authLevel)
                || authLevel is < 0 or > 3)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'authentication level' (esperado 0..3).",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return authLevel switch
            {
                2 => new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SupportedImported,
                    "Compatível com a política nativa do PRDC (AuthenticationLevel = 2).",
                    RdpPropertyImpact.Compatible),
                1 => new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Política mais restritiva exigida (authentication level=1: recusar conexão sem opção de prosseguir); RdpClientHost atual usa nível 2.",
                    RdpPropertyImpact.CriticalBlocking),
                0 => new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Valor 0 ignorado por segurança; PRDC eleva a proteção para AuthenticationLevel = 2.",
                    RdpPropertyImpact.Informational),
                _ => new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Requisito não especificado (authentication level=3); PRDC aplica AuthenticationLevel = 2.",
                    RdpPropertyImpact.Informational)
            };
        }

        // CredSSP / NLA
        if (string.Equals(prop.Name, "enablecredsspsupport", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int credSsp)
                || credSsp is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'enablecredsspsupport' (esperado 0 ou 1).",
                    RdpPropertyImpact.CriticalBlocking);
            }

            if (credSsp == 0)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Incompatibilidade CredSSP: o arquivo define enablecredsspsupport=0, mas o PRDC exige EnableCredSspSupport = true.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SupportedImported,
                "Compatível com a política nativa do PRDC (EnableCredSspSupport = true).",
                RdpPropertyImpact.Compatible);
        }

        // Negociação de TLS/SSL
        if (string.Equals(prop.Name, "negotiate security layer", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int negLayer)
                || negLayer is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'negotiate security layer'.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return negLayer == 1
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Negociação de camada de segurança habilitada.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Camada RDP legada sem negociação TLS (negotiate security layer=0) é incompatível com a segurança do PRDC.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        // Modos de isolamento de credenciais / autenticação federada mais restritivos
        if (string.Equals(prop.Name, "restrictedadmin mode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prop.Name, "restrictedadmin", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int ra)
                || ra is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.Invalid, $"Valor inválido para '{prop.Name}'.", RdpPropertyImpact.CriticalBlocking);
            }

            return ra == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Restricted Admin desabilitado.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Restricted Admin exigido no arquivo .rdp não é suportado pelo RdpClientHost atual; bloqueado para evitar envio de credenciais completas.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "redirectedauthentication", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int rcg)
                || rcg is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.Invalid, "Valor inválido para 'redirectedauthentication'.", RdpPropertyImpact.CriticalBlocking);
            }

            return rcg == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Remote Credential Guard desabilitado.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Remote Credential Guard exigido no arquivo .rdp não é suportado pelo RdpClientHost atual.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "enablerdsaadauth", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int aad)
                || aad is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.Invalid, "Valor inválido para 'enablerdsaadauth'.", RdpPropertyImpact.CriticalBlocking);
            }

            return aad == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Autenticação Entra ID desabilitada.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Autenticação Microsoft Entra ID (enablerdsaadauth=1) não é suportada pelo RdpClientHost atual.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        // RedirectClipboard: RdpClientHost sempre força RedirectClipboard = true
        if (string.Equals(prop.Name, "redirectclipboard", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int clip)
                || clip is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'redirectclipboard' (esperado 0 ou 1).",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return clip == 1
                ? new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SupportedImported,
                    "Compatível com RedirectClipboard = true do PRDC.",
                    RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "O arquivo original desabilita área de transferência (redirectclipboard=0), mas o RdpClientHost atual força RedirectClipboard = true.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        // Porta explícita via server port
        if (string.Equals(prop.Name, "server port", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int serverPort)
                || serverPort is < 1 or > 65535)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Porta inválida em 'server port'.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return serverPort == RdpFileParser.DefaultRdpPort
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Porta padrão 3389.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    $"Porta TCP {serverPort} em 'server port' incompatível: o RdpClientHost atual utiliza exclusivamente a porta 3389.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        // RD Gateway (RFC-014.1: suporte nativo ao modo explícito obrigatório 1; preservação dos modos 0 e 4)
        if (string.Equals(prop.Name, "gatewayusagemethod", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !uint.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint gwMethod)
                || gwMethod > 4)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'gatewayusagemethod' (esperado 0..4).",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return gwMethod switch
            {
                RdpGatewaySettings.UsageModeNoneDirect or RdpGatewaySettings.UsageModeNoneDetect =>
                    new RdpMappedPropertyInfo(
                        prop.Name,
                        RdpPropertyClassification.SupportedImported,
                        "Conexão direta sem uso de RD Gateway.",
                        RdpPropertyImpact.Compatible),
                RdpGatewaySettings.UsageModeDirect =>
                    new RdpMappedPropertyInfo(
                        prop.Name,
                        RdpPropertyClassification.SupportedImported,
                        "RD Gateway obrigatório (gatewayusagemethod=1) mapeado para TransportSettings.GatewayUsageMethod = 1 (sem fallback direto).",
                        RdpPropertyImpact.Compatible),
                _ => new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    $"Modo RD Gateway (gatewayusagemethod={gwMethod}) depende de detecção local ou perfil padrão GPO; apenas modo explícito obrigatório (1) ou direto (0/4) é suportado.",
                    RdpPropertyImpact.CriticalBlocking)
            };
        }

        if (string.Equals(prop.Name, "gatewayhostname", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(prop.RawValue))
            {
                if (gw.IsMandatoryExplicitRequested)
                {
                    return new RdpMappedPropertyInfo(
                        prop.Name,
                        RdpPropertyClassification.Invalid,
                        "RD Gateway obrigatório (gatewayusagemethod=1) exige 'gatewayhostname' preenchido.",
                        RdpPropertyImpact.CriticalBlocking);
                }

                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SupportedImported,
                    "Nenhum RD Gateway definido.",
                    RdpPropertyImpact.Compatible);
            }

            if (gw.IsExplicitlyDisabled)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Hostname de RD Gateway ignorado porque 'gatewayusagemethod' desativa o gateway.",
                    RdpPropertyImpact.Informational);
            }

            if (!gw.IsMandatoryExplicitRequested)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "RD Gateway definido em 'gatewayhostname' sem 'gatewayusagemethod=1' explícito não é importado para evitar ambiguidade de transporte.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            if (gw.NormalizedGatewayHost is null)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Hostname de RD Gateway ('gatewayhostname') possui formato inválido.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SupportedImported,
                $"RD Gateway mapeado para gatewaySettings/hostName ('{gw.NormalizedGatewayHost}').",
                RdpPropertyImpact.Compatible);
        }

        if (string.Equals(prop.Name, "gatewayprofileusagemethod", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !uint.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint profileMode)
                || profileMode is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'gatewayprofileusagemethod' (esperado 0 ou 1).",
                    gw.IsMandatoryExplicitRequested ? RdpPropertyImpact.CriticalBlocking : RdpPropertyImpact.Informational);
            }

            if (!gw.IsMandatoryExplicitRequested)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SupportedImported,
                    "Perfil de gateway inativo (conexão direta).",
                    RdpPropertyImpact.Compatible);
            }

            return profileMode == RdpGatewaySettings.ProfileModeExplicit
                ? new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SupportedImported,
                    "Perfil explícito de RD Gateway (GatewayProfileUsageMethod = 1).",
                    RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Perfil padrão de RD Gateway por GPO (gatewayprofileusagemethod=0) não é suportado com gateway obrigatório.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "gatewaycredentialssource", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !uint.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint credsSource))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'gatewaycredentialssource'.",
                    gw.IsMandatoryExplicitRequested ? RdpPropertyImpact.CriticalBlocking : RdpPropertyImpact.Informational);
            }

            if (!gw.IsMandatoryExplicitRequested)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Método de credencial de gateway ignorado porque o RD Gateway está desabilitado.",
                    RdpPropertyImpact.Informational);
            }

            if (credsSource == RdpGatewaySettings.CredsSourceCookie)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.SecurityBlocked,
                    "Autenticação de RD Gateway por cookie/token (gatewaycredentialssource=5) não é suportada.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            if (!RdpGatewaySettings.IsSupportedCredentialsSource(credsSource))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    $"Método de autenticação de RD Gateway (gatewaycredentialssource={credsSource}) sem equivalência suportada.",
                    RdpPropertyImpact.CriticalBlocking);
            }

            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SupportedImported,
                $"Autenticação de RD Gateway mapeada para GatewayCredsSource = {credsSource}.",
                RdpPropertyImpact.Compatible);
        }

        if (string.Equals(prop.Name, "promptcredentialonce", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !uint.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out uint promptOnce)
                || promptOnce is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Invalid,
                    "Valor inválido para 'promptcredentialonce' (esperado 0 ou 1).",
                    gw.IsMandatoryExplicitRequested ? RdpPropertyImpact.CriticalBlocking : RdpPropertyImpact.Informational);
            }

            if (!gw.IsMandatoryExplicitRequested)
            {
                return new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Compartilhamento de credenciais de gateway ignorado porque o RD Gateway está desabilitado.",
                    RdpPropertyImpact.Informational);
            }

            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.SupportedImported,
                promptOnce == 1
                    ? "Compartilhamento explícito de credenciais Gateway/Host habilitado (GatewayCredSharing = 1)."
                    : "Compartilhamento de credenciais Gateway/Host desabilitado (GatewayCredSharing = 0).",
                RdpPropertyImpact.Compatible);
        }

        if (string.Equals(prop.Name, "gatewaybrokeringtype", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int brokeringType))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.Invalid, "Valor inválido para 'gatewaybrokeringtype'.", RdpPropertyImpact.CriticalBlocking);
            }

            return brokeringType == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sem brokering avançado de gateway (gatewaybrokeringtype=0).", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    $"Brokering de RD Gateway (gatewaybrokeringtype={brokeringType}) não é suportado pelo RdpClientHost atual.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "kdcproxyname", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(prop.RawValue)
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "Sem KDC Proxy.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "KDC Proxy ('kdcproxyname') não é suportado pelo RdpClientHost atual.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        if (string.Equals(prop.Name, "rdgiskdcproxy", StringComparison.OrdinalIgnoreCase))
        {
            if (prop.Type != RdpPropertyType.Integer
                || !int.TryParse(prop.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int rdgKdc)
                || rdgKdc is not (0 or 1))
            {
                return new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.Invalid, "Valor inválido para 'rdgiskdcproxy'.", RdpPropertyImpact.CriticalBlocking);
            }

            return rdgKdc == 0
                ? new RdpMappedPropertyInfo(prop.Name, RdpPropertyClassification.SupportedImported, "RDG não utilizado como KDC Proxy.", RdpPropertyImpact.Compatible)
                : new RdpMappedPropertyInfo(
                    prop.Name,
                    RdpPropertyClassification.Unsupported,
                    "Uso do RD Gateway como KDC Proxy ('rdgiskdcproxy=1') não é suportado.",
                    RdpPropertyImpact.CriticalBlocking);
        }

        // Identificadores de conta (username / domain) -> informativos, nunca persistidos no XML atual
        if (AccountIdentifierProperties.Contains(prop.Name))
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.Unsupported,
                "Identificador de conta não persistido no RDG atual (reservado para RFC-012); será solicitado interativamente no logon RDP.",
                RdpPropertyImpact.Informational);
        }

        if (InformativeSessionProperties.Contains(prop.Name))
        {
            return new RdpMappedPropertyInfo(
                prop.Name,
                RdpPropertyClassification.Unsupported,
                "Configuração visual/local não persistida por servidor; o PRDC aplica seu perfil padrão de sessão.",
                RdpPropertyImpact.Informational);
        }

        return new RdpMappedPropertyInfo(
            prop.Name,
            RdpPropertyClassification.Unsupported,
            "Propriedade MSTSC informativa/desconhecida não suportada pelo PRDC.",
            RdpPropertyImpact.Informational);
    }

    private sealed record GatewayEvalContext(
        uint? UsageMethod,
        bool IsExplicitlyDisabled,
        bool IsMandatoryExplicitRequested,
        string? NormalizedGatewayHost,
        RdpGatewaySettings? ResolvedGateway);
}
