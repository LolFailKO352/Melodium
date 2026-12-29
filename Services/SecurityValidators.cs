using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Melodium.Services;

/// <summary>
/// Centralizované bezpečnostní validátory pro URL, síťové adresy, identifikátory, cesty a XML.
/// </summary>
public static class SecurityValidators
{
    private static readonly Regex VideoIdRegex = new(@"^[A-Za-z0-9_-]{1,32}$", RegexOptions.Compiled);
    private static readonly Regex LanguageCodeRegex = new(@"^[a-z]{2,3}(?:-[a-z0-9]{2,8})?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Ověří, že videoId obsahuje pouze bezpečné znaky YouTube ID (bez oddělovačů cest či "..").
    /// </summary>
    public static bool IsValidVideoId([NotNullWhen(true)] string? videoId)
    {
        return !string.IsNullOrWhiteSpace(videoId) && VideoIdRegex.IsMatch(videoId);
    }

    /// <summary>
    /// Ověří, že kód jazyka je bezpečný pro sestavení názvu souboru a dotazu.
    /// </summary>
    public static bool IsValidLanguageCode([NotNullWhen(true)] string? lang)
    {
        return !string.IsNullOrWhiteSpace(lang) && LanguageCodeRegex.IsMatch(lang);
    }

    /// <summary>
    /// Ověří, že cílová cesta po kanonikalizaci zůstává uvnitř povoleného adresáře.
    /// </summary>
    public static bool IsPathInsideDirectory(string candidatePath, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(baseDirectory))
            return false;

        try
        {
            string fullBase = Path.GetFullPath(baseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string fullCandidate = Path.GetFullPath(candidatePath);
            return fullCandidate.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Normalizuje a ověří URL obrázku/miniatury — povoluje výhradně HTTP/HTTPS mimo loopback a UNC/file://.
    /// </summary>
    public static bool TryNormalizeSafeHttpImageUrl([NotNullWhen(true)] string? rawUrl, [NotNullWhen(true)] out Uri? safeUri)
    {
        safeUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;

        string trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = "https:" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;

        if (uri.IsFile || uri.IsUnc || uri.IsLoopback)
            return false;

        if (IPAddress.TryParse(uri.Host, out var ip) && (IPAddress.IsLoopback(ip) || IsLinkLocalIpv4(ip)))
            return false;

        safeUri = uri;
        return true;
    }

    /// <summary>
    /// Ověří, že URL pro audio stream používá HTTPS/HTTP a necílí na lokální/metadata adresy.
    /// </summary>
    public static bool IsSafeExternalStreamUrl([NotNullWhen(true)] string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;

        if (uri.IsFile || uri.IsUnc || uri.IsLoopback) return false;
        if (IPAddress.TryParse(uri.Host, out var ip) && (IPAddress.IsLoopback(ip) || IsLinkLocalIpv4(ip)))
            return false;

        return true;
    }

    /// <summary>
    /// Ověří, že URL je důvěryhodná HTTPS doména YouTube/Google vhodná pro odeslání přihlašovacích cookies a SAPISIDHASH.
    /// </summary>
    public static bool IsTrustedYouTubeAuthUrl([NotNullWhen(true)] string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        string host = uri.Host;
        return host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("google.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ověří, že URL patří na oficiální HTTPS doménu GitHub (případně GitHub Releases CDN pro assety).
    /// </summary>
    public static bool IsTrustedGitHubUrl([NotNullWhen(true)] string? url, bool allowAssetDomains)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        string host = uri.Host;
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            string path = uri.AbsolutePath;
            return path.StartsWith("/LolFailKO352/Melodium/", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/LolFailKO352/Melodium", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/LolFailKO352/YoutubeMusicMAUI/", StringComparison.OrdinalIgnoreCase);
        }

        if (allowAssetDomains)
        {
            return host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("github-releases.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Vrací true, pokud je IP adresa privátní LAN IPv4 (RFC 1918: 10/8, 172.16/12, 192.168/16).
    /// Odmítá loopback (127/8), link-local/cloud metadata (169.254/16), multicast i veřejný internet.
    /// </summary>
    public static bool IsPrivateLanIpv4(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;

        byte[] b = address.GetAddressBytes();
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        return false;
    }

    public static bool IsLinkLocalIpv4(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;

        byte[] b = address.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    /// <summary>
    /// Ověří, že lokální LAN URL (SSDP/DLNA/DIAL) používá HTTP/HTTPS a směřuje na privátní LAN IPv4 adresu
    /// (případně přesně shodnou se zdrojovou IP odpovídajícího SSDP paketu).
    /// </summary>
    public static bool IsValidLanDeviceUrl([NotNullWhen(true)] string? url, IPAddress? expectedPeerIp = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IPAddress.TryParse(uri.Host, out var hostIp))
            return false;

        if (!IsPrivateLanIpv4(hostIp))
            return false;

        if (expectedPeerIp != null)
        {
            var peer = expectedPeerIp.IsIPv4MappedToIPv6 ? expectedPeerIp.MapToIPv4() : expectedPeerIp;
            if (!hostIp.Equals(peer))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Bezpečné nastavení XmlReaderu zakazující DTD a externí entity (XXE / Billion Laughs).
    /// </summary>
    public static XmlReaderSettings CreateSafeXmlReaderSettings(long maxCharacters = 262_144)
    {
        return new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharacters,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };
    }

    /// <summary>
    /// Přečte textový obsah HTTP odpovědi s pevným limitem velikosti (ochrana proti OOM ze sítě).
    /// </summary>
    public static async Task<string?> ReadResponseStringWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - total + 1)), ct);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}

