using System;
using System.Text;
using System.Xml.Linq;

namespace PRDC;

/// <summary>
/// Configurações não secretas de roteamento RD Connection Broker (loadbalanceinfo)
/// e redirecionamento de servidor (use redirection server name), persistidas em
/// &lt;connectionSettings&gt; do formato RDG (RDCMan v3) e aplicadas antes de Connect().
/// </summary>
internal sealed record RdpConnectionRoutingSettings
{
    public const int MaxLoadBalanceInfoLength = 4096;

    public static RdpConnectionRoutingSettings None { get; } = new()
    {
        LoadBalanceInfo = string.Empty,
        UseRedirectionServerName = false
    };

    public string LoadBalanceInfo { get; init; } = string.Empty;
    public bool UseRedirectionServerName { get; init; }
    public bool HasUnsupportedConfiguration { get; init; }
    public string? UnsupportedReason { get; init; }

    public bool HasRouting => !string.IsNullOrEmpty(LoadBalanceInfo) || UseRedirectionServerName;

    public static RdpConnectionRoutingSettings Create(
        string? loadBalanceInfo,
        bool useRedirectionServerName)
    {
        string normalized = string.Empty;
        if (!string.IsNullOrEmpty(loadBalanceInfo))
        {
            if (!TryValidateLoadBalanceInfo(loadBalanceInfo, out normalized, out string? error))
            {
                throw new ArgumentException(error ?? "Valor inválido para 'loadbalanceinfo'.", nameof(loadBalanceInfo));
            }
        }

        if (normalized.Length == 0 && !useRedirectionServerName)
        {
            return None;
        }

        return new RdpConnectionRoutingSettings
        {
            LoadBalanceInfo = normalized,
            UseRedirectionServerName = useRedirectionServerName
        };
    }

    /// <summary>
    /// Valida o valor opaco de loadbalanceinfo sem alterar ou normalizar arbitrariamente
    /// o conteúdo semântico do token de roteamento (removendo apenas eventual CR/LF final
    /// redundante para armazenamento em texto único no XML RDG).
    /// </summary>
    public static bool TryValidateLoadBalanceInfo(
        string? rawValue,
        out string opaqueStoredValue,
        out string? error)
    {
        opaqueStoredValue = string.Empty;
        error = null;

        if (string.IsNullOrEmpty(rawValue))
        {
            return true;
        }

        // Remove apenas terminadores CR/LF no final, preservando integralmente espaços/caracteres internos.
        string value = rawValue.TrimEnd('\r', '\n');
        if (value.Length == 0)
        {
            return true;
        }

        if (value.Length > MaxLoadBalanceInfoLength)
        {
            error = $"Propriedade 'loadbalanceinfo' excede o limite de {MaxLoadBalanceInfoLength} caracteres.";
            return false;
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                error = "Propriedade 'loadbalanceinfo' contém caracteres de controle inválidos.";
                return false;
            }
        }

