using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Melodium.Models;

namespace Melodium.Services;

/// <summary>
/// Čistá .NET 10 implementace odesílání zvuku a ovládání vzdálených přehrávačů:
///  1. Google CastV2 (mDNS _googlecast._tcp.local + TLS 8009): YouTube MDX (TV/Chromecast) + Default Media Receiver (Nest/Home).
///  2. DLNA / UPnP MediaRenderer (SSDP AVTransport:1 + RenderingControl:1): Xbox One / Xbox Series X|S (Media Player, AirReceiver, Kodi, DLNA přehrávače na pozadí), Smart TV, AV receivery.
///  3. DIAL + YouTube Lounge (SSDP dial:1): automatické objevení Xboxu / PlayStationu / Smart TV s aplikací YouTube.
///  4. YouTube Lounge přes 12místný TV kód: přímé spárování s Xboxem (YouTube → Nastavení → Propojit pomocí kódu TV) i bez lokálního SSDP, s uložením spárovaného zařízení.
/// </summary>
public sealed class GoogleCastService : IDisposable
{
    private const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    private const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string NsMedia = "urn:x-cast:com.google.cast.media";
    private const string NsYouTubeMdx = "urn:x-cast:com.google.youtube.mdx";

    private const string AppIdDefaultMediaReceiver = "CC1AD845";
    private const string AppIdYouTubeMusic = "2DB7CC49";
    private const string AppIdYouTube = "233637DE";

    private const string SenderId = "sender-melodium";
    private const string ReceiverId = "receiver-0";

    private const string SavedLoungeTargetsKey = "SavedLoungeTargetsV1";
    private const string ChromeUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/135.0.0.0 Safari/537.36";

    private readonly LocalCastMediaServer _mediaServer;
    private readonly CookieContainer _loungeCookies = new();
    private readonly HttpClient _loungeHttp;
    private readonly HttpClient _loungeStreamHttp;
    private readonly HttpClient _lanHttp;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _loungePostLock = new(1, 1);

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private CancellationTokenSource? _connCts;
    private int _requestId;
    private bool _disposed;

    // Aktivní relace (CastV2 / DLNA / DIAL / Lounge)
    private CastDeviceModel? _connectedDevice;
    private string? _activeTransportId;
    private string? _activeSessionId;
    private string? _activeAppId;
    private string? _activeAppName;
    private long _mediaSessionId;
    private bool _usingYouTubeMdx;

    // Aktivní DLNA / UPnP relace (Xbox / DLNA reproduktory)
    private string? _dlnaAvTransportUrl;
    private string? _dlnaRenderingControlUrl;
    private bool _dlnaHadPlayingState;

    // Aktivní MDX / Lounge sender relace (Chromecast TV / Xbox YouTube / DIAL / TV kód)
    private string? _mdxScreenId;
    private string? _mdxLoungeToken;
    private string? _mdxSid;
    private string? _mdxGSessionId;
    private string _mdxTheme = "cl";
    private long _mdxLastAid;
    private int _mdxRid = 1;
    private int _mdxOfs = 0;
    private readonly string _loungeSenderDeviceId;

    // Čekající odpovědi CastV2
    private TaskCompletionSource<string?>? _pendingAppLaunchTcs;
    private TaskCompletionSource<string?>? _pendingMdxScreenIdTcs;

    // Poslední známý stav přehrávání na vzdáleném zařízení
    private readonly CastPlaybackState _state = new();
    private DateTime _lastStatusReceivedUtc = DateTime.UtcNow;

    public bool IsConnected => _connectedDevice != null &&
        (_ssl != null || !string.IsNullOrEmpty(_dlnaAvTransportUrl) || (_usingYouTubeMdx && !string.IsNullOrEmpty(_mdxSid)));

    public CastDeviceModel? ConnectedDevice => _connectedDevice;
    public bool IsUsingYouTubeMdx => _usingYouTubeMdx;
    public bool IsUsingDlna => !string.IsNullOrEmpty(_dlnaAvTransportUrl);
    public CastPlaybackState CurrentState => _state;

    public event Action<CastPlaybackState>? PlaybackStateUpdated;
    public event Action? RemoteMediaFinished;
    public event Action<string>? Disconnected;

