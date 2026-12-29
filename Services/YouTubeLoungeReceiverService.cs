using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Melodium.Models;

namespace Melodium.Services;

public enum LoungePairingTarget
{
    YouTubeMusic = 0,
    YouTube = 1
}

/// <summary>
/// Implementace přijímače YouTube Lounge (LOUNGE_SCREEN) + lokálního SSDP/DIAL serveru.
/// Udržuje dvě paralelní relace stejně jako referenční yt-cast-receiver:
///   1) YouTube Music (theme="m")
///   2) YouTube (theme="cl")
/// Používá oficiální identifikátor app="lb-v4" + device_id + qr=1 + deviceInfo, takže YouTube backend
/// vrací clientName="tvhtml5", deviceId a mdxDiscoveryIds a mobilní aplikace YouTube Music i YouTube
/// přijmou 12místný párovací kód TV i automatické párování přes Wi-Fi (DIAL register_pairing_code).
/// </summary>
public sealed class YouTubeLoungeReceiverService : IDisposable
{
    private const string LoungeBase = "https://www.youtube.com/api/lounge";
    // Jediný identifikátor aplikace, pro který YouTube get_screen vrací clientName="tvhtml5" místo "unknown"
    private const string LoungeAppName = "lb-v4";
    private const string ChromeUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/135.0.0.0 Safari/537.36";

    private readonly LoungeSession _ytMusicSession;
    private readonly LoungeSession _ytSession;
    private LoungeSession? _activeSession;

    private CancellationTokenSource? _cts;
    private TcpListener? _dialHttpListener;
    private int _dialHttpPort;
    private string _dialUuid = string.Empty;
    private string _dialPid = string.Empty;
    private bool _disposed;
    private readonly SemaphoreSlim _dialConnLimit = new(16, 16);
    private readonly SemaphoreSlim _pairingConfirmLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTime> _approvedDialIpsUtc = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _rejectedDialIpsUtc = new(StringComparer.Ordinal);

    // Poslední známý stav přehrávače pro odpověď na getNowPlaying / getVolume / synchronizaci
    private SongModel? _lastSong;
    private bool _lastIsPlaying;
    private double _lastPosition;
    private double _lastDuration;
    private int _lastVolumePercent = 50;
    private string? _lastListId;
    private int _lastCurrentIndex;
    private string _lastCpn = PlaybackTelemetryService.GenerateCpn();

    private LoungePairingTarget _selectedPairingTarget = LoungePairingTarget.YouTubeMusic;

    public bool IsRunning { get; private set; }
    public string ScreenName { get; set; } = "Melodium";

    /// <summary>
    /// Bezpečnostní potvrzení uživatelem před povolením automatického DIAL párování ze sítě (remoteIp, appDisplayName).
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmDialPairingAsync { get; set; }

    public LoungePairingTarget SelectedPairingTarget
    {
        get => _selectedPairingTarget;
        set
        {
            if (_selectedPairingTarget == value) return;
            _selectedPairingTarget = value;
            StatusChanged?.Invoke();
        }
    }

    public string? YouTubeMusicPairingCode => _ytMusicSession.PairingCode;
    public string? YouTubePairingCode => _ytSession.PairingCode;

    public string? PairingCode => SelectedPairingTarget == LoungePairingTarget.YouTube
        ? _ytSession.PairingCode
        : _ytMusicSession.PairingCode;

    public string? ConnectedRemoteName { get; private set; }
    public string StatusText { get; private set; } = "Vypnuto";

    public event Action<LoungeRemoteCommand>? CommandReceived;
    public event Action? StatusChanged;

    public YouTubeLoungeReceiverService()
    {
        _ytMusicSession = new LoungeSession(this, clientKey: "YTMUSIC", displayName: "YouTube Music", theme: "m");
        _ytSession = new LoungeSession(this, clientKey: "YT", displayName: "YouTube", theme: "cl");
        _activeSession = _ytMusicSession;
    }

    public async Task<bool> StartAsync()
    {
        if (IsRunning) return true;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        EnsureDialIdentity();

        StatusText = "Připojuji přijímač YouTube Music & YouTube...";
        StatusChanged?.Invoke();

        try
        {
            // KRITICKÉ: IsRunning musí být true PŘED spuštěním relací, jinak by jejich ListenLoopAsync okamžitě skončil
            IsRunning = true;

            var ytmTask = _ytMusicSession.StartAsync(ct);
            var ytTask = _ytSession.StartAsync(ct);
            var results = await Task.WhenAll(ytmTask, ytTask);

            if (!results[0] && !results[1])
            {
                IsRunning = false;
                StatusText = "Nepodařilo se zaregistrovat zařízení u YouTube.";
                StatusChanged?.Invoke();
                return false;
            }

            // Spustit lokální SSDP/DIAL inzerování pro automatické nalezení z telefonu na Wi-Fi
            StartDialDiscovery(ct);

            RefreshStatusText();
            StatusChanged?.Invoke();

            _ = AutoRefreshPairingCodeLoopAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            Log($"[LoungeReceiver] StartAsync chyba: {ex.Message}");
            StatusText = $"Chyba přijímače: {ex.Message}";
            IsRunning = false;
            StatusChanged?.Invoke();
            return false;
        }
    }

