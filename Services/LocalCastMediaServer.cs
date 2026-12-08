using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Melodium.Services;

/// <summary>
/// Lehký lokální HTTP/1.1 media server (TcpListener bez potřeby administrátorských práv / netsh)
/// s plnou podporou HTTP Range (206 Partial Content) pro spolehlivé přehrávání a přetáčení
/// skladeb z lokální AudioCache na Google Nest / Google Home a dalších Cast reproduktorech v LAN síti.
/// </summary>
public sealed class LocalCastMediaServer : IDisposable
{
    private readonly ConcurrentDictionary<string, (string FilePath, string ContentType)> _registeredFiles = new(StringComparer.Ordinal);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;
    private bool _disposed;

    public int Port => _port;

    public void EnsureStarted()
    {
        if (_listener != null) return;

        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();

        _ = AcceptLoopAsync(_cts.Token);
    }

    public string RegisterFileAndGetUrl(string filePath, string? targetDeviceIp = null)
    {
        EnsureStarted();

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        string contentType = ext switch
        {
            ".aac" => "audio/aac",
            ".m4a" or ".mp4" => "audio/mp4",
            ".webm" => "audio/webm",
            ".mp3" => "audio/mpeg",
            _ => "audio/aac"
        };

        // Udržet jen posledních 8 registrovaných souborů
        if (_registeredFiles.Count > 8)
        {
            foreach (var oldKey in _registeredFiles.Keys.Take(_registeredFiles.Count - 4).ToList())
            {
                _registeredFiles.TryRemove(oldKey, out _);
            }
        }

        string token = Guid.NewGuid().ToString("N") + ext;
        _registeredFiles[token] = (filePath, contentType);

        string lanIp = GetBestLanIpv4(targetDeviceIp);
        return $"http://{lanIp}:{_port}/media/{token}";
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(100, ct);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 10000;
            client.SendTimeout = 30000;

            using var stream = client.GetStream();
            var headerBytes = new MemoryStream();
            var buf = new byte[4096];
            int totalRead = 0;
            string requestText = string.Empty;

            while (totalRead < 16384)
            {
                int read = await stream.ReadAsync(buf, ct);
                if (read <= 0) return;
                headerBytes.Write(buf, 0, read);
                totalRead += read;

                requestText = Encoding.ASCII.GetString(headerBytes.GetBuffer(), 0, (int)headerBytes.Length);
                if (requestText.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
            }

            var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return;

            string method = parts[0].ToUpperInvariant();
            string path = parts[1];

            if (!path.StartsWith("/media/", StringComparison.Ordinal))
            {
                await WriteErrorAsync(stream, 404, "Not Found", ct);
                return;
            }

            string token = path.Substring("/media/".Length).Split('?')[0];
            if (!_registeredFiles.TryGetValue(token, out var entry) || !File.Exists(entry.FilePath))
            {
                await WriteErrorAsync(stream, 404, "Not Found", ct);
                return;
            }

            string? rangeHeader = lines.Skip(1)
                .FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                ?.Substring("Range:".Length).Trim();

            var fileInfo = new FileInfo(entry.FilePath);
            long totalLength = fileInfo.Length;
            long start = 0;
            long end = totalLength - 1;
            bool isPartial = false;

            if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var rangeSpec = rangeHeader.Substring("bytes=".Length).Split(',')[0].Trim();
                var bounds = rangeSpec.Split('-');
                if (bounds.Length == 2)
                {
                    if (!string.IsNullOrEmpty(bounds[0]) && long.TryParse(bounds[0], out long parsedStart))
                    {
                        start = Math.Clamp(parsedStart, 0, Math.Max(0, totalLength - 1));
                    }
                    if (!string.IsNullOrEmpty(bounds[1]) && long.TryParse(bounds[1], out long parsedEnd))
                    {
                        end = Math.Clamp(parsedEnd, start, Math.Max(0, totalLength - 1));
                    }
                    isPartial = true;
                }
            }

            long contentLength = Math.Max(0, end - start + 1);

            var sb = new StringBuilder();
            if (isPartial)
            {
                sb.Append("HTTP/1.1 206 Partial Content\r\n");
                sb.Append($"Content-Range: bytes {start}-{end}/{totalLength}\r\n");
            }
            else
            {
                sb.Append("HTTP/1.1 200 OK\r\n");
            }
            sb.Append($"Content-Type: {entry.ContentType}\r\n");
            sb.Append($"Content-Length: {contentLength}\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            sb.Append("transferMode.dlna.org: Streaming\r\n");
            sb.Append("contentFeatures.dlna.org: DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Connection: close\r\n\r\n");

            var respHeaders = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(respHeaders, ct);

            if (method == "HEAD" || contentLength == 0)
            {
                await stream.FlushAsync(ct);
                return;
            }

            await using var fs = new FileStream(entry.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
            fs.Seek(start, SeekOrigin.Begin);

            byte[] sendBuf = new byte[65536];
            long remaining = contentLength;
            while (remaining > 0 && !ct.IsCancellationRequested)
            {
                int toRead = (int)Math.Min(sendBuf.Length, remaining);
                int read = await fs.ReadAsync(sendBuf.AsMemory(0, toRead), ct);
                if (read <= 0) break;

                await stream.WriteAsync(sendBuf.AsMemory(0, read), ct);
                remaining -= read;
            }

            await stream.FlushAsync(ct);
        }
    }

    private static async Task WriteErrorAsync(NetworkStream stream, int code, string status, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(bytes, ct);
    }

    public static string GetBestLanIpv4(string? targetDeviceIp = null)
    {
        try
        {
            // Pokud známe IP cílového Cast zařízení, necháme Windows routing vybrat přesné lokální rozhraní
            if (!string.IsNullOrWhiteSpace(targetDeviceIp) && IPAddress.TryParse(targetDeviceIp, out var targetAddr))
            {
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Connect(targetAddr, 8009);
                if (udp.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                {
                    return ep.Address.ToString();
                }
            }
        }
        catch { }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                var props = ni.GetIPProperties();
                if (!props.GatewayAddresses.Any()) continue;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        return ua.Address.ToString();
                    }
                }
            }
        }
        catch { }

        return "127.0.0.1";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
    }
}