    public GoogleCastService(LocalCastMediaServer mediaServer)
    {
        _mediaServer = mediaServer;

        _loungeSenderDeviceId = Preferences.Default.Get<string?>("LoungeSenderDeviceId", null) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_loungeSenderDeviceId))
        {
            _loungeSenderDeviceId = Guid.NewGuid().ToString();
            Preferences.Default.Set("LoungeSenderDeviceId", _loungeSenderDeviceId);
        }

        var postHandler = new SocketsHttpHandler
        {
            CookieContainer = _loungeCookies,
            UseCookies = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _loungeHttp = new HttpClient(postHandler) { Timeout = TimeSpan.FromSeconds(15) };
        _loungeHttp.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
        _loungeHttp.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.youtube.com");

        var streamHandler = new SocketsHttpHandler
        {
            CookieContainer = _loungeCookies,
            UseCookies = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15)
        };
        _loungeStreamHttp = new HttpClient(streamHandler) { Timeout = Timeout.InfiniteTimeSpan };
        _loungeStreamHttp.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
        _loungeStreamHttp.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.youtube.com");

        var lanHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _lanHttp = new HttpClient(lanHandler) { Timeout = TimeSpan.FromSeconds(5) };
        _lanHttp.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Windows/11 UPnP/1.1 Melodium/2.0");
    }

    #region Uložená TV / Xbox zařízení (spárovaná přes TV kód)

    public List<CastDeviceModel> GetSavedLoungeDevices()
    {
        var result = new List<CastDeviceModel>();
        try
        {
            string? json = SecureStorage.Default.GetAsync(SavedLoungeTargetsKey).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(json)) return result;
            var saved = JsonSerializer.Deserialize<List<SavedLoungeTarget>>(json);
            if (saved == null) return result;

            foreach (var item in saved)
            {
                if (string.IsNullOrWhiteSpace(item.ScreenId)) continue;
                result.Add(new CastDeviceModel
                {
                    Id = $"lounge-{item.ScreenId}",
                    FriendlyName = string.IsNullOrWhiteSpace(item.FriendlyName) ? "Xbox / TV" : item.FriendlyName,
                    ModelName = "Uložený přijímač",
                    Protocol = CastProtocolType.YouTubeLoungeTvCode,
                    LoungeScreenId = item.ScreenId,
                    LoungeToken = item.LoungeToken,
                    HasVideoOut = true,
                    HasAudioOut = true,
                    IsSaved = true,
                    IsManual = true
                });
            }
        }
        catch { }
        return result;
    }

    private void SaveLoungeTarget(string screenId, string friendlyName, string? loungeToken)
    {
        try
        {
            var list = new List<SavedLoungeTarget>();
            string? existing = SecureStorage.Default.GetAsync(SavedLoungeTargetsKey).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(existing))
            {
                list = JsonSerializer.Deserialize<List<SavedLoungeTarget>>(existing) ?? new();
            }

            list.RemoveAll(x => string.Equals(x.ScreenId, screenId, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new SavedLoungeTarget
            {
                ScreenId = screenId,
                FriendlyName = friendlyName,
                LoungeToken = loungeToken
            });

            if (list.Count > 10) list = list.Take(10).ToList();
            SecureStorage.Default.SetAsync(SavedLoungeTargetsKey, JsonSerializer.Serialize(list)).GetAwaiter().GetResult();
        }
        catch { }
    }

    public void RemoveSavedLoungeTarget(string screenId)
    {
        try
        {
            string? existing = SecureStorage.Default.GetAsync(SavedLoungeTargetsKey).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(existing)) return;
            var list = JsonSerializer.Deserialize<List<SavedLoungeTarget>>(existing) ?? new();
            list.RemoveAll(x => string.Equals(x.ScreenId, screenId, StringComparison.OrdinalIgnoreCase));
            SecureStorage.Default.SetAsync(SavedLoungeTargetsKey, JsonSerializer.Serialize(list)).GetAwaiter().GetResult();
        }
        catch { }
    }

    /// <summary>
    /// Spáruje Melodium s Xboxem nebo jakoukoliv Smart TV / PlayStationem pomocí 12místného TV kódu
    /// (YouTube na Xboxu → Nastavení → Propojit pomocí kódu TV) a ihned jej připojí.
    /// </summary>
    public async Task<(bool Success, CastDeviceModel? Device, string Message)> PairWithTvCodeAsync(string rawCode, CancellationToken ct = default)
    {
        string digits = new string((rawCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 9)
        {
            return (false, null, "Zadej 12místný TV kód z aplikace YouTube na Xboxu / TV.");
        }

        try
        {
            using var resp = await _loungeHttp.GetAsync(
                $"https://www.youtube.com/api/lounge/pairing/get_screen?pairing_code={Uri.EscapeDataString(digits)}", ct);

            if (!resp.IsSuccessStatusCode)
            {
                Log($"[Xbox/TV Code] get_screen HTTP {(int)resp.StatusCode}");
                return (false, null, "Kód TV nebyl rozpoznán nebo vypršel. Otevři na Xboxu YouTube → Nastavení → Propojit pomocí kódu TV.");
            }

            string body = await resp.Content.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(body);
            var screen = json?["screen"];
            string? screenId = screen?["screenId"]?.ToString();
            string? loungeToken = screen?["loungeToken"]?.ToString();
            string name = screen?["name"]?.ToString() ?? "Xbox / YouTube TV";

            if (string.IsNullOrWhiteSpace(screenId))
            {
                return (false, null, "Server YouTube nevrátil platné screenId pro tento TV kód.");
            }

            SaveLoungeTarget(screenId, name, loungeToken);

            var device = new CastDeviceModel
            {
                Id = $"lounge-{screenId}",
                FriendlyName = name,
                ModelName = "YouTube TV / Xbox",
                Protocol = CastProtocolType.YouTubeLoungeTvCode,
                LoungeScreenId = screenId,
                LoungeToken = loungeToken,
                HasVideoOut = true,
                HasAudioOut = true,
                IsSaved = true,
                IsManual = true
            };

            bool connected = await ConnectAsync(device, CastTransportMode.YouTubeMdx, ct);
            if (!connected)
            {
                return (false, device, $"Zařízení {name} bylo nalezeno, ale nepodařilo se otevřít Lounge relaci (zkontroluj, že je aplikace YouTube na Xboxu spuštěná).");
            }

            return (true, device, $"Připojeno k {name} přes YouTube Lounge.");
        }
        catch (Exception ex)
        {
            Log($"[Xbox/TV Code] Chyba párování: {ex.Message}");
            return (false, null, $"Chyba párování přes TV kód: {ex.Message}");
        }
    }

    #endregion

    #region Unified Discovery: mDNS (Google Cast) + SSDP (Xbox DLNA / UPnP & DIAL YouTube)

    public async Task<List<CastDeviceModel>> DiscoverDevicesAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var scanTime = timeout ?? TimeSpan.FromSeconds(3.2);
        var discovered = new ConcurrentDictionary<string, CastDeviceModel>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var localIps = GetActiveLanIpv4Addresses();
            if (localIps.Count == 0) localIps.Add(IPAddress.Any);

            byte[] mdnsQuery = BuildMdnsPtrQuery("_googlecast._tcp.local");
            var mdnsEp = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);

            var tasks = new List<Task>();
            foreach (var localIp in localIps)
            {
                tasks.Add(ScanMdnsInterfaceAsync(localIp, mdnsEp, mdnsQuery, scanTime, discovered, ct));
                tasks.Add(ScanSsdpInterfaceAsync(localIp, scanTime, discovered, ct));
            }
            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            Log($"[Discovery] Chyba skenování: {ex.Message}");
        }

        // Doplnit dříve spárovaná Xbox/TV zařízení přes TV kód
        foreach (var saved in GetSavedLoungeDevices())
        {
            discovered.TryAdd(saved.Id, saved);
        }

        var list = discovered.Values
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsXboxOrConsole)
            .ThenBy(d => d.Protocol)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Log($"[Discovery] Nalezeno celkem {list.Count} zařízení (Cast + DLNA/Xbox + DIAL + uložené).");
        return list;
    }

    private async Task ScanSsdpInterfaceAsync(
        IPAddress localIp,
        TimeSpan scanTime,
        ConcurrentDictionary<string, CastDeviceModel> discovered,
        CancellationToken ct)
    {
        var locations = new ConcurrentDictionary<string, (string St, IPAddress ResponderIp)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(localIp, 0));

            var ssdpEp = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
            string[] searchTargets =
            {
                "urn:schemas-upnp-org:device:MediaRenderer:1",
                "urn:schemas-upnp-org:service:AVTransport:1",
                "urn:dial-multiscreen-org:service:dial:1"
            };

            async Task SendSearchesAsync()
            {
                foreach (var st in searchTargets)
                {
                    string req =
                        "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 2\r\n" +
                        $"ST: {st}\r\n\r\n";
                    var bytes = Encoding.ASCII.GetBytes(req);
                    await udp.SendAsync(bytes, bytes.Length, ssdpEp);
                }
            }

            await SendSearchesAsync();

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(700, ct);
                    await SendSearchesAsync();
                }
                catch { }
            }, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(scanTime);

            while (!timeoutCts.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try
                {
                    res = await udp.ReceiveAsync(timeoutCts.Token);
                }
                catch { break; }

                var responderIp = res.RemoteEndPoint.Address;
                if (!SecurityValidators.IsPrivateLanIpv4(responderIp))
                    continue;

                string text = Encoding.ASCII.GetString(res.Buffer);
                string? location = null;
                string st = string.Empty;
                foreach (var line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                        location = line.Substring("LOCATION:".Length).Trim();
                    else if (line.StartsWith("ST:", StringComparison.OrdinalIgnoreCase))
                        st = line.Substring("ST:".Length).Trim();
                }

                // Ochrana proti SSRF: LOCATION musí mířit výhradně na privátní LAN IP stejného zařízení, které odpovědělo
                if (!string.IsNullOrWhiteSpace(location) &&
                    SecurityValidators.IsValidLanDeviceUrl(location, responderIp))
                {
                    locations.TryAdd(location, (st, responderIp));
                }
            }
        }
        catch { }

        string ownDialUuid = Preferences.Default.Get<string?>("LoungeDialUuid", null) ?? string.Empty;
        var inspectTasks = locations.Select(kv => InspectSsdpLocationAsync(kv.Key, kv.Value.St, kv.Value.ResponderIp, ownDialUuid, discovered, ct)).ToList();
        await Task.WhenAll(inspectTasks);
    }

    private async Task InspectSsdpLocationAsync(
        string locationUrl,
        string st,
        IPAddress responderIp,
        string ownDialUuid,
        ConcurrentDictionary<string, CastDeviceModel> discovered,
        CancellationToken ct)
    {
        try
        {
            if (!SecurityValidators.IsValidLanDeviceUrl(locationUrl, responderIp))
                return;

            using var resp = await _lanHttp.GetAsync(locationUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return;

            string? dialAppUrl = null;
            if (resp.Headers.TryGetValues("Application-URL", out var appUrls))
            {
                var candidateDial = appUrls.FirstOrDefault()?.Trim();
                if (SecurityValidators.IsValidLanDeviceUrl(candidateDial, responderIp))
                {
                    dialAppUrl = candidateDial;
                }
            }

            string? xmlText = await SecurityValidators.ReadResponseStringWithLimitAsync(resp.Content, 262_144, ct);
            if (string.IsNullOrWhiteSpace(xmlText)) return;

            XDocument doc;
            using (var reader = XmlReader.Create(new StringReader(xmlText), SecurityValidators.CreateSafeXmlReaderSettings()))
            {
                doc = XDocument.Load(reader);
            }
            var deviceEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("device", StringComparison.OrdinalIgnoreCase));
            if (deviceEl == null) return;

            string udn = deviceEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("UDN", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(ownDialUuid) && udn.Contains(ownDialUuid, StringComparison.OrdinalIgnoreCase))
            {
                // Ignorovat vlastní lokální DIAL přijímač Melodia
                return;
            }

            string friendlyName = deviceEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("friendlyName", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? "Síťové zařízení";
            string modelName = deviceEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("modelName", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;
            string manufacturer = deviceEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("manufacturer", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;

            var baseUri = new Uri(locationUrl);
            string? urlBaseVal = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("URLBase", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(urlBaseVal) &&
                SecurityValidators.IsValidLanDeviceUrl(urlBaseVal, responderIp) &&
                Uri.TryCreate(urlBaseVal, UriKind.Absolute, out var parsedBase))
            {
                baseUri = parsedBase;
            }

            string ip = baseUri.Host;
            int port = baseUri.Port;

            // 1. Zkontrolovat DLNA / UPnP AVTransport:1 & RenderingControl:1 (Xbox Media Player / AirReceiver / Kodi / DLNA)
            string? avTransportCtrl = null;
            string? renderingCtrl = null;
            foreach (var svc in doc.Descendants().Where(e => e.Name.LocalName.Equals("service", StringComparison.OrdinalIgnoreCase)))
            {
                string svcType = svc.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("serviceType", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? "";
                string ctrlUrl = svc.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("controlURL", StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(ctrlUrl)) continue;

                string resolved = new Uri(baseUri, ctrlUrl).ToString();
                if (!SecurityValidators.IsValidLanDeviceUrl(resolved, responderIp)) continue;

                if (svcType.Contains("AVTransport", StringComparison.OrdinalIgnoreCase))
                    avTransportCtrl = resolved;
                else if (svcType.Contains("RenderingControl", StringComparison.OrdinalIgnoreCase))
                    renderingCtrl = resolved;
            }

            if (!string.IsNullOrWhiteSpace(avTransportCtrl))
            {
                string id = $"dlna-{(string.IsNullOrWhiteSpace(udn) ? $"{ip}:{port}" : udn)}";
                discovered.TryAdd(id, new CastDeviceModel
                {
                    Id = id,
                    FriendlyName = friendlyName,
                    ModelName = modelName,
                    Manufacturer = manufacturer,
                    IpAddress = ip,
                    Port = port,
                    Protocol = CastProtocolType.DlnaUpnp,
                    DlnaAvTransportUrl = avTransportCtrl,
                    DlnaRenderingControlUrl = renderingCtrl,
                    HasVideoOut = false,
                    HasAudioOut = true
                });
                Log($"[SSDP DLNA] Nalezeno: {friendlyName} ({modelName} / {manufacturer}) na {ip}");
            }

            // 2. Zkontrolovat DIAL YouTube (Xbox YouTube app / PlayStation / Smart TV)
            if (!string.IsNullOrWhiteSpace(dialAppUrl) || st.Contains("dial", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(dialAppUrl))
                {
                    string ytAppUrl = dialAppUrl.TrimEnd('/') + "/YouTube";
                    if (!SecurityValidators.IsValidLanDeviceUrl(ytAppUrl, responderIp)) return;

                    try
                    {
                        using var ytResp = await _lanHttp.GetAsync(ytAppUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (ytResp.IsSuccessStatusCode)
                        {
                            string? ytXml = await SecurityValidators.ReadResponseStringWithLimitAsync(ytResp.Content, 65_536, ct);
                            if (string.IsNullOrWhiteSpace(ytXml)) return;
                            string? screenId = ExtractXmlLocalValue(ytXml, "screenId");
                            string id = $"dial-{(string.IsNullOrWhiteSpace(udn) ? $"{ip}:{port}" : udn)}";
                            discovered.TryAdd(id, new CastDeviceModel
                            {
                                Id = id,
                                FriendlyName = friendlyName,
                                ModelName = modelName,
                                Manufacturer = manufacturer,
                                IpAddress = ip,
                                Port = port,
                                Protocol = CastProtocolType.DialYouTube,
                                DialApplicationUrl = dialAppUrl.TrimEnd('/'),
                                LoungeScreenId = screenId,
                                HasVideoOut = true,
                                HasAudioOut = true
                            });
                            Log($"[SSDP DIAL] Nalezeno YouTube DIAL zařízení: {friendlyName} ({ip})");
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private async Task ScanMdnsInterfaceAsync(
        IPAddress localIp,
        IPEndPoint multicastEp,
        byte[] queryPacket,
        TimeSpan scanTime,
        ConcurrentDictionary<string, CastDeviceModel> discovered,
        CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(localIp, 0));
            try { udp.JoinMulticastGroup(multicastEp.Address, localIp); } catch { }

            await udp.SendAsync(queryPacket, queryPacket.Length, multicastEp);

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(600, ct);
                    await udp.SendAsync(queryPacket, queryPacket.Length, multicastEp);
                }
                catch { }
            }, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(scanTime);

            var srvByInstance = new Dictionary<string, (string Host, int Port)>(StringComparer.OrdinalIgnoreCase);
            var txtByInstance = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var ipByHost = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            while (!timeoutCts.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try
                {
                    res = await udp.ReceiveAsync(timeoutCts.Token);
                }
                catch { break; }

                ParseMdnsResponse(res.Buffer, res.RemoteEndPoint.Address.ToString(), srvByInstance, txtByInstance, ipByHost);

                foreach (var kv in srvByInstance)
                {
                    string instance = kv.Key;
                    string host = kv.Value.Host;
                    int port = kv.Value.Port > 0 ? kv.Value.Port : 8009;

                    if (!ipByHost.TryGetValue(host, out var ip))
                    {
                        ip = res.RemoteEndPoint.Address.ToString();
                    }

                    txtByInstance.TryGetValue(instance, out var txt);
                    string id = (txt != null && txt.TryGetValue("id", out var idVal) && !string.IsNullOrWhiteSpace(idVal))
                        ? idVal
                        : $"{ip}:{port}";
                    string friendlyName = (txt != null && txt.TryGetValue("fn", out var fnVal) && !string.IsNullOrWhiteSpace(fnVal))
                        ? fnVal
                        : instance.Split('.')[0];
                    string model = (txt != null && txt.TryGetValue("md", out var mdVal)) ? mdVal : string.Empty;

                    bool hasVideo = true;
                    bool hasAudio = true;
                    if (txt != null && txt.TryGetValue("ca", out var caVal) && int.TryParse(caVal, out int caMask))
                    {
                        hasVideo = (caMask & 0x01) != 0;
                        hasAudio = (caMask & 0x04) != 0;
                    }
                    else if (model.Contains("Mini", StringComparison.OrdinalIgnoreCase) ||
                             model.Contains("Audio", StringComparison.OrdinalIgnoreCase) ||
                             model.Contains("Google Home", StringComparison.OrdinalIgnoreCase) ||
                             model.Contains("Nest Audio", StringComparison.OrdinalIgnoreCase))
                    {
                        hasVideo = false;
                    }

                    discovered.AddOrUpdate(id,
                        _ => new CastDeviceModel
                        {
                            Id = id,
                            FriendlyName = friendlyName,
                            ModelName = model,
                            IpAddress = ip,
                            Port = port,
                            Protocol = CastProtocolType.GoogleCast,
                            HasVideoOut = hasVideo,
                            HasAudioOut = hasAudio
                        },
                        (_, existing) =>
                        {
                            if (!string.IsNullOrWhiteSpace(friendlyName)) existing.FriendlyName = friendlyName;
                            if (!string.IsNullOrWhiteSpace(model)) existing.ModelName = model;
                            existing.IpAddress = ip;
                            existing.Port = port;
                            existing.HasVideoOut = hasVideo;
                            existing.HasAudioOut = hasAudio;
                            return existing;
                        });
                }
            }
        }
        catch { }
    }

    private static byte[] BuildMdnsPtrQuery(string serviceName)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
        foreach (var label in serviceName.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0x00);
        ms.Write(new byte[] { 0x00, 0x0C, 0x80, 0x01 });
        return ms.ToArray();
    }

    private static void ParseMdnsResponse(
        byte[] packet,
        string senderIp,
        Dictionary<string, (string Host, int Port)> srvByInstance,
        Dictionary<string, Dictionary<string, string>> txtByInstance,
        Dictionary<string, string> ipByHost)
    {
        if (packet.Length < 12) return;
        int qdCount = (packet[4] << 8) | packet[5];
        int anCount = (packet[6] << 8) | packet[7];
        int nsCount = (packet[8] << 8) | packet[9];
        int arCount = (packet[10] << 8) | packet[11];

        int offset = 12;
        for (int i = 0; i < qdCount; i++)
        {
            ReadDnsName(packet, ref offset);
            offset += 4;
            if (offset > packet.Length) return;
        }

        int totalRecords = anCount + nsCount + arCount;
        for (int i = 0; i < totalRecords; i++)
        {
            if (offset >= packet.Length) break;
            string name = ReadDnsName(packet, ref offset);
            if (offset + 10 > packet.Length) break;

            int type = (packet[offset] << 8) | packet[offset + 1];
            int rdLength = (packet[offset + 8] << 8) | packet[offset + 9];
            offset += 10;
            int rdStart = offset;
            int rdEnd = offset + rdLength;
            if (rdEnd > packet.Length) break;

            if (type == 33 && name.Contains("_googlecast._tcp", StringComparison.OrdinalIgnoreCase))
            {
                if (rdLength >= 6)
                {
                    int port = (packet[rdStart + 4] << 8) | packet[rdStart + 5];
                    int targetOff = rdStart + 6;
                    string targetHost = ReadDnsName(packet, ref targetOff);
                    srvByInstance[name] = (targetHost, port);
                }
            }
            else if (type == 16 && name.Contains("_googlecast._tcp", StringComparison.OrdinalIgnoreCase))
            {
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int p = rdStart;
                while (p < rdEnd)
                {
                    int len = packet[p++];
                    if (len == 0 || p + len > rdEnd) break;
                    string kv = Encoding.UTF8.GetString(packet, p, len);
                    p += len;
                    int eq = kv.IndexOf('=');
                    if (eq > 0) dict[kv.Substring(0, eq)] = kv.Substring(eq + 1);
                }
                txtByInstance[name] = dict;
            }
            else if (type == 1 && rdLength == 4)
            {
                var ip = new IPAddress(new ReadOnlySpan<byte>(packet, rdStart, 4)).ToString();
                ipByHost[name] = ip;
            }

            offset = rdEnd;
        }

        foreach (var kv in srvByInstance)
        {
            if (!ipByHost.ContainsKey(kv.Value.Host))
            {
                ipByHost[kv.Value.Host] = senderIp;
            }
        }
    }

    private static string ReadDnsName(byte[] packet, ref int offset)
    {
        var sb = new StringBuilder();
        int safety = 0;
        int jumpedBackTo = -1;

        while (offset < packet.Length && safety++ < 64)
        {
            byte len = packet[offset];
            if (len == 0) { offset++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= packet.Length) break;
                int ptr = ((len & 0x3F) << 8) | packet[offset + 1];
                if (jumpedBackTo < 0) jumpedBackTo = offset + 2;
                offset = ptr;
                continue;
            }
            offset++;
            if (offset + len > packet.Length) break;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(packet, offset, len));
            offset += len;
        }

        if (jumpedBackTo >= 0) offset = jumpedBackTo;
        return sb.ToString();
    }

    private static List<IPAddress> GetActiveLanIpv4Addresses()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        result.Add(ua.Address);
                    }
                }
            }
        }
        catch { }
        return result;
    }

    #endregion

    #region Unified Connect & Disconnect (CastV2 / DLNA Xbox / DIAL / Lounge TV Code)

    public async Task<bool> ConnectAsync(CastDeviceModel device, CastTransportMode mode = CastTransportMode.Auto, CancellationToken ct = default)
    {
        await DisconnectAsync();

        try
        {
            switch (device.Protocol)
            {
                case CastProtocolType.DlnaUpnp:
                    return await ConnectDlnaAsync(device, ct);

                case CastProtocolType.DialYouTube:
                    return await ConnectDialYouTubeAsync(device, ct);

                case CastProtocolType.YouTubeLoungeTvCode:
                    return await ConnectYouTubeLoungeDirectAsync(device, ct);

                default:
                    return await ConnectGoogleCastV2Async(device, mode, ct);
            }
        }
        catch (Exception ex)
        {
            Log($"[ConnectAsync] Chyba připojení ({device.Protocol}): {ex.Message}");
            await DisconnectAsync();
            return false;
        }
    }

    private async Task<bool> ConnectDlnaAsync(CastDeviceModel device, CancellationToken ct)
    {
        if (!SecurityValidators.IsValidLanDeviceUrl(device.DlnaAvTransportUrl)) return false;
        if (!string.IsNullOrWhiteSpace(device.DlnaRenderingControlUrl) &&
            !SecurityValidators.IsValidLanDeviceUrl(device.DlnaRenderingControlUrl))
        {
            device.DlnaRenderingControlUrl = null;
        }

        Log($"[DLNA] Připojuji se k {device.FriendlyName} ({device.DlnaAvTransportUrl})...");
        // Ověřit dostupnost AVTransport pomocí GetTransportInfo
        var probe = await SendSoapActionAsync(
            device.DlnaAvTransportUrl,
            "urn:schemas-upnp-org:service:AVTransport:1",
            "GetTransportInfo",
            "<InstanceID>0</InstanceID>",
            ct);

        if (probe == null)
        {
            Log($"[DLNA] Zařízení {device.FriendlyName} neodpovědělo na GetTransportInfo.");
            return false;
        }

        _connectedDevice = device;
        _dlnaAvTransportUrl = device.DlnaAvTransportUrl;
        _dlnaRenderingControlUrl = device.DlnaRenderingControlUrl;
        _dlnaHadPlayingState = false;
        _usingYouTubeMdx = false;
        _connCts = new CancellationTokenSource();

        device.IsConnected = true;
        _state.IsConnected = true;
        _state.ActiveTransportLabel = device.IsXboxOrConsole ? "Xbox DLNA Audio" : "DLNA / UPnP Audio";
        PlaybackStateUpdated?.Invoke(_state);

        _ = DlnaPollLoopAsync(_connCts.Token);
        Log($"[DLNA] Připojeno k {device.FriendlyName}");
        return true;
    }

    private async Task<bool> ConnectDialYouTubeAsync(CastDeviceModel device, CancellationToken ct)
    {
        if (!SecurityValidators.IsValidLanDeviceUrl(device.DialApplicationUrl)) return false;

        string ytUrl = device.DialApplicationUrl!.TrimEnd('/') + "/YouTube";
        string? screenId = device.LoungeScreenId;
        string? loungeToken = null;

        Log($"[DIAL] Připojuji se k {device.FriendlyName} ({ytUrl})...");

        // 1. Zjistit aktuální stav aplikace YouTube přes GET /apps/YouTube
        try
        {
            using var getResp = await _lanHttp.GetAsync(ytUrl, ct);
            if (getResp.IsSuccessStatusCode)
            {
                string xml = await getResp.Content.ReadAsStringAsync(ct);
                string? foundSid = ExtractXmlLocalValue(xml, "screenId");
                if (!string.IsNullOrWhiteSpace(foundSid))
                {
                    screenId = foundSid;
                }
            }
        }
        catch { }

        // 2. Pokud screenId ještě není k dispozici, spustíme YouTube na Xboxu/TV přes DIAL POST s vygenerovaným pairingCode
        if (string.IsNullOrWhiteSpace(screenId))
        {
            string dialPairingCode = Guid.NewGuid().ToString();
            string launchPayload = $"pairingCode={Uri.EscapeDataString(dialPairingCode)}&theme=cl";
            using var postContent = new StringContent(launchPayload, Encoding.UTF8, "text/plain");
            using var postResp = await _lanHttp.PostAsync(ytUrl, postContent, ct);
            Log($"[DIAL] POST launch HTTP {(int)postResp.StatusCode}");

            for (int attempt = 0; attempt < 12 && !ct.IsCancellationRequested; attempt++)
            {
                await Task.Delay(800, ct);
                try
                {
                    using var gsResp = await _loungeHttp.GetAsync(
                        $"https://www.youtube.com/api/lounge/pairing/get_screen?pairing_code={Uri.EscapeDataString(dialPairingCode)}", ct);
                    if (gsResp.IsSuccessStatusCode)
                    {
                        var gsJson = JsonNode.Parse(await gsResp.Content.ReadAsStringAsync(ct));
                        screenId = gsJson?["screen"]?["screenId"]?.ToString();
                        loungeToken = gsJson?["screen"]?["loungeToken"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(screenId)) break;
                    }
                }
                catch { }
            }
        }

        if (string.IsNullOrWhiteSpace(screenId))
        {
            Log($"[DIAL] Nepodařilo se získat screenId z {device.FriendlyName}.");
            return false;
        }

        device.LoungeScreenId = screenId;
        if (!string.IsNullOrWhiteSpace(loungeToken)) device.LoungeToken = loungeToken;
        return await ConnectYouTubeLoungeDirectAsync(device, ct);
    }

    private async Task<bool> ConnectYouTubeLoungeDirectAsync(CastDeviceModel device, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(device.LoungeScreenId)) return false;

        bool bound = await BindYouTubeLoungeSenderAsync(device.LoungeScreenId, device.LoungeToken, ct);
        if (!bound) return false;

        _connectedDevice = device;
        _usingYouTubeMdx = true;
        _connCts = new CancellationTokenSource();

        device.IsConnected = true;
        _state.IsConnected = true;
        _state.ActiveTransportLabel = device.IsXboxOrConsole ? "Xbox YouTube Lounge" : "YouTube TV Lounge";
        PlaybackStateUpdated?.Invoke(_state);

        _ = LoungeSenderListenLoopAsync(_connCts.Token);
        Log($"[Lounge Sender] Připojeno k {device.FriendlyName} (screenId={device.LoungeScreenId}, theme={_mdxTheme})");
        return true;
    }

    private async Task<bool> ConnectGoogleCastV2Async(CastDeviceModel device, CastTransportMode mode, CancellationToken ct)
    {
        Log($"[CastV2] Připojuji se k {device.FriendlyName} ({device.IpAddress}:{device.Port}), režim={mode}...");
        var tcp = new TcpClient { NoDelay = true };
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(8));
        await tcp.ConnectAsync(device.IpAddress, device.Port, connectTimeout.Token);

        var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(device.IpAddress);

        _tcp = tcp;
        _ssl = ssl;
        _connectedDevice = device;
        _connCts = new CancellationTokenSource();
        _state.IsConnected = true;

        _ = ReceiveLoopAsync(_connCts.Token);
        _ = HeartbeatLoopAsync(_connCts.Token);

        await SendCastMessageAsync(ReceiverId, NsConnection, "{\"type\":\"CONNECT\"}");
        await SendCastMessageAsync(ReceiverId, NsReceiver, $"{{\"type\":\"GET_STATUS\",\"requestId\":{NextReqId()}}}");

        bool tryMdx = mode == CastTransportMode.YouTubeMdx || (mode == CastTransportMode.Auto && device.HasVideoOut);
        bool ready;

        if (tryMdx)
        {
            ready = await TryLaunchYouTubeMdxAsync();
            if (!ready && mode == CastTransportMode.Auto)
            {
                Log("[CastV2] YouTube MDX nebylo k dispozici, přepínám na Default Media Receiver (CC1AD845)...");
                ready = await LaunchDefaultMediaReceiverAsync();
            }
        }
        else
        {
            ready = await LaunchDefaultMediaReceiverAsync();
        }

        if (!ready)
        {
            await DisconnectAsync();
            return false;
        }

        device.IsConnected = true;
        _state.IsConnected = true;
        _state.ActiveTransportLabel = _usingYouTubeMdx ? "YouTube MDX (TV)" : "Google Cast Audio";
        PlaybackStateUpdated?.Invoke(_state);
        return true;
    }

    public async Task DisconnectAsync()
    {
        var dev = _connectedDevice;
        try
        {
            if (!string.IsNullOrEmpty(_dlnaAvTransportUrl))
            {
                await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "Stop", "<InstanceID>0</InstanceID>");
            }
            else if (_ssl != null)
            {
                if (!string.IsNullOrEmpty(_activeSessionId))
                {
                    await SendCastMessageAsync(ReceiverId, NsReceiver, $"{{\"type\":\"STOP\",\"sessionId\":\"{_activeSessionId}\",\"requestId\":{NextReqId()}}}");
                }
                if (!string.IsNullOrEmpty(_activeTransportId))
                {
                    await SendCastMessageAsync(_activeTransportId, NsConnection, "{\"type\":\"CLOSE\"}");
                }
                await SendCastMessageAsync(ReceiverId, NsConnection, "{\"type\":\"CLOSE\"}");
            }
            else if (_usingYouTubeMdx && !string.IsNullOrEmpty(_mdxSid))
            {
                await SendLoungeCommandAsync(new Dictionary<string, string> { ["req0__sc"] = "stopVideo" });
            }
        }
        catch { }

        try { _connCts?.Cancel(); } catch { }
        try { _ssl?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        try { _mediaServer.StopAndClear(); } catch { }

        _connCts = null;
        _ssl = null;
        _tcp = null;
        _connectedDevice = null;
        _activeTransportId = null;
        _activeSessionId = null;
        _activeAppId = null;
        _activeAppName = null;
        _mediaSessionId = 0;
        _usingYouTubeMdx = false;
        _dlnaAvTransportUrl = null;
        _dlnaRenderingControlUrl = null;
        _dlnaHadPlayingState = false;
        _mdxScreenId = null;
        _mdxLoungeToken = null;
        _mdxSid = null;
        _mdxGSessionId = null;
        _mdxLastAid = 0;
        _state.IsConnected = false;
        _state.IsPlaying = false;
        _state.ActiveTransportLabel = null;

        if (dev != null)
        {
            dev.IsConnected = false;
            Disconnected?.Invoke(dev.FriendlyName);
        }
    }

    private async Task<bool> TryLaunchYouTubeMdxAsync()
    {
        foreach (var appId in new[] { AppIdYouTubeMusic, AppIdYouTube })
        {
            var transportId = await LaunchAppAndWaitAsync(appId, TimeSpan.FromSeconds(10));
            if (string.IsNullOrEmpty(transportId)) continue;

            await SendCastMessageAsync(transportId, NsConnection, "{\"type\":\"CONNECT\"}");

            _pendingMdxScreenIdTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await SendCastMessageAsync(transportId, NsYouTubeMdx, "{\"type\":\"getMdxSessionStatus\"}");

            var completed = await Task.WhenAny(_pendingMdxScreenIdTcs.Task, Task.Delay(5000));
            string? screenId = completed == _pendingMdxScreenIdTcs.Task ? await _pendingMdxScreenIdTcs.Task : null;

            if (!string.IsNullOrWhiteSpace(screenId))
            {
                _mdxScreenId = screenId;
                bool loungeOk = await BindYouTubeLoungeSenderAsync(screenId, null, CancellationToken.None);
                if (loungeOk)
                {
                    _usingYouTubeMdx = true;
                    if (_connCts != null) _ = LoungeSenderListenLoopAsync(_connCts.Token);
                    Log($"[Cast MDX] Připojeno k {appId} (screenId={screenId})");
                    return true;
                }
            }
        }
        return false;
    }

    private async Task<bool> LaunchDefaultMediaReceiverAsync()
    {
        var transportId = await LaunchAppAndWaitAsync(AppIdDefaultMediaReceiver, TimeSpan.FromSeconds(10));
        if (string.IsNullOrEmpty(transportId)) return false;

        await SendCastMessageAsync(transportId, NsConnection, "{\"type\":\"CONNECT\"}");
        _usingYouTubeMdx = false;
        Log($"[Cast Media] Připojeno k Default Media Receiver ({transportId})");
        return true;
    }

    private async Task<string?> LaunchAppAndWaitAsync(string appId, TimeSpan timeout)
    {
        _pendingAppLaunchTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await SendCastMessageAsync(ReceiverId, NsReceiver, $"{{\"type\":\"LAUNCH\",\"appId\":\"{appId}\",\"requestId\":{NextReqId()}}}");

        var finished = await Task.WhenAny(_pendingAppLaunchTcs.Task, Task.Delay(timeout));
        return finished == _pendingAppLaunchTcs.Task ? await _pendingAppLaunchTcs.Task : null;
    }

    #endregion

    #region Playback Operations (DLNA Xbox, YouTube Lounge MDX & CastV2 Default Media Receiver)

    public async Task<bool> PlaySongAsync(
        SongModel song,
        List<SongModel>? queue = null,
        int queueIndex = 0,
        string? localCachedAudioFile = null,
        string? directStreamUrl = null,
        double startPositionSeconds = 0)
    {
        if (!IsConnected || _connectedDevice == null) return false;

        try
        {
            // 1. DLNA / UPnP cesta (Xbox Media Player / AirReceiver / Kodi / DLNA přehrávače)
            if (!string.IsNullOrEmpty(_dlnaAvTransportUrl))
            {
                return await PlaySongDlnaAsync(song, localCachedAudioFile, directStreamUrl, startPositionSeconds);
            }

            // 2. YouTube Lounge / MDX cesta (Xbox YouTube app / Chromecast TV / DIAL / TV kód)
            if (_usingYouTubeMdx && !string.IsNullOrWhiteSpace(_mdxLoungeToken))
            {
                var videoIds = queue != null && queue.Count > 0
                    ? queue.Select(s => s.VideoId).Where(id => !string.IsNullOrWhiteSpace(id)).Take(50).ToList()
                    : new List<string> { song.VideoId };

                int idx = videoIds.IndexOf(song.VideoId);
                if (idx < 0)
                {
                    videoIds.Insert(0, song.VideoId);
                    idx = 0;
                }

                bool ok = await SendLoungeCommandAsync(new Dictionary<string, string>
                {
                    ["req0__sc"] = "setPlaylist",
                    ["req0_videoId"] = song.VideoId,
                    ["req0_videoIds"] = string.Join(",", videoIds),
                    ["req0_currentIndex"] = idx.ToString(CultureInfo.InvariantCulture),
                    ["req0_currentTime"] = Math.Max(0, startPositionSeconds).ToString("0", CultureInfo.InvariantCulture),
                    ["req0_audioOnly"] = "false"
                });

                if (ok)
                {
                    _state.IsPlaying = true;
                    _state.CurrentTimeSeconds = startPositionSeconds;
                    PlaybackStateUpdated?.Invoke(_state);
                    return true;
                }

                if (_ssl == null) return false;
            }

            // 3. Google CastV2 Default Media Receiver (Google Nest / Home reproduktory)
            if (_ssl == null) return false;

            if (string.IsNullOrEmpty(_activeTransportId) || _activeAppId != AppIdDefaultMediaReceiver)
            {
                bool launched = await LaunchDefaultMediaReceiverAsync();
                if (!launched) return false;
            }

            var (mediaUrl, contentType) = ResolveLocalOrDirectAudioUrl(localCachedAudioFile, directStreamUrl, _connectedDevice.IpAddress);
            if (string.IsNullOrWhiteSpace(mediaUrl)) return false;

            var images = new List<object>();
            if (!string.IsNullOrWhiteSpace(song.ThumbnailUrl))
            {
                string thumb = song.ThumbnailUrl.StartsWith("//", StringComparison.Ordinal) ? "https:" + song.ThumbnailUrl : song.ThumbnailUrl;
                images.Add(new { url = thumb });
            }

            var loadPayload = new
            {
                type = "LOAD",
                requestId = NextReqId(),
                autoplay = true,
                currentTime = Math.Max(0, startPositionSeconds),
                media = new
                {
                    contentId = mediaUrl,
                    streamType = "BUFFERED",
                    contentType = contentType,
                    metadata = new
                    {
                        metadataType = 3,
                        title = song.Title,
                        artist = song.Artist,
                        albumName = "Melodium",
                        images = images
                    }
                }
            };

            await SendCastMessageAsync(_activeTransportId!, NsMedia, JsonSerializer.Serialize(loadPayload));
            _state.IsPlaying = true;
            _state.CurrentTimeSeconds = startPositionSeconds;
            PlaybackStateUpdated?.Invoke(_state);
            return true;
        }
        catch (Exception ex)
        {
            Log($"[PlaySongAsync] Chyba: {ex.Message}");
            return false;
        }
    }

    private (string? Url, string ContentType) ResolveLocalOrDirectAudioUrl(string? localCachedAudioFile, string? directStreamUrl, string? targetDeviceIp)
    {
        if (!string.IsNullOrWhiteSpace(localCachedAudioFile) && File.Exists(localCachedAudioFile))
        {
            string url = _mediaServer.RegisterFileAndGetUrl(localCachedAudioFile, targetDeviceIp);
            string ext = Path.GetExtension(localCachedAudioFile).ToLowerInvariant();
            string ct = ext switch
            {
                ".webm" => "audio/webm",
                ".m4a" or ".mp4" => "audio/mp4",
                ".mp3" => "audio/mpeg",
                _ => "audio/aac"
            };
            return (url, ct);
        }

        if (!string.IsNullOrWhiteSpace(directStreamUrl))
        {
            string ct = directStreamUrl.Contains("webm", StringComparison.OrdinalIgnoreCase) ? "audio/webm" : "audio/mp4";
            return (directStreamUrl, ct);
        }

        return (null, "audio/aac");
    }

    public async Task PlayAsync()
    {
        if (!IsConnected) return;
        if (!string.IsNullOrEmpty(_dlnaAvTransportUrl))
        {
            await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "Play",
                "<InstanceID>0</InstanceID><Speed>1</Speed>");
        }
        else if (_usingYouTubeMdx)
        {
            await SendLoungeCommandAsync(new Dictionary<string, string> { ["req0__sc"] = "play" });
        }
        else if (!string.IsNullOrEmpty(_activeTransportId) && _mediaSessionId > 0)
        {
            await SendCastMessageAsync(_activeTransportId, NsMedia, $"{{\"type\":\"PLAY\",\"mediaSessionId\":{_mediaSessionId},\"requestId\":{NextReqId()}}}");
        }
        _state.IsPlaying = true;
        PlaybackStateUpdated?.Invoke(_state);
    }

    public async Task PauseAsync()
    {
        if (!IsConnected) return;
        if (!string.IsNullOrEmpty(_dlnaAvTransportUrl))
        {
            await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "Pause",
                "<InstanceID>0</InstanceID>");
        }
        else if (_usingYouTubeMdx)
        {
            await SendLoungeCommandAsync(new Dictionary<string, string> { ["req0__sc"] = "pause" });
        }
        else if (!string.IsNullOrEmpty(_activeTransportId) && _mediaSessionId > 0)
        {
            await SendCastMessageAsync(_activeTransportId, NsMedia, $"{{\"type\":\"PAUSE\",\"mediaSessionId\":{_mediaSessionId},\"requestId\":{NextReqId()}}}");
        }
        _state.IsPlaying = false;
        PlaybackStateUpdated?.Invoke(_state);
    }

    public async Task SeekAsync(double positionSeconds)
    {
        if (!IsConnected) return;
        double safePos = Math.Max(0, positionSeconds);

        if (!string.IsNullOrEmpty(_dlnaAvTransportUrl))
        {
            string target = TimeSpan.FromSeconds(safePos).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "Seek",
                $"<InstanceID>0</InstanceID><Unit>REL_TIME</Unit><Target>{target}</Target>");
        }
        else if (_usingYouTubeMdx)
        {
            await SendLoungeCommandAsync(new Dictionary<string, string>
            {
                ["req0__sc"] = "seekTo",
                ["req0_newTime"] = safePos.ToString("0.0", CultureInfo.InvariantCulture)
            });
        }
        else if (!string.IsNullOrEmpty(_activeTransportId) && _mediaSessionId > 0)
        {
            await SendCastMessageAsync(_activeTransportId, NsMedia,
                $"{{\"type\":\"SEEK\",\"mediaSessionId\":{_mediaSessionId},\"currentTime\":{safePos.ToString("0.00", CultureInfo.InvariantCulture)},\"requestId\":{NextReqId()}}}");
        }
        _state.CurrentTimeSeconds = safePos;
        PlaybackStateUpdated?.Invoke(_state);
    }

    public async Task SetVolumeAsync(double normalizedVolume)
    {
        if (!IsConnected) return;
        double clamped = Math.Clamp(normalizedVolume, 0.0, 1.0);
        int volPercent = (int)Math.Round(clamped * 100);

        if (!string.IsNullOrEmpty(_dlnaRenderingControlUrl))
        {
            await SendSoapActionAsync(_dlnaRenderingControlUrl, "urn:schemas-upnp-org:service:RenderingControl:1", "SetVolume",
                $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{volPercent}</DesiredVolume>");
        }
        else if (_ssl != null)
        {
            await SendCastMessageAsync(ReceiverId, NsReceiver,
                $"{{\"type\":\"SET_VOLUME\",\"volume\":{{\"level\":{clamped.ToString("0.00", CultureInfo.InvariantCulture)}}},\"requestId\":{NextReqId()}}}");
        }
        else if (_usingYouTubeMdx)
        {
            await SendLoungeCommandAsync(new Dictionary<string, string>
            {
                ["req0__sc"] = "setVolume",
                ["req0_volume"] = volPercent.ToString(CultureInfo.InvariantCulture)
            });
        }

        _state.Volume = clamped;
        PlaybackStateUpdated?.Invoke(_state);
    }

    public async Task NextAsync()
    {
        if (!IsConnected) return;
        if (_usingYouTubeMdx)
        {
            await SendLoungeCommandAsync(new Dictionary<string, string> { ["req0__sc"] = "next" });
        }
    }

    public async Task PreviousAsync()
    {
        if (!IsConnected) return;
        if (_usingYouTubeMdx)
        {
            await SendLoungeCommandAsync(new Dictionary<string, string> { ["req0__sc"] = "previous" });
        }
    }

    #endregion

    #region DLNA / UPnP AVTransport Implementation (Xbox & DLNA Renderers)

    private async Task<bool> PlaySongDlnaAsync(SongModel song, string? localCachedAudioFile, string? directStreamUrl, double startPositionSeconds)
    {
        if (string.IsNullOrEmpty(_dlnaAvTransportUrl) || _connectedDevice == null) return false;

        var (mediaUrl, contentType) = ResolveLocalOrDirectAudioUrl(localCachedAudioFile, directStreamUrl, _connectedDevice.IpAddress);
        if (string.IsNullOrWhiteSpace(mediaUrl)) return false;

        _dlnaHadPlayingState = false;

        // Zastavit případný předchozí stream
        try
        {
            await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "Stop", "<InstanceID>0</InstanceID>");
        }
        catch { }

        string thumb = string.IsNullOrWhiteSpace(song.ThumbnailUrl)
            ? ""
            : (song.ThumbnailUrl.StartsWith("//", StringComparison.Ordinal) ? "https:" + song.ThumbnailUrl : song.ThumbnailUrl);

        string didl =
            "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" " +
            "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
            "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
            "<item id=\"0\" parentID=\"-1\" restricted=\"1\">" +
            $"<dc:title>{XmlEsc(song.Title)}</dc:title>" +
            $"<upnp:artist>{XmlEsc(song.Artist)}</upnp:artist>" +
            $"<dc:creator>{XmlEsc(song.Artist)}</dc:creator>" +
            "<upnp:album>Melodium</upnp:album>" +
            (string.IsNullOrWhiteSpace(thumb) ? "" : $"<upnp:albumArtURI>{XmlEsc(thumb)}</upnp:albumArtURI>") +
            "<upnp:class>object.item.audioItem.musicTrack</upnp:class>" +
            $"<res protocolInfo=\"http-get:*:{contentType}:DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\">{XmlEsc(mediaUrl)}</res>" +
            "</item></DIDL-Lite>";

        string setUriArgs =
            "<InstanceID>0</InstanceID>" +
            $"<CurrentURI>{XmlEsc(mediaUrl)}</CurrentURI>" +
            $"<CurrentURIMetaData>{XmlEsc(didl)}</CurrentURIMetaData>";

        var setResp = await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "SetAVTransportURI", setUriArgs);
        if (setResp == null)
        {
            // Fallback pro přísné DLNA přijímače, které odmítají DIDL-Lite metadata
            string simpleArgs =
                "<InstanceID>0</InstanceID>" +
                $"<CurrentURI>{XmlEsc(mediaUrl)}</CurrentURI>" +
                "<CurrentURIMetaData></CurrentURIMetaData>";
            setResp = await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "SetAVTransportURI", simpleArgs);
            if (setResp == null) return false;
        }

        var playResp = await SendSoapActionAsync(_dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "Play",
            "<InstanceID>0</InstanceID><Speed>1</Speed>");
        if (playResp == null) return false;

        if (startPositionSeconds > 1.5)
        {
            await Task.Delay(500);
            await SeekAsync(startPositionSeconds);
        }

        _state.IsPlaying = true;
        _state.CurrentTimeSeconds = startPositionSeconds;
        PlaybackStateUpdated?.Invoke(_state);
        Log($"[DLNA] Přehrávám '{song.Title}' ({contentType}) na {_connectedDevice.FriendlyName}");
        return true;
    }

    private async Task DlnaPollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !string.IsNullOrEmpty(_dlnaAvTransportUrl))
        {
            try
            {
                await Task.Delay(2000, ct);
                if (string.IsNullOrEmpty(_dlnaAvTransportUrl)) break;

                string? tInfo = await SendSoapActionAsync(
                    _dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "GetTransportInfo", "<InstanceID>0</InstanceID>", ct);
                string? pInfo = await SendSoapActionAsync(
                    _dlnaAvTransportUrl, "urn:schemas-upnp-org:service:AVTransport:1", "GetPositionInfo", "<InstanceID>0</InstanceID>", ct);

                if (pInfo != null)
                {
                    if (TryParseUpnpTime(ExtractXmlLocalValue(pInfo, "RelTime"), out double relSec))
                        _state.CurrentTimeSeconds = relSec;
                    if (TryParseUpnpTime(ExtractXmlLocalValue(pInfo, "TrackDuration"), out double durSec) && durSec > 0)
                        _state.DurationSeconds = durSec;
                }

                if (tInfo != null)
                {
                    string state = ExtractXmlLocalValue(tInfo, "CurrentTransportState") ?? string.Empty;
                    bool playing = state.Equals("PLAYING", StringComparison.OrdinalIgnoreCase);
                    bool transitioning = state.Equals("TRANSITIONING", StringComparison.OrdinalIgnoreCase);

                    if (playing) _dlnaHadPlayingState = true;
                    _state.IsPlaying = playing || transitioning;
                    PlaybackStateUpdated?.Invoke(_state);

                    if (_dlnaHadPlayingState &&
                        (state.Equals("STOPPED", StringComparison.OrdinalIgnoreCase) ||
                         state.Equals("NO_MEDIA_PRESENT", StringComparison.OrdinalIgnoreCase)))
                    {
                        _dlnaHadPlayingState = false;
                        RemoteMediaFinished?.Invoke();
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task<string?> SendSoapActionAsync(string controlUrl, string serviceType, string action, string bodyInnerXml, CancellationToken ct = default)
    {
        if (!SecurityValidators.IsValidLanDeviceUrl(controlUrl)) return null;
        try
        {
            string envelope =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body>" +
                $"<u:{action} xmlns:u=\"{serviceType}\">{bodyInnerXml}</u:{action}>" +
                "</s:Body></s:Envelope>";

            using var req = new HttpRequestMessage(HttpMethod.Post, controlUrl);
            req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");
            req.Content = new StringContent(envelope, Encoding.UTF8, "text/xml");

            using var resp = await _lanHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"[DLNA SOAP] {action} HTTP {(int)resp.StatusCode}");
                return null;
            }
            return await SecurityValidators.ReadResponseStringWithLimitAsync(resp.Content, 131_072, ct);
        }
        catch (Exception ex)
        {
            Log($"[DLNA SOAP] {action} chyba: {ex.Message}");
            return null;
        }
    }

    private static string XmlEsc(string? s) => SecurityElement.Escape(s ?? string.Empty) ?? string.Empty;

    private static string? ExtractXmlLocalValue(string xml, string localName)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), SecurityValidators.CreateSafeXmlReaderSettings(131_072));
            var doc = XDocument.Load(reader);
            return doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
        }
        catch { return null; }
    }

    private static bool TryParseUpnpTime(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Equals("NOT_IMPLEMENTED", StringComparison.OrdinalIgnoreCase))
            return false;
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ts))
        {
            seconds = ts.TotalSeconds;
            return true;
        }
        return false;
    }

    #endregion

    #region YouTube Lounge Sender HTTP Protocol (Xbox YouTube / TV / Chromecast MDX / DIAL)

    private async Task<bool> BindYouTubeLoungeSenderAsync(string screenId, string? knownLoungeToken, CancellationToken ct)
    {
        try
        {
            string? loungeToken = knownLoungeToken;
            if (string.IsNullOrWhiteSpace(loungeToken))
            {
                using var tokenContent = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["screen_ids"] = screenId
                });
                using var tokenResp = await _loungeHttp.PostAsync("https://www.youtube.com/api/lounge/pairing/get_lounge_token_batch", tokenContent, ct);
                if (!tokenResp.IsSuccessStatusCode) return false;

                var tokenJson = JsonNode.Parse(await tokenResp.Content.ReadAsStringAsync(ct));
                loungeToken = tokenJson?["screens"]?[0]?["loungeToken"]?.ToString();
                if (string.IsNullOrWhiteSpace(loungeToken)) return false;
            }

            _mdxScreenId = screenId;
            _mdxLoungeToken = loungeToken;

            // Zkusit nejprve theme=cl (Xbox YouTube, PS5, Smart TV, Chromecast TV), a při unmatchingTheme automaticky theme=m (YouTube Music)
            foreach (var theme in new[] { "cl", "m" })
            {
                _mdxTheme = theme;
                _mdxSid = null;
                _mdxGSessionId = null;
                _mdxLastAid = 0;
                _mdxRid = 1;
                _mdxOfs = 0;

                string bindUrl = BuildLoungeSenderBindUrl(isGetStream: false, rid: "1", includeSession: false);
                using var bindResp = await _loungeHttp.PostAsync(bindUrl, new FormUrlEncodedContent(new Dictionary<string, string> { ["count"] = "0" }), ct);
                if (bindResp.StatusCode == HttpStatusCode.Unauthorized && !string.IsNullOrWhiteSpace(knownLoungeToken))
                {
                    // Vypršelý uložený token -> načíst čerstvý
                    return await BindYouTubeLoungeSenderAsync(screenId, null, ct);
                }
                if (!bindResp.IsSuccessStatusCode) continue;

                string body = await bindResp.Content.ReadAsStringAsync(ct);
                if (body.Contains("unmatchingTheme", StringComparison.OrdinalIgnoreCase))
                {
                    Log($"[Lounge Sender] theme={theme} odmítnuto (unmatchingTheme), zkouším alternativní téma...");
                    continue;
                }

                ParseLoungeSenderPayload(body);
                if (!string.IsNullOrEmpty(_mdxSid) && !string.IsNullOrEmpty(_mdxGSessionId))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Log($"[Lounge Sender Bind] Chyba: {ex.Message}");
            return false;
        }
    }

    private string BuildLoungeSenderBindUrl(bool isGetStream, string rid, bool includeSession)
    {
        var sb = new StringBuilder();
        sb.Append("https://www.youtube.com/api/lounge/bc/bind");
        sb.Append("?device=REMOTE_CONTROL");
        sb.Append("&id=").Append(Uri.EscapeDataString(_loungeSenderDeviceId));
        sb.Append("&name=").Append(Uri.EscapeDataString($"Melodium {Environment.MachineName}"));
        sb.Append("&app=youtube-desktop");
        sb.Append("&theme=").Append(_mdxTheme);
        sb.Append("&mdx-version=3");
        sb.Append("&loungeIdToken=").Append(Uri.EscapeDataString(_mdxLoungeToken ?? ""));
        sb.Append("&VER=8&v=2&CVER=1&t=1");
        sb.Append("&RID=").Append(rid);

        if (includeSession && !string.IsNullOrEmpty(_mdxSid) && !string.IsNullOrEmpty(_mdxGSessionId))
        {
            sb.Append("&SID=").Append(Uri.EscapeDataString(_mdxSid));
            sb.Append("&gsessionid=").Append(Uri.EscapeDataString(_mdxGSessionId));
        }

        if (isGetStream)
        {
            sb.Append("&CI=0&TYPE=xmlhttp");
            if (_mdxLastAid > 0) sb.Append("&AID=").Append(_mdxLastAid);
        }

        return sb.ToString();
    }

    private async Task LoungeSenderListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _usingYouTubeMdx && !string.IsNullOrEmpty(_mdxSid))
        {
            try
            {
                string pollUrl = BuildLoungeSenderBindUrl(isGetStream: true, rid: "rpc", includeSession: true);
                using var req = new HttpRequestMessage(HttpMethod.Get, pollUrl);
                using var resp = await _loungeStreamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                if (resp.StatusCode == HttpStatusCode.BadRequest || resp.StatusCode == HttpStatusCode.Gone || resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (!string.IsNullOrEmpty(_mdxScreenId))
                    {
                        bool rebound = await BindYouTubeLoungeSenderAsync(_mdxScreenId, null, ct);
                        if (!rebound) break;
                        continue;
                    }
                    break;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    await Task.Delay(3000, ct);
                    continue;
                }

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                var chunkBuf = new StringBuilder();
                int openBrackets = 0;
                bool inString = false;
                bool escaped = false;
                char[] buf = new char[2048];

                while (!ct.IsCancellationRequested && _usingYouTubeMdx)
                {
                    int read = await reader.ReadAsync(buf, 0, buf.Length);
                    if (read <= 0) break;

                    for (int i = 0; i < read; i++)
                    {
                        char c = buf[i];
                        if (openBrackets == 0)
                        {
                            if (c == '[')
                            {
                                chunkBuf.Clear();
                                chunkBuf.Append(c);
                                openBrackets = 1;
                                inString = false;
                                escaped = false;
                            }
                            continue;
                        }
                        chunkBuf.Append(c);
                        if (inString)
                        {
                            if (escaped) escaped = false;
                            else if (c == '\\') escaped = true;
                            else if (c == '"') inString = false;
                        }
                        else
                        {
                            if (c == '"') inString = true;
                            else if (c == '[') openBrackets++;
                            else if (c == ']')
                            {
                                openBrackets--;
                                if (openBrackets == 0)
                                {
                                    ParseLoungeSenderPayload(chunkBuf.ToString());
                                    chunkBuf.Clear();
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                try { await Task.Delay(2500, ct); } catch { break; }
            }
        }
    }

    private void ParseLoungeSenderPayload(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return;

        if (string.IsNullOrEmpty(_mdxSid))
        {
            var sidMatch = Regex.Match(payload, @"\[\s*""c""\s*,\s*""([^""]+)""");
            if (sidMatch.Success) _mdxSid = sidMatch.Groups[1].Value;
        }
        if (string.IsNullOrEmpty(_mdxGSessionId))
        {
            var gMatch = Regex.Match(payload, @"\[\s*""S""\s*,\s*""([^""]+)""");
            if (gMatch.Success) _mdxGSessionId = gMatch.Groups[1].Value;
        }

        int firstBracket = payload.IndexOf('[');
        if (firstBracket < 0) return;

        try
        {
            var arr = JsonNode.Parse(payload.Substring(firstBracket)) as JsonArray;
            if (arr == null) return;

            foreach (var entry in arr)
            {
                if (entry is not JsonArray pair || pair.Count < 2) continue;
                if (long.TryParse(pair[0]?.ToString(), out long aid) && aid > _mdxLastAid)
                    _mdxLastAid = aid;

                if (pair[1] is not JsonArray cmdArr || cmdArr.Count == 0) continue;
                string cmdType = cmdArr[0]?.ToString() ?? "";
                JsonNode? data = cmdArr.Count > 1 ? cmdArr[1] : null;

                switch (cmdType)
                {
                    case "onStateChange":
                    case "nowPlaying":
                        if (double.TryParse(data?["currentTime"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double cur))
                            _state.CurrentTimeSeconds = cur;
                        if (double.TryParse(data?["duration"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double dur) && dur > 0)
                            _state.DurationSeconds = dur;

                        string st = data?["state"]?.ToString() ?? "";
                        if (st == "1" || st == "3") _state.IsPlaying = true;
                        else if (st == "2" || st == "-1" || st == "0") _state.IsPlaying = false;
                        PlaybackStateUpdated?.Invoke(_state);
                        break;

                    case "onVolumeChanged":
                        if (int.TryParse(data?["volume"]?.ToString(), out int vol))
                        {
                            _state.Volume = Math.Clamp(vol / 100.0, 0.0, 1.0);
                            PlaybackStateUpdated?.Invoke(_state);
                        }
                        break;

                    case "loungeScreenDisconnected":
                        Log($"[Lounge Sender] Vzdálená obrazovka odpojena ({data?.ToJsonString()}).");
                        if (_ssl == null)
                        {
                            _ = DisconnectAsync();
                        }
                        break;
                }
            }
        }
        catch { }
    }

    private async Task<bool> SendLoungeCommandAsync(Dictionary<string, string> fields, bool allowRebind = true)
    {
        if (string.IsNullOrEmpty(_mdxLoungeToken) || string.IsNullOrEmpty(_mdxSid) || string.IsNullOrEmpty(_mdxGSessionId))
        {
            if (!string.IsNullOrEmpty(_mdxScreenId))
            {
                if (!await BindYouTubeLoungeSenderAsync(_mdxScreenId, null, CancellationToken.None)) return false;
            }
            else return false;
        }

        bool needRebind = false;
        await _loungePostLock.WaitAsync();
        try
        {
            int rid = Interlocked.Increment(ref _mdxRid);
            int ofs = _mdxOfs++;

            fields["count"] = "1";
            fields["ofs"] = ofs.ToString(CultureInfo.InvariantCulture);

            string url = BuildLoungeSenderBindUrl(isGetStream: false, rid: rid.ToString(CultureInfo.InvariantCulture), includeSession: true);
            using var resp = await _loungeHttp.PostAsync(url, new FormUrlEncodedContent(fields));
            if (resp.StatusCode == HttpStatusCode.BadRequest || resp.StatusCode == HttpStatusCode.Gone)
            {
                needRebind = allowRebind;
            }
            else
            {
                return resp.IsSuccessStatusCode;
            }
        }
        catch (Exception ex)
        {
            Log($"[Lounge Sender Cmd] Chyba: {ex.Message}");
            return false;
        }
        finally
        {
            _loungePostLock.Release();
        }

        if (needRebind && !string.IsNullOrEmpty(_mdxScreenId) && await BindYouTubeLoungeSenderAsync(_mdxScreenId, null, CancellationToken.None))
        {
            return await SendLoungeCommandAsync(fields, allowRebind: false);
        }

        return false;
    }

    #endregion

    #region Low-Level CastV2 Receive / Heartbeat / Protobuf

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, ct);
                if (_ssl == null) break;
                await SendCastMessageAsync(ReceiverId, NsHeartbeat, "{\"type\":\"PING\"}");

                if (!_usingYouTubeMdx && !string.IsNullOrEmpty(_activeTransportId) && _state.IsPlaying)
                {
                    await SendCastMessageAsync(_activeTransportId, NsMedia, $"{{\"type\":\"GET_STATUS\",\"requestId\":{NextReqId()}}}");
                }
            }
            catch { break; }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested && _ssl != null)
            {
                if (!await ReadExactAsync(_ssl, lenBuf, 4, ct)) break;
                int msgLen = (lenBuf[0] << 24) | (lenBuf[1] << 16) | (lenBuf[2] << 8) | lenBuf[3];
                if (msgLen <= 0 || msgLen > 1024 * 1024) break;

                var payload = new byte[msgLen];
                if (!await ReadExactAsync(_ssl, payload, msgLen, ct)) break;

                var (ns, json) = DecodeCastMessage(payload);
                if (!string.IsNullOrEmpty(ns) && !string.IsNullOrEmpty(json))
                {
                    HandleIncomingCastMessage(ns, json);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log($"[CastV2 ReceiveLoop] Ukončeno: {ex.Message}");
        }
        finally
        {
            if (!ct.IsCancellationRequested && _connectedDevice != null && _connectedDevice.Protocol == CastProtocolType.GoogleCast)
            {
                _ = DisconnectAsync();
            }
        }
    }

    private void HandleIncomingCastMessage(string ns, string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node == null) return;
            string type = node["type"]?.ToString() ?? "";

            if (ns == NsHeartbeat && type == "PING")
            {
                _ = SendCastMessageAsync(ReceiverId, NsHeartbeat, "{\"type\":\"PONG\"}");
                return;
            }

            if (ns == NsReceiver && type == "RECEIVER_STATUS")
            {
                var status = node["status"];
                if (status?["volume"] != null)
                {
                    if (double.TryParse(status["volume"]?["level"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double vol))
                        _state.Volume = Math.Clamp(vol, 0, 1);
                    _state.IsMuted = status["volume"]?["muted"]?.GetValue<bool>() ?? false;
                }

                var app = status?["applications"]?.AsArray()?.FirstOrDefault();
                if (app != null)
                {
                    _activeAppId = app["appId"]?.ToString();
                    _activeAppName = app["displayName"]?.ToString();
                    _activeSessionId = app["sessionId"]?.ToString();
                    _activeTransportId = app["transportId"]?.ToString();
                    _state.ActiveAppName = _activeAppName;

                    if (!string.IsNullOrEmpty(_activeTransportId))
                        _pendingAppLaunchTcs?.TrySetResult(_activeTransportId);
                }
                PlaybackStateUpdated?.Invoke(_state);
            }
            else if (ns == NsYouTubeMdx && type == "mdxSessionStatus")
            {
                string? screenId = node["data"]?["screenId"]?.ToString();
                if (!string.IsNullOrWhiteSpace(screenId))
                    _pendingMdxScreenIdTcs?.TrySetResult(screenId);
            }
            else if (ns == NsMedia && type == "MEDIA_STATUS")
            {
                var status = node["status"]?.AsArray()?.FirstOrDefault();
                if (status == null) return;

                if (long.TryParse(status["mediaSessionId"]?.ToString(), out long msid))
                    _mediaSessionId = msid;

                string playerState = status["playerState"]?.ToString() ?? "";
                string idleReason = status["idleReason"]?.ToString() ?? "";

                if (double.TryParse(status["currentTime"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double curTime))
                    _state.CurrentTimeSeconds = curTime;
                if (double.TryParse(status["media"]?["duration"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double dur) && dur > 0)
                    _state.DurationSeconds = dur;

                _state.IsPlaying = playerState.Equals("PLAYING", StringComparison.OrdinalIgnoreCase) ||
                                   playerState.Equals("BUFFERING", StringComparison.OrdinalIgnoreCase);
                _lastStatusReceivedUtc = DateTime.UtcNow;

                PlaybackStateUpdated?.Invoke(_state);

                if (playerState.Equals("IDLE", StringComparison.OrdinalIgnoreCase) &&
                    idleReason.Equals("FINISHED", StringComparison.OrdinalIgnoreCase))
                {
                    RemoteMediaFinished?.Invoke();
                }
            }
        }
        catch { }
    }

    private async Task SendCastMessageAsync(string destinationId, string ns, string payloadUtf8)
    {
        if (_ssl == null) return;
        byte[] msg = EncodeCastMessage(SenderId, destinationId, ns, payloadUtf8);
        byte[] framed = new byte[4 + msg.Length];
        framed[0] = (byte)((msg.Length >> 24) & 0xFF);
        framed[1] = (byte)((msg.Length >> 16) & 0xFF);
        framed[2] = (byte)((msg.Length >> 8) & 0xFF);
        framed[3] = (byte)(msg.Length & 0xFF);
        Buffer.BlockCopy(msg, 0, framed, 4, msg.Length);

        await _sendLock.WaitAsync();
        try
        {
            if (_ssl != null)
            {
                await _ssl.WriteAsync(framed);
                await _ssl.FlushAsync();
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static byte[] EncodeCastMessage(string sourceId, string destinationId, string ns, string payloadUtf8)
    {
        using var ms = new MemoryStream();
        WriteTag(ms, 1, 0); WriteVarint(ms, 0);
        WriteStringField(ms, 2, sourceId);
        WriteStringField(ms, 3, destinationId);
        WriteStringField(ms, 4, ns);
        WriteTag(ms, 5, 0); WriteVarint(ms, 0);
        WriteStringField(ms, 6, payloadUtf8);
        return ms.ToArray();
    }

    private static (string? Namespace, string? PayloadUtf8) DecodeCastMessage(byte[] data)
    {
        string? ns = null;
        string? payload = null;
        int pos = 0;

        while (pos < data.Length)
        {
            ulong tag = ReadVarint(data, ref pos);
            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0) ReadVarint(data, ref pos);
            else if (wireType == 2)
            {
                int len = (int)ReadVarint(data, ref pos);
                if (len < 0 || pos + len > data.Length) break;
                if (fieldNumber == 4) ns = Encoding.UTF8.GetString(data, pos, len);
                else if (fieldNumber == 6) payload = Encoding.UTF8.GetString(data, pos, len);
                pos += len;
            }
            else if (wireType == 1) pos += 8;
            else if (wireType == 5) pos += 4;
            else break;
        }

        return (ns, payload);
    }

    private static void WriteTag(Stream s, int fieldNumber, int wireType) => WriteVarint(s, (ulong)((fieldNumber << 3) | wireType));

    private static void WriteStringField(Stream s, int fieldNumber, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteTag(s, fieldNumber, 2);
        WriteVarint(s, (ulong)bytes.Length);
        s.Write(bytes);
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private static ulong ReadVarint(byte[] data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < data.Length && shift < 64)
        {
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        return result;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(readTotal, count - readTotal), ct);
            if (n <= 0) return false;
            readTotal += n;
        }
        return true;
    }

    private int NextReqId() => Interlocked.Increment(ref _requestId);

    private static void Log(string message)
    {
        System.Diagnostics.Debug.WriteLine($"[Cast] {message}");
#if DEBUG
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ytm_cast_log.txt");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
        }
        catch { }
#endif
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { DisconnectAsync().Wait(400); } catch { }
        _loungeHttp.Dispose();
        _loungeStreamHttp.Dispose();
        _lanHttp.Dispose();
        _sendLock.Dispose();
        _loungePostLock.Dispose();
    }

    #endregion
}
