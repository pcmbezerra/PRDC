using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PRDC;

internal enum RdpPropertyType
{
    String,
    Integer,
    Binary,
    Unknown
}

internal sealed record RdpParsedProperty(
    string Name,
    string RawType,
    RdpPropertyType Type,
    string RawValue,
    int LineNumber,
    bool IsSensitive);

internal sealed record RdpMalformedLine(
    int LineNumber,
    string Reason);

internal sealed class RdpParsedFile
{
    public required string FilePath { get; init; }
    public required string FileNameWithoutExtension { get; init; }
    public required string DetectedEncodingName { get; init; }
    public required bool IsSuccess { get; init; }
    public string? ErrorMessage { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; } = 3389;
    public bool HasExplicitPort { get; init; }
    public bool HasPortConflictOrInvalidServerPort { get; init; }
    public string? PortValidationError { get; init; }
    public required IReadOnlyDictionary<string, RdpParsedProperty> Properties { get; init; }
    public required IReadOnlyList<string> DuplicateProperties { get; init; }
    public required IReadOnlyList<RdpMalformedLine> MalformedLines { get; init; }
}

/// <summary>
/// Parser isolado, determinístico e seguro para arquivos .rdp (MSTSC) sem dependências externas,
/// sem invocação do mstsc.exe e sem registro de valores sensíveis.
/// </summary>
internal static class RdpFileParser
{
    public const int DefaultRdpPort = 3389;
    public const int MaxFileSizeBytes = 1 * 1024 * 1024;
    public const int MaxLineCount = 20_000;

    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding StrictUtf8WithBom = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);

    public static RdpParsedFile ParseFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        string baseName = Path.GetFileNameWithoutExtension(fullPath);

        try
        {
            FileInfo info = new(fullPath);
            if (!info.Exists)
            {
                return CreateFailure(fullPath, baseName, "none", "Arquivo .rdp não encontrado.");
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return CreateFailure(fullPath, baseName, "none", "Links simbólicos e junctions não são permitidos.");
            }

            if (info.Length == 0)
            {
                return CreateFailure(fullPath, baseName, "none", "Arquivo .rdp vazio.");
            }

            if (info.Length > MaxFileSizeBytes)
            {
                return CreateFailure(fullPath, baseName, "none", $"Arquivo .rdp excede o limite de {MaxFileSizeBytes / 1024} KB.");
            }

            byte[] bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length == 0)
            {
                return CreateFailure(fullPath, baseName, "none", "Arquivo .rdp vazio.");
            }

            (string content, string encodingName) = DecodeBytes(bytes);
            return ParseContent(fullPath, baseName, encodingName, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return CreateFailure(fullPath, baseName, "none", $"Falha ao ler arquivo .rdp: {ex.Message}");
        }
    }

    public static RdpParsedFile ParseContent(
        string filePath,
        string? fileNameWithoutExtension,
        string encodingName,
        string content)
    {
        string baseName = string.IsNullOrWhiteSpace(fileNameWithoutExtension)
            ? Path.GetFileNameWithoutExtension(filePath)
            : fileNameWithoutExtension.Trim();

        if (string.IsNullOrWhiteSpace(content))
        {
            return CreateFailure(filePath, baseName, encodingName, "Arquivo .rdp vazio.");
        }

        Dictionary<string, RdpParsedProperty> properties = new(StringComparer.OrdinalIgnoreCase);
        List<string> duplicateProperties = [];
        HashSet<string> duplicateSet = new(StringComparer.OrdinalIgnoreCase);
        List<RdpMalformedLine> malformedLines = [];

        using StringReader reader = new(content);
        string? line;
        int lineNumber = 0;

        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (lineNumber > MaxLineCount)
            {
                return CreateFailure(
                    filePath,
                    baseName,
                    encodingName,
                    $"Arquivo .rdp excede o limite de {MaxLineCount} linhas.",
                    properties,
                    duplicateProperties,
                    malformedLines);
            }

            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            // Formato padrão: propriedade:tipo:valor (preservando ':' dentro de valor)
            int firstColon = trimmed.IndexOf(':');
            int secondColon = firstColon > 0 ? trimmed.IndexOf(':', firstColon + 1) : -1;
            if (firstColon <= 0 || secondColon <= firstColon + 1)
            {
                malformedLines.Add(new RdpMalformedLine(lineNumber, "Formato esperado 'propriedade:tipo:valor'."));
                continue;
            }

            string propName = trimmed[..firstColon].Trim();
            string rawType = trimmed[(firstColon + 1)..secondColon].Trim();
            string rawValue = trimmed[(secondColon + 1)..];

            if (propName.Length == 0)
            {
                malformedLines.Add(new RdpMalformedLine(lineNumber, "Nome de propriedade vazio."));
                continue;
            }

            RdpPropertyType propType = rawType.ToLowerInvariant() switch
            {
                "s" => RdpPropertyType.String,
                "i" => RdpPropertyType.Integer,
                "b" => RdpPropertyType.Binary,
                _ => RdpPropertyType.Unknown
            };

            if (propType == RdpPropertyType.Unknown)
            {
                malformedLines.Add(new RdpMalformedLine(lineNumber, $"Tipo de propriedade não reconhecido na linha {lineNumber}."));
                continue;
            }

            bool isSensitive = propType == RdpPropertyType.Binary || IsSensitivePropertyName(propName);
            string safeValue = isSensitive ? string.Empty : rawValue;

            if (properties.ContainsKey(propName) && duplicateSet.Add(propName))
            {
                duplicateProperties.Add(propName);
            }

            // Regra determinística: última ocorrência válida prevalece.
            properties[propName] = new RdpParsedProperty(
                propName,
                rawType,
                propType,
                safeValue,
                lineNumber,
                isSensitive);
        }

        if (!properties.TryGetValue("full address", out RdpParsedProperty? fullAddressProp)
            || fullAddressProp.Type != RdpPropertyType.String
            || string.IsNullOrWhiteSpace(fullAddressProp.RawValue))
        {
            return CreateFailure(
                filePath,
                baseName,
                encodingName,
                "Propriedade obrigatória 'full address:s:' ausente ou vazia.",
                properties,
                duplicateProperties,
                malformedLines);
        }

        if (!TryParseAddressAndPort(fullAddressProp.RawValue, out string host, out int port, out bool hasExplicitPort, out string? addressError))
        {
            return CreateFailure(
                filePath,
                baseName,
                encodingName,
                addressError ?? "Endereço 'full address' inválido.",
                properties,
                duplicateProperties,
                malformedLines);
        }

        bool hasPortConflictOrInvalidServerPort = false;
        string? portValidationError = null;

        if (properties.TryGetValue("server port", out RdpParsedProperty? serverPortProp))
        {
            if (serverPortProp.Type != RdpPropertyType.Integer
                || !int.TryParse(serverPortProp.RawValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int explicitServerPort)
                || explicitServerPort is < 1 or > 65535)
            {
                hasPortConflictOrInvalidServerPort = true;
                portValidationError = "Propriedade 'server port' possui valor inválido.";
                malformedLines.Add(new RdpMalformedLine(serverPortProp.LineNumber, portValidationError));
            }
            else if (hasExplicitPort && explicitServerPort != port)
            {
                hasPortConflictOrInvalidServerPort = true;
                portValidationError = $"Conflito de porta entre 'full address' ({port}) e 'server port' ({explicitServerPort}).";
            }
            else if (!hasExplicitPort)
            {
                port = explicitServerPort;
                hasExplicitPort = true;
            }
        }

        return new RdpParsedFile
        {
            FilePath = filePath,
            FileNameWithoutExtension = baseName,
            DetectedEncodingName = encodingName,
            IsSuccess = true,
            Host = host,
            Port = port,
            HasExplicitPort = hasExplicitPort,
            HasPortConflictOrInvalidServerPort = hasPortConflictOrInvalidServerPort,
            PortValidationError = portValidationError,
            Properties = properties,
            DuplicateProperties = duplicateProperties,
            MalformedLines = malformedLines
        };
    }

    public static bool TryParseAddressAndPort(
        string rawAddress,
        out string host,
        out int port,
        out bool hasExplicitPort,
        out string? error)
    {
        host = string.Empty;
        port = DefaultRdpPort;
        hasExplicitPort = false;
        error = null;

        string candidate = rawAddress.Trim();
        if (candidate.Length == 0 || ContainsControlChars(candidate))
        {
            error = "Endereço remoto vazio ou com caracteres inválidos.";
            return false;
        }

        // 1. IPv6 com colchetes: [2001:db8::1] ou [2001:db8::1]:3390
        if (candidate.StartsWith('['))
        {
            int closingBracket = candidate.IndexOf(']');
            if (closingBracket <= 1)
            {
                error = "Endereço IPv6 com colchetes malformado.";
                return false;
            }

            string ipv6Body = candidate[1..closingBracket];
            if (!IPAddress.TryParse(ipv6Body, out IPAddress? parsedIpv6) || parsedIpv6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                error = "Endereço IPv6 inválido.";
                return false;
            }

            string remainder = candidate[(closingBracket + 1)..].Trim();
            if (remainder.Length == 0)
            {
                host = ipv6Body;
                return true;
            }

            if (!remainder.StartsWith(':') || !TryParsePort(remainder[1..], out int bracketPort))
            {
                error = "Porta inválida no endereço IPv6.";
                return false;
            }

            host = ipv6Body;
            port = bracketPort;
            hasExplicitPort = true;
            return true;
        }

        // 2. IPv6 literal sem colchetes (sem porta embutida)
        if (candidate.Contains(':')
            && IPAddress.TryParse(candidate, out IPAddress? plainIpv6)
            && plainIpv6.AddressFamily == AddressFamily.InterNetworkV6)
        {
            host = candidate;
            return true;
        }

        // 3. Hostname ou IPv4 com porta explícita (ex.: srv01:3390 ou 192.0.2.10:3390)
        int firstColon = candidate.IndexOf(':');
        int lastColon = candidate.LastIndexOf(':');
        if (firstColon > 0 && firstColon == lastColon)
        {
            string hostPart = candidate[..lastColon].Trim();
            string portPart = candidate[(lastColon + 1)..].Trim();
            if (hostPart.Length == 0 || !TryParsePort(portPart, out int parsedPort))
            {
                error = "Host ou porta inválidos em 'full address'.";
                return false;
            }

            if (!IsValidHostOrIp(hostPart))
            {
                error = "Hostname ou IPv4 inválido em 'full address'.";
                return false;
            }

            host = hostPart;
            port = parsedPort;
            hasExplicitPort = true;
            return true;
        }

        if (firstColon >= 0)
        {
            error = "Endereço com múltiplos ':' inválido (use colchetes para IPv6 com porta).";
            return false;
        }

        if (!IsValidHostOrIp(candidate))
        {
            error = "Hostname inválido em 'full address'.";
            return false;
        }

        host = candidate;
        return true;
    }

    public static bool IsSensitivePropertyName(string propertyName)
    {
        return propertyName.Contains("password", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("token", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("cookie", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("ticket", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("passcode", StringComparison.OrdinalIgnoreCase)
            || propertyName.Contains("otp", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("pcb", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("pin", StringComparison.OrdinalIgnoreCase)
            || propertyName.EndsWith(" pin", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeHostForComparison(string rawHost)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return string.Empty;
        }

        string trimmed = rawHost.Trim();
        if (trimmed.Length > 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        if (trimmed.Contains(':')
            && IPAddress.TryParse(trimmed, out IPAddress? ipv6)
            && ipv6.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ipv6.ToString().ToUpperInvariant();
        }

        if (IsCanonicalDottedIpv4(trimmed))
        {
            return trimmed;
        }

        return trimmed.ToUpperInvariant();
    }

    private static (string Content, string EncodingName) DecodeBytes(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (StrictUtf8WithBom.GetString(bytes, 3, bytes.Length - 3), "UTF-8-BOM");
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (StrictUtf16Le.GetString(bytes, 2, bytes.Length - 2), "UTF-16-LE-BOM");
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (StrictUtf16Be.GetString(bytes, 2, bytes.Length - 2), "UTF-16-BE-BOM");
        }

        // Heurística segura para UTF-16 sem BOM
        if (bytes.Length >= 4 && bytes.Length % 2 == 0)
        {
            int evenNulls = 0;
            int oddNulls = 0;
            int pairs = Math.Min(bytes.Length / 2, 128);
            for (int i = 0; i < pairs * 2; i += 2)
            {
                if (bytes[i] == 0) evenNulls++;
                if (bytes[i + 1] == 0) oddNulls++;
            }

            if (oddNulls > pairs / 2 && evenNulls == 0)
            {
                return (StrictUtf16Le.GetString(bytes), "UTF-16-LE");
            }

            if (evenNulls > pairs / 2 && oddNulls == 0)
            {
                return (StrictUtf16Be.GetString(bytes), "UTF-16-BE");
            }
        }

        try
        {
            return (StrictUtf8NoBom.GetString(bytes), "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1.GetString(bytes), "Legacy-Latin1");
        }
    }

    private static bool TryParsePort(string text, out int port)
    {
        return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
    }

    private static bool IsValidHostOrIp(string host)
    {
        if (host.Length == 0 || host.Length > 255 || host.IndexOfAny([' ', '\t', '/', '\\', '@', '?', '#', '[', ']']) >= 0)
        {
            return false;
        }

        if (host.Contains(':'))
        {
            return IPAddress.TryParse(host, out IPAddress? ipv6)
                && ipv6.AddressFamily == AddressFamily.InterNetworkV6;
        }

        if (IsCanonicalDottedIpv4(host))
        {
            return true;
        }

        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            return false;
        }

        // Rejeita strings puramente numéricas/pontos (ex.: "12345" ou "10.1") que seriam ambíguas com IPv4 incompleto/decimal.
        bool hasAsciiLetterOrHyphen = false;
        foreach (char c in host)
        {
            if (char.IsLetter(c) || c == '-')
            {
                hasAsciiLetterOrHyphen = true;
                break;
            }
        }

        return hasAsciiLetterOrHyphen;
    }

    private static bool IsCanonicalDottedIpv4(string candidate)
    {
        string[] parts = candidate.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        foreach (string part in parts)
        {
            if (part.Length is 0 or > 3
                || !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int octet)
                || octet is < 0 or > 255
                || (part.Length > 1 && part[0] == '0'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static RdpParsedFile CreateFailure(
        string filePath,
        string baseName,
        string encodingName,
        string error,
        Dictionary<string, RdpParsedProperty>? properties = null,
        List<string>? duplicates = null,
        List<RdpMalformedLine>? malformed = null)
    {
        return new RdpParsedFile
        {
            FilePath = filePath,
            FileNameWithoutExtension = baseName,
            DetectedEncodingName = encodingName,
            IsSuccess = false,
            ErrorMessage = error,
            Properties = properties ?? new Dictionary<string, RdpParsedProperty>(StringComparer.OrdinalIgnoreCase),
            DuplicateProperties = duplicates ?? [],
            MalformedLines = malformed ?? []
        };
    }
}