        opaqueStoredValue = value;
        return true;
    }

    /// <summary>
    /// Formata o valor opaco de loadbalanceinfo garantindo apenas o terminador CR+LF exigido
    /// pelo protocolo MS-RDPBCGR, sem adicionar espaços nem alterar o identificador da coleção.
    /// </summary>
    public static string FormatLoadBalanceInfoForCom(string opaqueValue)
    {
        if (string.IsNullOrEmpty(opaqueValue))
        {
            return string.Empty;
        }

        return opaqueValue.TrimEnd('\r', '\n') + "\r\n";
    }

    /// <summary>
    /// Retorna os bytes UTF-8 exatos (preservando comprimento par ou ímpar sem padding)
    /// para alocação via SysAllocStringByteLen e transmissão direta ao ActiveX mstscax.dll.
    /// </summary>
    public static byte[] FormatLoadBalanceInfoBytesForCom(string opaqueValue)
    {
        if (string.IsNullOrEmpty(opaqueValue))
        {
            return [];
        }

        return Encoding.UTF8.GetBytes(FormatLoadBalanceInfoForCom(opaqueValue));
    }

    /// <summary>
    /// Resolve a configuração efetiva de roteamento RD Connection Broker / Redirection Server Name
    /// para um elemento RDG (server, group ou file), respeitando inherit="FromParent" vs inherit="None".
    /// </summary>
    public static RdpConnectionRoutingSettings ResolveEffective(XElement? element)
    {
        XElement? current = element;
        while (current is not null)
        {
            if (current.Name.LocalName is "server" or "group" or "file")
            {
                XElement? connNode = RdgNode.FindChild(current, "connectionSettings");
                if (connNode is not null)
                {
                    string? inheritAttr = connNode.Attribute("inherit")?.Value?.Trim();
                    bool hasRoutingChild = RdgNode.FindChild(connNode, "loadBalanceInfo") is not null
                        || RdgNode.FindChild(connNode, "useRedirectionServerName") is not null;

                    bool inheritsFromParent = string.Equals(inheritAttr, "FromParent", StringComparison.OrdinalIgnoreCase)
                        || (string.IsNullOrEmpty(inheritAttr) && !hasRoutingChild);

                    if (!inheritsFromParent && hasRoutingChild)
                    {
                        return ParseRdgConnectionSettingsElement(connNode);
                    }
                }
            }

            current = current.Parent;
        }

        return None;
    }

    /// <summary>
    /// Cria o elemento XML &lt;connectionSettings inherit="None"&gt; compatível com RDCMan schemaVersion 3,
    /// gravando exclusivamente propriedades de roteamento não secretas.
    /// </summary>
    public static XElement CreateRdgElement(RdpConnectionRoutingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.HasUnsupportedConfiguration)
        {
            throw new InvalidOperationException(
                settings.UnsupportedReason ?? "Configuração de roteamento RDP inválida para persistência RDG.");
        }

        XElement element = new("connectionSettings", new XAttribute("inherit", "None"));
        if (!string.IsNullOrEmpty(settings.LoadBalanceInfo))
        {
            if (!TryValidateLoadBalanceInfo(settings.LoadBalanceInfo, out string opaque, out string? error))
            {
                throw new InvalidOperationException(error ?? "Valor inválido para 'loadBalanceInfo'.");
            }

            element.Add(new XElement("loadBalanceInfo", opaque));
        }
        else
        {
            element.Add(new XElement("loadBalanceInfo", string.Empty));
        }

        element.Add(new XElement("useRedirectionServerName", settings.UseRedirectionServerName ? "True" : "False"));
        return element;
    }

    private static RdpConnectionRoutingSettings ParseRdgConnectionSettingsElement(XElement connNode)
    {
        string? rawLbi = RdgNode.FindChild(connNode, "loadBalanceInfo")?.Value;
        string opaqueLbi = string.Empty;
        if (!string.IsNullOrEmpty(rawLbi) && !TryValidateLoadBalanceInfo(rawLbi, out opaqueLbi, out string? lbiError))
        {
            return new RdpConnectionRoutingSettings
            {
                HasUnsupportedConfiguration = true,
                UnsupportedReason = lbiError ?? "Valor inválido de 'loadBalanceInfo' no arquivo RDG."
            };
        }

        bool useRedir = false;
        string? redirText = RdgNode.FindChild(connNode, "useRedirectionServerName")?.Value?.Trim();
        if (!string.IsNullOrEmpty(redirText))
        {
            if (!bool.TryParse(redirText, out useRedir))
            {
                return new RdpConnectionRoutingSettings
                {
                    LoadBalanceInfo = opaqueLbi,
                    HasUnsupportedConfiguration = true,
                    UnsupportedReason = "Valor inválido de 'useRedirectionServerName' no arquivo RDG."
                };
            }
        }

        if (opaqueLbi.Length == 0 && !useRedir)
        {
            return None;
        }

        return new RdpConnectionRoutingSettings
        {
            LoadBalanceInfo = opaqueLbi,
            UseRedirectionServerName = useRedir
        };
    }
}