    public void Stop()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _dialHttpListener?.Stop(); } catch { }
        _dialHttpListener = null;
        _cts = null;

        _ytMusicSession.Stop();
        _ytSession.Stop();

        ConnectedRemoteName = null;
        StatusText = "Vypnuto";
        StatusChanged?.Invoke();
    }

    public async Task<string?> RefreshPairingCodeAsync()
    {
        if (!IsRunning)
        {
            await StartAsync();
            return PairingCode;
        }

        try
        {
            var ct = _cts?.Token ?? CancellationToken.None;
            await Task.WhenAll(
                _ytMusicSession.RefreshPairingCodeAsync(ct),
                _ytSession.RefreshPairingCodeAsync(ct));
            StatusChanged?.Invoke();
            return PairingCode;
        }
        catch (Exception ex)
        {
            Log($"[LoungeReceiver] RefreshPairingCode chyba: {ex.Message}");
            return null;
        }
    }

    public void UpdateLocalState(
        SongModel? song,
        bool isPlaying,
        double positionSeconds,
        double durationSeconds,
        int volumePercent,
        bool pushImmediately = false,
        string? listId = null,
        int? currentIndex = null)
    {
        bool songChanged = _lastSong?.VideoId != song?.VideoId;
        bool stateChanged = _lastIsPlaying != isPlaying;
        bool volChanged = Math.Abs(_lastVolumePercent - volumePercent) >= 2;
        bool durNewlyKnown = _lastDuration <= 0 && durationSeconds > 0;

        if (songChanged) _lastCpn = PlaybackTelemetryService.GenerateCpn();

        _lastSong = song;
        _lastIsPlaying = isPlaying;
        _lastPosition = positionSeconds;
        if (durationSeconds > 0 || songChanged) _lastDuration = durationSeconds;
        _lastVolumePercent = Math.Clamp(volumePercent, 0, 100);
        if (listId != null) _lastListId = listId;
        if (currentIndex.HasValue && currentIndex.Value >= 0) _lastCurrentIndex = currentIndex.Value;

        if (!IsRunning) return;
        if (!(pushImmediately || songChanged || stateChanged || volChanged || durNewlyKnown)) return;

        var target = _activeSession;
        if (target != null && target.IsBound && !string.IsNullOrWhiteSpace(target.ConnectedRemoteName))
        {
            _ = target.SendCurrentStateAsync();
        }
    }

    private async Task AutoRefreshPairingCodeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsRunning)
        {
            try
            {
                // Párovací kódy TV mají platnost ~5 minut; automaticky obnovujeme nevyužité kódy
                await Task.Delay(TimeSpan.FromMinutes(4.5), ct);
                if (!IsRunning || ct.IsCancellationRequested) break;

                var tasks = new List<Task>();
                if (string.IsNullOrWhiteSpace(_ytMusicSession.ConnectedRemoteName))
                {
                    tasks.Add(_ytMusicSession.RefreshPairingCodeAsync(ct));
                }
                if (string.IsNullOrWhiteSpace(_ytSession.ConnectedRemoteName))
                {
                    tasks.Add(_ytSession.RefreshPairingCodeAsync(ct));
                }

                if (tasks.Count > 0)
                {
                    await Task.WhenAll(tasks);
                    StatusChanged?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    private void OnSessionRemoteConnected(LoungeSession session, string? remoteName)
    {
        _activeSession = session;
        ConnectedRemoteName = string.IsNullOrWhiteSpace(remoteName)
            ? session.DisplayName
            : $"{remoteName} ({session.DisplayName})";
        RefreshStatusText();
        StatusChanged?.Invoke();
        _ = session.SendCurrentStateAsync();
    }

    private void OnSessionRemoteDisconnected(LoungeSession session)
    {
        if (_activeSession == session)
        {
            var other = session == _ytMusicSession ? _ytSession : _ytMusicSession;
            if (!string.IsNullOrWhiteSpace(other.ConnectedRemoteName))
            {
                _activeSession = other;
                ConnectedRemoteName = $"{other.ConnectedRemoteName} ({other.DisplayName})";
            }
            else
            {
                ConnectedRemoteName = null;
            }
        }
        RefreshStatusText();
        StatusChanged?.Invoke();
    }

    private void OnSessionCommand(LoungeSession session, LoungeRemoteCommand cmd)
    {
        _activeSession = session;
        CommandReceived?.Invoke(cmd);
    }

    private void RefreshStatusText()
    {
        if (!IsRunning)
        {
            StatusText = "Vypnuto";
            return;
        }

        StatusText = string.IsNullOrWhiteSpace(ConnectedRemoteName)
            ? "Připraveno k propojení z telefonu (YouTube Music i YouTube)"
            : $"Ovládáno z: {ConnectedRemoteName}";
    }

    private void EnsureDialIdentity()
    {
        _dialUuid = Preferences.Default.Get<string?>("LoungeDialUuid", null) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_dialUuid))
        {
            _dialUuid = Guid.NewGuid().ToString();
            Preferences.Default.Set("LoungeDialUuid", _dialUuid);
        }

        _dialPid = Preferences.Default.Get<string?>("LoungeDialPid", null) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_dialPid))
        {
            _dialPid = Guid.NewGuid().ToString("N").Substring(0, 12);
            Preferences.Default.Set("LoungeDialPid", _dialPid);
        }
    }

    #region Lokální SSDP / DIAL server (pro automatické nalezení na Wi-Fi + register_pairing_code)

    private void StartDialDiscovery(CancellationToken ct)
    {
        try
        {
            _dialHttpListener?.Stop();
            _dialHttpListener = new TcpListener(IPAddress.Any, 0);
            _dialHttpListener.Start();
            _dialHttpPort = ((IPEndPoint)_dialHttpListener.LocalEndpoint).Port;

            _ = DialHttpLoopAsync(ct);
            _ = SsdpResponderLoopAsync(ct);
            Log($"[DIAL] Lokální DIAL server spuštěn na portu {_dialHttpPort}");
        }
        catch (Exception ex)
        {
            Log($"[DIAL] Nepodařilo se spustit DIAL (párování přes TV kód funguje dále): {ex.Message}");
        }
    }

    private async Task DialHttpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _dialHttpListener != null)
        {
            try
            {
                var client = await _dialHttpListener.AcceptTcpClientAsync(ct);
                if (!_dialConnLimit.Wait(0))
                {
                    try { client.Dispose(); } catch { }
                    continue;
                }
                _ = HandleDialHttpClientWithReleaseAsync(client, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { try { await Task.Delay(200, ct); } catch { break; } }
        }
    }

    private async Task HandleDialHttpClientWithReleaseAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            await HandleDialHttpClientAsync(client, ct);
        }
        catch { }
        finally
        {
            _dialConnLimit.Release();
        }
    }

    private async Task HandleDialHttpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var remoteAddr = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remoteAddr != null && remoteAddr.IsIPv4MappedToIPv6) remoteAddr = remoteAddr.MapToIPv4();
                if (remoteAddr == null || (!SecurityValidators.IsPrivateLanIpv4(remoteAddr) && !IPAddress.IsLoopback(remoteAddr)))
                {
                    return;
                }

                using var stream = client.GetStream();
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(5));

                var (method, path, bodyText, hasOriginHeader) = await ReadHttpRequestAsync(stream, readCts.Token);
                if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(path)) return;

                string remoteIp = remoteAddr.ToString();
                string lanIp = LocalCastMediaServer.GetBestLanIpv4(remoteIp);
                string baseUrl = $"http://{lanIp}:{_dialHttpPort}";
                string appsUrl = $"{baseUrl}/apps/";

                if (path.Equals("/ssdp/device-desc.xml", StringComparison.OrdinalIgnoreCase))
                {
                    if (method != "GET")
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                        return;
                    }

                    string escapedName = System.Security.SecurityElement.Escape(ScreenName) ?? "Melodium";
                    string xml =
                        "<?xml version=\"1.0\"?>\r\n" +
                        "<root xmlns=\"urn:schemas-upnp-org:device-1-0\">\r\n" +
                        "  <specVersion><major>1</major><minor>0</minor></specVersion>\r\n" +
                        $"  <URLBase>{baseUrl}</URLBase>\r\n" +
                        "  <device>\r\n" +
                        "    <deviceType>urn:dial-multiscreen-org:device:dial:1</deviceType>\r\n" +
                        $"    <friendlyName>{escapedName}</friendlyName>\r\n" +
                        "    <manufacturer>Generic</manufacturer>\r\n" +
                        "    <modelName>SmartTV</modelName>\r\n" +
                        $"    <UDN>uuid:{_dialUuid}</UDN>\r\n" +
                        "    <serviceList>\r\n" +
                        "      <service>\r\n" +
                        "        <serviceType>urn:dial-multiscreen-org:service:dial:1</serviceType>\r\n" +
                        "        <serviceId>urn:dial-multiscreen-org:serviceId:dial</serviceId>\r\n" +
                        "        <controlURL>/ssdp/notfound</controlURL>\r\n" +
                        "        <eventSubURL>/ssdp/notfound</eventSubURL>\r\n" +
                        "        <SCPDURL>/ssdp/notfound</SCPDURL>\r\n" +
                        "      </service>\r\n" +
                        "    </serviceList>\r\n" +
                        "  </device>\r\n" +
                        "</root>";
                    var body = Encoding.UTF8.GetBytes(xml);
                    string header =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/xml; charset=utf-8\r\n" +
                        $"Application-URL: {appsUrl}\r\n" +
                        $"Content-Length: {body.Length}\r\n" +
                        "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
                    await stream.WriteAsync(body, ct);
                }
                else if (path.StartsWith("/apps/YouTube", StringComparison.OrdinalIgnoreCase))
                {
                    // Zablokovat cross-origin požadavky z webových prohlížečů (nativní mobilní aplikace DIAL neposílají Origin/OPTIONS)
                    if (method == "OPTIONS" || hasOriginHeader)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                        return;
                    }

                    if (method == "POST")
                    {
                        var launchParams = ParseQueryString(bodyText);
                        launchParams.TryGetValue("pairingCode", out string? dialPairingCode);
                        launchParams.TryGetValue("theme", out string? dialTheme);

                        if (!string.IsNullOrWhiteSpace(dialPairingCode) && dialPairingCode.Length <= 128)
                        {
                            var targetSession = string.Equals(dialTheme, "m", StringComparison.OrdinalIgnoreCase)
                                ? _ytMusicSession
                                : _ytSession;

                            bool approved = await AuthorizeDialPairingAsync(remoteIp, targetSession.DisplayName, ct);
                            if (!approved)
                            {
                                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                                return;
                            }

                            _activeSession = targetSession;
                            _ = targetSession.RegisterPairingCodeAsync(dialPairingCode, ct);
                        }

                        string resp =
                            "HTTP/1.1 200 OK\r\n" +
                            $"Location: {appsUrl}YouTube/{_dialPid}\r\n" +
                            "Content-Length: 0\r\n" +
                            "Connection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
                    }
                    else if (method == "GET")
                    {
                        string xml =
                            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
                            "<service xmlns=\"urn:dial-multiscreen-org:schemas:dial\" dialVer=\"1.7\">\r\n" +
                            "  <name>YouTube</name>\r\n" +
                            "  <options allowStop=\"false\"/>\r\n" +
                            "  <state>running</state>\r\n" +
                            $"  <link rel=\"run\" href=\"{_dialPid}\"/>\r\n" +
                            "</service>";
                        var body = Encoding.UTF8.GetBytes(xml);
                        string header =
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/xml; charset=utf-8\r\n" +
                            $"Content-Length: {body.Length}\r\n" +
                            "Connection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
                        await stream.WriteAsync(body, ct);
                    }
                    else
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                    }
                }
                else
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
                }
                await stream.FlushAsync(ct);
            }
            catch { }
        }
    }

    private async Task<bool> AuthorizeDialPairingAsync(string remoteIp, string appDisplayName, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        // Již schválená IP v rámci aktivní relace (platnost 4 hodiny)
        if (_approvedDialIpsUtc.TryGetValue(remoteIp, out var approvedUntil) && approvedUntil > now)
        {
            return true;
        }

        // Ochrana proti spamování potvrzovacího dialogu z odmítnuté IP
        if (_rejectedDialIpsUtc.TryGetValue(remoteIp, out var rejectedUntil) && rejectedUntil > now)
        {
            return false;
        }

        var handler = ConfirmDialPairingAsync;
        if (handler == null)
        {
            return false;
        }

        await _pairingConfirmLock.WaitAsync(ct);
        try
        {
            now = DateTime.UtcNow;
            if (_approvedDialIpsUtc.TryGetValue(remoteIp, out approvedUntil) && approvedUntil > now)
                return true;
            if (_rejectedDialIpsUtc.TryGetValue(remoteIp, out rejectedUntil) && rejectedUntil > now)
                return false;

            bool allowed = false;
            try
            {
                var confirmTask = handler(remoteIp, appDisplayName);
                var finished = await Task.WhenAny(confirmTask, Task.Delay(TimeSpan.FromSeconds(30), ct));
                if (finished == confirmTask)
                {
                    allowed = await confirmTask;
                }
            }
            catch
            {
                allowed = false;
            }

            if (allowed)
            {
                _approvedDialIpsUtc[remoteIp] = DateTime.UtcNow.AddHours(4);
                _rejectedDialIpsUtc.TryRemove(remoteIp, out _);
            }
            else
            {
                _rejectedDialIpsUtc[remoteIp] = DateTime.UtcNow.AddSeconds(30);
            }

            return allowed;
        }
        finally
        {
            _pairingConfirmLock.Release();
        }
    }

    private static async Task<(string Method, string Path, string Body, bool HasOriginHeader)> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int headerEnd = -1;
        int contentLength = 0;

        while (true)
        {
            int n = await stream.ReadAsync(buf, 0, buf.Length, ct);
            if (n <= 0) break;
            ms.Write(buf, 0, n);

            if (headerEnd < 0)
            {
                var current = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                int idx = current.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    headerEnd = idx + 4;
                    var headerText = current.Substring(0, idx);
                    foreach (var line in headerText.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(line.Substring("Content-Length:".Length).Trim(), out int cl))
                        {
                            contentLength = Math.Clamp(cl, 0, 65536);
                            break;
                        }
                    }
                }
            }

            if (headerEnd >= 0 && ms.Length >= headerEnd + contentLength)
            {
                break;
            }
            if (ms.Length > 65536) break;
        }

        if (ms.Length == 0) return ("", "", "", false);

        string rawHeaders = headerEnd >= 0
            ? Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd - 4)
            : Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);

        var headerLines = rawHeaders.Split("\r\n");
        string firstLine = headerLines[0];
        var parts = firstLine.Split(' ');
        if (parts.Length < 2) return ("", "", "", false);

        bool hasOrigin = headerLines.Skip(1).Any(l => l.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase));

        string body = string.Empty;
        if (headerEnd >= 0 && ms.Length > headerEnd)
        {
            int bodyLen = (int)Math.Min(ms.Length - headerEnd, contentLength > 0 ? contentLength : ms.Length - headerEnd);
            body = Encoding.UTF8.GetString(ms.GetBuffer(), headerEnd, bodyLen);
        }

        return (parts[0].ToUpperInvariant(), parts[1], body, hasOrigin);
    }

    private static Dictionary<string, string> ParseQueryString(string raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return result;

        foreach (var pair in raw.Trim().TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string key = Uri.UnescapeDataString(pair.Substring(0, eq).Replace('+', ' '));
            string val = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
            result[key] = val;
        }
        return result;
    }

    private async Task SsdpResponderLoopAsync(CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 1900));
            udp.JoinMulticastGroup(IPAddress.Parse("239.255.255.250"));

            // Po spuštění odešleme ssdp:alive oznámení do lokální sítě
            await SendSsdpAliveAsync(udp);

            while (!ct.IsCancellationRequested && IsRunning)
            {
                UdpReceiveResult res;
                try
                {
                    res = await udp.ReceiveAsync(ct);
                }
                catch (OperationCanceledException) { break; }
                catch { break; }

                string msg = Encoding.ASCII.GetString(res.Buffer);
                if (!msg.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase)) continue;

                string? matchedSt = null;
                if (msg.Contains("urn:dial-multiscreen-org:service:dial:1", StringComparison.OrdinalIgnoreCase))
                    matchedSt = "urn:dial-multiscreen-org:service:dial:1";
                else if (msg.Contains("urn:dial-multiscreen-org:device:dial:1", StringComparison.OrdinalIgnoreCase))
                    matchedSt = "urn:dial-multiscreen-org:device:dial:1";
                else if (msg.Contains("upnp:rootdevice", StringComparison.OrdinalIgnoreCase))
                    matchedSt = "upnp:rootdevice";
                else if (msg.Contains("ssdp:all", StringComparison.OrdinalIgnoreCase))
                    matchedSt = "urn:dial-multiscreen-org:service:dial:1";

                if (matchedSt == null) continue;

                string lanIp = LocalCastMediaServer.GetBestLanIpv4(res.RemoteEndPoint.Address.ToString());
                string reply =
                    "HTTP/1.1 200 OK\r\n" +
                    "CACHE-CONTROL: max-age=1800\r\n" +
                    "EXT:\r\n" +
                    $"LOCATION: http://{lanIp}:{_dialHttpPort}/ssdp/device-desc.xml\r\n" +
                    "SERVER: Windows/11 UPnP/1.1 Melodium/2.0\r\n" +
                    $"ST: {matchedSt}\r\n" +
                    $"USN: uuid:{_dialUuid}::{matchedSt}\r\n" +
                    "BOOTID.UPNP.ORG: 1\r\n" +
                    "CONFIGID.UPNP.ORG: 1\r\n\r\n";

                var bytes = Encoding.ASCII.GetBytes(reply);
                await udp.SendAsync(bytes, bytes.Length, res.RemoteEndPoint);
            }
        }
        catch { }
    }

    private async Task SendSsdpAliveAsync(UdpClient udp)
    {
        try
        {
            string lanIp = LocalCastMediaServer.GetBestLanIpv4();
            var multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
            string[] nts = { "urn:dial-multiscreen-org:service:dial:1", "urn:dial-multiscreen-org:device:dial:1" };
            foreach (var nt in nts)
            {
                string notify =
                    "NOTIFY * HTTP/1.1\r\n" +
                    "HOST: 239.255.255.250:1900\r\n" +
                    "CACHE-CONTROL: max-age=1800\r\n" +
                    $"LOCATION: http://{lanIp}:{_dialHttpPort}/ssdp/device-desc.xml\r\n" +
                    $"NT: {nt}\r\n" +
                    "NTS: ssdp:alive\r\n" +
                    "SERVER: Windows/11 UPnP/1.1 Melodium/2.0\r\n" +
                    $"USN: uuid:{_dialUuid}::{nt}\r\n\r\n";
                var bytes = Encoding.ASCII.GetBytes(notify);
                await udp.SendAsync(bytes, bytes.Length, multicast);
            }
        }
        catch { }
    }

    #endregion

    private static string FormatPairingCode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;

        // Podpora jak prostých číslic ("836172621048"), tak případného JSON tvaru ({"code":"..."})
        var jsonMatch = Regex.Match(raw, @"""code""\s*:\s*""?(\d+)""?");
        string source = jsonMatch.Success ? jsonMatch.Groups[1].Value : raw;

        var digits = new string(source.Where(char.IsDigit).ToArray());
        if (digits.Length == 12)
        {
            return $"{digits.Substring(0, 3)} {digits.Substring(3, 3)} {digits.Substring(6, 3)} {digits.Substring(9, 3)}";
        }
        return digits.Length > 0 ? digits : raw.Trim();
    }

    private static void Log(string message)
    {
        System.Diagnostics.Debug.WriteLine($"[Lounge] {message}");
#if DEBUG
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ytm_lounge_log.txt");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
        }
        catch { }
#endif
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _ytMusicSession.Dispose();
        _ytSession.Dispose();
        _dialConnLimit.Dispose();
        _pairingConfirmLock.Dispose();
    }

    /// <summary>
    /// Jedna nezávislá YouTube Lounge relace (buď theme="m" pro YouTube Music, nebo theme="cl" pro YouTube).
    /// Každá relace má vlastní CookieContainer, screen_id, device_id, SID a long-poll bc/bind spojení.
    /// </summary>
    private sealed class LoungeSession : IDisposable
    {
        private static readonly string DeviceInfoJson = JsonSerializer.Serialize(new
        {
            brand = "Generic",
            model = "SmartTV",
            year = 0,
            os = "Windows",
            osVersion = "10.0",
            chipset = "",
            clientName = "TVHTML5",
            dialAdditionalDataSupportLevel = "unsupported",
            mdxDialServerType = "MDX_DIAL_SERVER_TYPE_UNKNOWN"
        });

        private readonly YouTubeLoungeReceiverService _owner;
        private readonly CookieContainer _sharedCookies = new();
        private readonly HttpClient _http;
        private readonly HttpClient _streamHttp;
        private readonly SemaphoreSlim _postLock = new(1, 1);

        private string? _screenId;
        private string? _deviceId;
        private string? _loungeToken;
        private string? _sid;
        private string? _gsessionId;
        private long _lastAid;
        private int _rid;
        private int _ofs;

        public string ClientKey { get; }
        public string DisplayName { get; }
        public string Theme { get; }
        public string? PairingCode { get; private set; }
        public string? ConnectedRemoteName { get; private set; }
        public bool IsBound => !string.IsNullOrEmpty(_sid) && !string.IsNullOrEmpty(_gsessionId);

        public LoungeSession(YouTubeLoungeReceiverService owner, string clientKey, string displayName, string theme)
        {
            _owner = owner;
            ClientKey = clientKey;
            DisplayName = displayName;
            Theme = theme;
            _rid = Random.Shared.Next(41000, 49999);

            // KRITICKÉ: POST i GET long-poll bc/bind jedné relace musí sdílet jeden CookieContainer
            var postHandler = new SocketsHttpHandler
            {
                CookieContainer = _sharedCookies,
                UseCookies = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(postHandler) { Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.youtube.com");

            var streamHandler = new SocketsHttpHandler
            {
                CookieContainer = _sharedCookies,
                UseCookies = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(15)
            };
            _streamHttp = new HttpClient(streamHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _streamHttp.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChromeUserAgent);
            _streamHttp.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.youtube.com");
        }

        public async Task<bool> StartAsync(CancellationToken ct)
        {
            if (!await EnsureCredentialsAsync(ct))
            {
                Log($"[LoungeReceiver][{ClientKey}] Nepodařilo se získat screen_id/loungeToken.");
                return false;
            }

            bool bound = await PerformInitialBindAsync(ct);
            if (!bound)
            {
                Log($"[LoungeReceiver][{ClientKey}] Počáteční bind neuspěl, bude se opakovat na pozadí.");
            }

            await RequestNewPairingCodeInternalAsync(ct);

            _ = ListenLoopAsync(ct, alreadyBound: bound);
            return true;
        }

        public void Stop()
        {
            _sid = null;
            _gsessionId = null;
            ConnectedRemoteName = null;
            PairingCode = null;
        }

        public async Task RefreshPairingCodeAsync(CancellationToken ct)
        {
            if (string.IsNullOrEmpty(_loungeToken))
            {
                await EnsureCredentialsAsync(ct);
            }
            await RequestNewPairingCodeInternalAsync(ct);
        }

        public async Task<bool> RegisterPairingCodeAsync(string senderPairingCode, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(senderPairingCode)) return false;
            if (string.IsNullOrWhiteSpace(_screenId) || string.IsNullOrWhiteSpace(_deviceId))
            {
                if (!await EnsureCredentialsAsync(ct)) return false;
            }

            try
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["access_type"] = "permanent",
                    ["app"] = LoungeAppName,
                    ["pairing_code"] = senderPairingCode,
                    ["screen_id"] = _screenId!,
                    ["screen_name"] = _owner.ScreenName,
                    ["device_id"] = _deviceId!
                });
                using var resp = await _http.PostAsync($"{LoungeBase}/pairing/register_pairing_code", form, ct);
                Log($"[LoungeReceiver][{ClientKey}] register_pairing_code HTTP {(int)resp.StatusCode}");
                return resp.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Log($"[LoungeReceiver][{ClientKey}] register_pairing_code chyba: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> EnsureCredentialsAsync(CancellationToken ct)
        {
            string devKey = $"LoungeDeviceId_{Theme}";
            string scrKey = $"LoungeScreenId_{Theme}";

            _deviceId = Preferences.Default.Get<string?>(devKey, null);
            if (string.IsNullOrWhiteSpace(_deviceId))
            {
                _deviceId = Guid.NewGuid().ToString();
                Preferences.Default.Set(devKey, _deviceId);
            }

            _screenId = Preferences.Default.Get<string?>(scrKey, null);
            if (string.IsNullOrWhiteSpace(_screenId))
            {
                _screenId = await GenerateNewScreenIdAsync(ct);
                if (string.IsNullOrWhiteSpace(_screenId)) return false;
                Preferences.Default.Set(scrKey, _screenId);
                Log($"[LoungeReceiver][{ClientKey}] Vygenerováno nové screen_id.");
            }

            _loungeToken = await FetchLoungeTokenAsync(_screenId, ct);
            if (string.IsNullOrWhiteSpace(_loungeToken))
            {
                // Uložené screen_id už nemusí být platné – vygeneruj nové
                _screenId = await GenerateNewScreenIdAsync(ct);
                if (string.IsNullOrWhiteSpace(_screenId)) return false;
                Preferences.Default.Set(scrKey, _screenId);
                _loungeToken = await FetchLoungeTokenAsync(_screenId, ct);
            }

            return !string.IsNullOrWhiteSpace(_loungeToken);
        }

        private async Task<string?> GenerateNewScreenIdAsync(CancellationToken ct)
        {
            using var resp = await _http.GetAsync($"{LoungeBase}/pairing/generate_screen_id", ct);
            if (!resp.IsSuccessStatusCode) return null;
            string sid = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            return string.IsNullOrWhiteSpace(sid) ? null : sid;
        }

        private async Task<string?> FetchLoungeTokenAsync(string screenId, CancellationToken ct)
        {
            using var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["screen_ids"] = screenId
            });
            using var tokenResp = await _http.PostAsync($"{LoungeBase}/pairing/get_lounge_token_batch", tokenForm, ct);
            if (!tokenResp.IsSuccessStatusCode) return null;

            var tokenJson = JsonNode.Parse(await tokenResp.Content.ReadAsStringAsync(ct));
            return tokenJson?["screens"]?[0]?["loungeToken"]?.ToString();
        }

        private async Task RequestNewPairingCodeInternalAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_screenId) || string.IsNullOrWhiteSpace(_loungeToken) || string.IsNullOrWhiteSpace(_deviceId))
                return;

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["access_type"] = "permanent",
                ["app"] = LoungeAppName,
                ["lounge_token"] = _loungeToken,
                ["screen_id"] = _screenId,
                ["screen_name"] = _owner.ScreenName,
                ["device_id"] = _deviceId,
                ["qr"] = "1"
            });

            using var resp = await _http.PostAsync($"{LoungeBase}/pairing/get_pairing_code?ctx=pair", form, ct);
            if (resp.IsSuccessStatusCode)
            {
                string raw = (await resp.Content.ReadAsStringAsync(ct)).Trim();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    PairingCode = FormatPairingCode(raw);
                    Log($"[LoungeReceiver][{ClientKey}] Párovací kód TV obnoven (theme={Theme}).");
                }
            }
            else
            {
                Log($"[LoungeReceiver][{ClientKey}] get_pairing_code HTTP {(int)resp.StatusCode}");
            }
        }

        private async Task<bool> PerformInitialBindAsync(CancellationToken ct)
        {
            _sid = null;
            _gsessionId = null;
            _rid = Random.Shared.Next(41000, 49999);
            _ofs = 0;
            _lastAid = 0;

            string initUrl = BuildBindUrl(BindRequestType.InitSession);
            using var initResp = await _http.PostAsync(initUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["count"] = "0"
            }), ct);

            if (initResp.StatusCode == HttpStatusCode.Unauthorized || initResp.StatusCode == HttpStatusCode.Forbidden)
            {
                _loungeToken = null;
                Log($"[LoungeReceiver][{ClientKey}] Init bind auth error HTTP {(int)initResp.StatusCode}");
                return false;
            }

            if (!initResp.IsSuccessStatusCode)
            {
                Log($"[LoungeReceiver][{ClientKey}] Init bind HTTP {(int)initResp.StatusCode}");
                return false;
            }

            string initBody = await initResp.Content.ReadAsStringAsync(ct);
            ParseBindPayload(initBody);

            if (string.IsNullOrEmpty(_sid) || string.IsNullOrEmpty(_gsessionId))
            {
                Log($"[LoungeReceiver][{ClientKey}] Init bind neobsahoval SID/gsessionid (len={initBody.Length})");
                return false;
            }

            Log($"[LoungeReceiver][{ClientKey}] Bind OK (theme={Theme}, AID={_lastAid})");
            return true;
        }

        private async Task ListenLoopAsync(CancellationToken ct, bool alreadyBound)
        {
            int backoffMs = 2000;
            bool needInitBind = !alreadyBound;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (string.IsNullOrEmpty(_loungeToken))
                    {
                        if (!await EnsureCredentialsAsync(ct))
                        {
                            await Task.Delay(5000, ct);
                            continue;
                        }
                        await RequestNewPairingCodeInternalAsync(ct);
                        _owner.StatusChanged?.Invoke();
                        needInitBind = true;
                    }

                    if (needInitBind || string.IsNullOrEmpty(_sid) || string.IsNullOrEmpty(_gsessionId))
                    {
                        if (!await PerformInitialBindAsync(ct))
                        {
                            await Task.Delay(backoffMs, ct);
                            backoffMs = Math.Min(backoffMs * 2, 15000);
                            continue;
                        }
                        backoffMs = 2000;
                        needInitBind = false;
                    }

                    while (!ct.IsCancellationRequested && !string.IsNullOrEmpty(_sid))
                    {
                        string pollUrl = BuildBindUrl(BindRequestType.RpcStream);
                        using var req = new HttpRequestMessage(HttpMethod.Get, pollUrl);
                        using var streamResp = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

                        if (streamResp.StatusCode == HttpStatusCode.BadRequest ||
                            streamResp.StatusCode == HttpStatusCode.Gone ||
                            streamResp.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            string errBody = "";
                            try { errBody = await streamResp.Content.ReadAsStringAsync(ct); } catch { }
                            Log($"[LoungeReceiver][{ClientKey}] GET bind ukončen HTTP {(int)streamResp.StatusCode}: {errBody.Replace('\n', ' ').Trim()}");

                            _sid = null;
                            _gsessionId = null;
                            needInitBind = true;
                            if (streamResp.StatusCode == HttpStatusCode.Unauthorized) _loungeToken = null;

                            await Task.Delay(backoffMs, ct);
                            backoffMs = Math.Min(backoffMs * 2, 15000);
                            break;
                        }

                        if (!streamResp.IsSuccessStatusCode)
                        {
                            Log($"[LoungeReceiver][{ClientKey}] GET bind nečekaný stav HTTP {(int)streamResp.StatusCode}");
                            await Task.Delay(3000, ct);
                            break;
                        }

                        Log($"[LoungeReceiver][{ClientKey}] GET RPC stream otevřen (AID={_lastAid})");
                        backoffMs = 2000;
                        using var stream = await streamResp.Content.ReadAsStreamAsync(ct);
                        using var reader = new StreamReader(stream, Encoding.UTF8);

                        var chunkBuffer = new StringBuilder();
                        int openBrackets = 0;
                        bool inString = false;
                        bool escaped = false;

                        char[] charBuf = new char[2048];
                        while (!ct.IsCancellationRequested)
                        {
                            int read = await reader.ReadAsync(charBuf, 0, charBuf.Length);
                            if (read <= 0) break;

                            for (int i = 0; i < read; i++)
                            {
                                char c = charBuf[i];
                                if (openBrackets == 0)
                                {
                                    if (c == '[')
                                    {
                                        chunkBuffer.Clear();
                                        chunkBuffer.Append(c);
                                        openBrackets = 1;
                                        inString = false;
                                        escaped = false;
                                    }
                                    continue;
                                }

                                chunkBuffer.Append(c);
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
                                            ParseBindPayload(chunkBuffer.ToString());
                                            chunkBuffer.Clear();
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log($"[LoungeReceiver][{ClientKey}] ListenLoop výjimka: {ex.Message}");
                    await Task.Delay(backoffMs, ct);
                    backoffMs = Math.Min(backoffMs * 2, 15000);
                }
            }
        }

        private enum BindRequestType
        {
            InitSession,
            RpcStream,
            SendMessage
        }

        private string BuildBindUrl(BindRequestType type)
        {
            string zx = Guid.NewGuid().ToString("N").Substring(0, 12);
            var sb = new StringBuilder();
            sb.Append($"{LoungeBase}/bc/bind");
            sb.Append("?device=LOUNGE_SCREEN");
            sb.Append("&id=").Append(Uri.EscapeDataString(_deviceId ?? "melodium-pc"));
            sb.Append("&obfuscatedGaiaId=");
            sb.Append("&name=").Append(Uri.EscapeDataString(_owner.ScreenName));
            sb.Append("&app=").Append(LoungeAppName);
            sb.Append("&theme=").Append(Theme);
            sb.Append("&capabilities=dsp%2Cmic%2Cdpa%2Cntb%2Cque%2Cmus");
            sb.Append("&cst=m");
            sb.Append("&mdxVersion=2");
            sb.Append("&loungeIdToken=").Append(Uri.EscapeDataString(_loungeToken ?? ""));
            sb.Append("&VER=8&v=2");
            sb.Append("&zx=").Append(zx);
            sb.Append("&t=1");

            switch (type)
            {
                case BindRequestType.InitSession:
                    sb.Append("&deviceInfo=").Append(Uri.EscapeDataString(DeviceInfoJson));
                    sb.Append("&RID=").Append(Interlocked.Increment(ref _rid));
                    sb.Append("&CVER=1");
                    break;

                case BindRequestType.RpcStream:
                    sb.Append("&RID=rpc&CI=0&TYPE=xmlhttp");
                    if (!string.IsNullOrEmpty(_sid)) sb.Append("&SID=").Append(Uri.EscapeDataString(_sid));
                    if (!string.IsNullOrEmpty(_gsessionId)) sb.Append("&gsessionid=").Append(Uri.EscapeDataString(_gsessionId));
                    sb.Append("&AID=").Append(_lastAid > 0 ? _lastAid : 3);
                    break;

                case BindRequestType.SendMessage:
                    sb.Append("&deviceInfo=").Append(Uri.EscapeDataString(DeviceInfoJson));
                    sb.Append("&RID=").Append(Interlocked.Increment(ref _rid));
                    if (!string.IsNullOrEmpty(_sid)) sb.Append("&SID=").Append(Uri.EscapeDataString(_sid));
                    if (!string.IsNullOrEmpty(_gsessionId)) sb.Append("&gsessionid=").Append(Uri.EscapeDataString(_gsessionId));
                    sb.Append("&AID=").Append(_lastAid > 0 ? _lastAid : 3);
                    break;
            }

            return sb.ToString();
        }

        private void ParseBindPayload(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) return;

            if (string.IsNullOrEmpty(_sid))
            {
                var sidMatch = Regex.Match(payload, @"\[\s*""c""\s*,\s*""([^""]+)""");
                if (sidMatch.Success) _sid = sidMatch.Groups[1].Value;
            }
            if (string.IsNullOrEmpty(_gsessionId))
            {
                var gMatch = Regex.Match(payload, @"\[\s*""S""\s*,\s*""([^""]+)""");
                if (gMatch.Success) _gsessionId = gMatch.Groups[1].Value;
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

                    if (long.TryParse(pair[0]?.ToString(), out long aid) && aid > _lastAid)
                    {
                        _lastAid = aid;
                    }

                    if (pair[1] is not JsonArray cmdArr || cmdArr.Count == 0) continue;
                    string cmdType = cmdArr[0]?.ToString() ?? "";
                    JsonNode? cmdData = cmdArr.Count > 1 ? cmdArr[1] : null;

                    HandleLoungeEvent(cmdType, cmdData);
                }
            }
            catch { }
        }

        private void HandleLoungeEvent(string cmdType, JsonNode? data)
        {
            if (cmdType != "noop" && cmdType != "c" && cmdType != "S")
            {
                Log($"[LoungeReceiver][{ClientKey}] Příchozí událost: {cmdType}");
            }

            switch (cmdType)
            {
                case "c":
                    if (data != null && !string.IsNullOrWhiteSpace(data.ToString()))
                    {
                        _sid = data.ToString();
                    }
                    break;

                case "S":
                    if (data != null && !string.IsNullOrWhiteSpace(data.ToString()))
                    {
                        _gsessionId = data.ToString();
                    }
                    break;

                case "loungeStatus":
                    try
                    {
                        string? devicesStr = data?["devices"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(devicesStr))
                        {
                            var devs = JsonNode.Parse(devicesStr) as JsonArray;
                            var remote = devs?.FirstOrDefault(d => d?["type"]?.ToString() == "REMOTE_CONTROL");
                            if (remote != null)
                            {
                                string? remoteName = remote["name"]?.ToString();
                                string displayRemote = string.IsNullOrWhiteSpace(remoteName) ? "Telefon" : remoteName;
                                ConnectedRemoteName = displayRemote;
                                _owner.OnSessionRemoteConnected(this, displayRemote);
                            }
                            else
                            {
                                ConnectedRemoteName = null;
                                _owner.OnSessionRemoteDisconnected(this);
                            }
                        }
                    }
                    catch { }
                    break;

                case "remoteConnected":
                    {
                        string? name = data?["name"]?.ToString();
                        Log($"[LoungeReceiver][{ClientKey}] Telefon připojen: {name ?? "Neznámé zařízení"}");
                        ConnectedRemoteName = string.IsNullOrWhiteSpace(name) ? "Telefon" : name;
                        _owner.OnSessionRemoteConnected(this, ConnectedRemoteName);
                    }
                    break;

                case "remoteDisconnected":
                    Log($"[LoungeReceiver][{ClientKey}] Telefon odpojen.");
                    ConnectedRemoteName = null;
                    _owner.OnSessionRemoteDisconnected(this);
                    break;

                case "getNowPlaying":
                case "getVolume":
                    _ = SendCurrentStateAsync();
                    if (cmdType == "getNowPlaying")
                    {
                        _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.GetNowPlaying });
                    }
                    break;

                case "setPlaylist":
                case "updatePlaylist":
                    {
                        string? rawVideoId = data?["videoId"]?.ToString();
                        var cmd = new LoungeRemoteCommand
                        {
                            Type = cmdType == "updatePlaylist" ? LoungeCommandType.UpdatePlaylist : LoungeCommandType.SetPlaylist,
                            VideoId = SecurityValidators.IsValidVideoId(rawVideoId) ? rawVideoId : null,
                            PlaylistId = data?["listId"]?.ToString()
                        };

                        string? videoIdsStr = data?["videoIds"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(videoIdsStr))
                        {
                            cmd.VideoIds = videoIdsStr
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                .Where(SecurityValidators.IsValidVideoId)
                                .ToList();
                        }
                        if (int.TryParse(data?["currentIndex"]?.ToString(), out int curIdx))
                        {
                            cmd.CurrentIndex = curIdx;
                        }
                        if (double.TryParse(data?["currentTime"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double curTime))
                        {
                            cmd.SeekSeconds = curTime;
                        }

                        if (!string.IsNullOrWhiteSpace(cmd.PlaylistId))
                        {
                            _owner._lastListId = cmd.PlaylistId;
                        }
                        if (cmd.CurrentIndex >= 0)
                        {
                            _owner._lastCurrentIndex = cmd.CurrentIndex;
                        }

                        if (string.IsNullOrWhiteSpace(cmd.VideoId) && cmd.VideoIds.Count == 0)
                        {
                            break;
                        }

                        Log($"[LoungeReceiver][{ClientKey}] Příkaz {cmdType}: count={cmd.VideoIds.Count}, idx={cmd.CurrentIndex}");
                        _owner.OnSessionCommand(this, cmd);
                    }
                    break;

                case "play":
                    Log($"[LoungeReceiver][{ClientKey}] Příkaz play");
                    _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.Play });
                    break;

                case "pause":
                    Log($"[LoungeReceiver][{ClientKey}] Příkaz pause");
                    _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.Pause });
                    break;

                case "stopVideo":
                    Log($"[LoungeReceiver][{ClientKey}] Příkaz stopVideo");
                    _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.Stop });
                    break;

                case "next":
                    Log($"[LoungeReceiver][{ClientKey}] Příkaz next");
                    _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.Next });
                    break;

                case "previous":
                    Log($"[LoungeReceiver][{ClientKey}] Příkaz previous");
                    _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.Previous });
                    break;

                case "seekTo":
                    if (double.TryParse(data?["newTime"]?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double newTime))
                    {
                        Log($"[LoungeReceiver][{ClientKey}] Příkaz seekTo: {newTime}");
                        _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.SeekTo, SeekSeconds = newTime });
                    }
                    break;

                case "setVolume":
                    if (int.TryParse(data?["volume"]?.ToString(), out int vol))
                    {
                        Log($"[LoungeReceiver][{ClientKey}] Příkaz setVolume: {vol}%");
                        _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.SetVolume, VolumePercent = Math.Clamp(vol, 0, 100) });
                    }
                    break;

                case "addVideo":
                    {
                        string? vid = data?["videoId"]?.ToString();
                        if (SecurityValidators.IsValidVideoId(vid))
                        {
                            Log($"[LoungeReceiver][{ClientKey}] Příkaz addVideo");
                            _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.AddVideo, VideoId = vid });
                        }
                    }
                    break;

                case "removeVideo":
                    {
                        string? vid = data?["videoId"]?.ToString();
                        if (SecurityValidators.IsValidVideoId(vid))
                        {
                            _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.RemoveVideo, VideoId = vid });
                        }
                    }
                    break;

                case "clearPlaylist":
                    _owner.OnSessionCommand(this, new LoungeRemoteCommand { Type = LoungeCommandType.ClearPlaylist });
                    break;
            }
        }

        public async Task SendCurrentStateAsync()
        {
            if (!_owner.IsRunning || string.IsNullOrEmpty(_sid) || string.IsNullOrEmpty(_gsessionId) || string.IsNullOrEmpty(_loungeToken))
                return;

            await _postLock.WaitAsync();
            try
            {
                var song = _owner._lastSong;
                bool isPlaying = _owner._lastIsPlaying;
                double position = Math.Max(0, _owner._lastPosition);
                double duration = Math.Max(0, _owner._lastDuration);
                int volume = _owner._lastVolumePercent;
                string cpn = _owner._lastCpn;

                bool hasSong = song != null && !string.IsNullOrWhiteSpace(song.VideoId);
                string stateCode = !hasSong ? "-1" : (isPlaying ? "1" : "2");
                string posStr = position.ToString("0.0", CultureInfo.InvariantCulture);
                string durStr = duration.ToString("0.0", CultureInfo.InvariantCulture);
                string loadedStr = (hasSong && (isPlaying || position > 0)) ? durStr : "0";

                // Kompletní sada stavových zpráv dle yt-cast-receiver (Message.ts):
                // onAutoplayModeChanged + onHasPreviousNextChanged + onVolumeChanged + nowPlaying (i při idle!) + onStateChange
                int msgCount = 5;
                int ofs = _ofs;
                _ofs += msgCount;

                var fields = new Dictionary<string, string>
                {
                    ["count"] = msgCount.ToString(CultureInfo.InvariantCulture),
                    ["ofs"] = ofs.ToString(CultureInfo.InvariantCulture),

                    ["req0__sc"] = "onAutoplayModeChanged",
                    ["req0_autoplayMode"] = "UNSUPPORTED",

                    ["req1__sc"] = "onHasPreviousNextChanged",
                    ["req1_hasPrevious"] = "true",
                    ["req1_hasNext"] = "true",

                    ["req2__sc"] = "onVolumeChanged",
                    ["req2_volume"] = volume.ToString(CultureInfo.InvariantCulture),
                    ["req2_muted"] = (volume == 0 ? "true" : "false"),

                    ["req3__sc"] = "nowPlaying",

                    ["req4__sc"] = "onStateChange",
                    ["req4_currentTime"] = posStr,
                    ["req4_duration"] = durStr,
                    ["req4_loadedTime"] = loadedStr,
                    ["req4_seekableStartTime"] = "0",
                    ["req4_seekableEndTime"] = durStr,
                    ["req4_cpn"] = cpn,
                    ["req4_state"] = stateCode
                };

                if (hasSong && song != null)
                {
                    fields["req3_videoId"] = song.VideoId;
                    fields["req3_currentTime"] = posStr;
                    fields["req3_duration"] = durStr;
                    fields["req3_loadedTime"] = loadedStr;
                    fields["req3_seekableStartTime"] = "0";
                    fields["req3_seekableEndTime"] = durStr;
                    fields["req3_state"] = stateCode;
                    fields["req3_cpn"] = cpn;
                    if (!string.IsNullOrWhiteSpace(_owner._lastListId))
                    {
                        fields["req3_listId"] = _owner._lastListId!;
                    }
                    fields["req3_currentIndex"] = Math.Max(0, _owner._lastCurrentIndex).ToString(CultureInfo.InvariantCulture);
                }

                string url = BuildBindUrl(BindRequestType.SendMessage);
                using var resp = await _http.PostAsync(url, new FormUrlEncodedContent(fields));
                if (!resp.IsSuccessStatusCode)
                {
                    Log($"[LoungeReceiver][{ClientKey}] SendState HTTP {(int)resp.StatusCode}");
                }
            }
            catch { }
            finally
            {
                _postLock.Release();
            }
        }

        public void Dispose()
        {
            _http.Dispose();
            _streamHttp.Dispose();
            _postLock.Dispose();
        }
    }
}
