using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SpanWall.Services;

/// <summary>
/// Lightweight embedded loopback HTTP server supporting HTTP 206 byte-range requests
/// so WebView2 HTML5 video elements loop, seek, and buffer local video files reliably.
/// </summary>
public sealed class LocalMediaServer : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int StreamBufferBytes = 64 * 1024;

    private readonly object _mapLock = new();
    private readonly Dictionary<string, string> _tokenToPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pathToToken = new(StringComparer.OrdinalIgnoreCase);
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public int Port { get; }

    public LocalMediaServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public string RegisterFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string token;
        lock (_mapLock)
        {
            if (!_pathToToken.TryGetValue(filePath, out token!))
            {
                token = Guid.NewGuid().ToString("N")[..16];
                _pathToToken[filePath] = token;
                _tokenToPath[token] = filePath;
            }
        }

        return $"http://127.0.0.1:{Port}/media/{token}";
    }

    public void ReplaceRegisteredFiles(IEnumerable<string> activePaths)
    {
        var active = new HashSet<string>(activePaths.Where(p => !string.IsNullOrWhiteSpace(p)), StringComparer.OrdinalIgnoreCase);
        lock (_mapLock)
        {
            List<string> stalePaths = _pathToToken.Keys.Where(p => !active.Contains(p)).ToList();
            foreach (string path in stalePaths)
            {
                if (_pathToToken.Remove(path, out string? token))
                {
                    _tokenToPath.Remove(token);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_mapLock)
        {
            _pathToToken.Clear();
            _tokenToPath.Clear();
        }
    }

    private string? ResolveToken(string token)
    {
        lock (_mapLock)
        {
            return _tokenToPath.TryGetValue(token, out string? path) ? path : null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            try
            {
                await using NetworkStream net = client.GetStream();
                string? headerBlock = await ReadHttpHeadersAsync(net, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(headerBlock))
                {
                    return;
                }

                string[] lines = headerBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    await WriteStatusAsync(net, "400 Bad Request", null, ct).ConfigureAwait(false);
                    return;
                }

                string[] requestParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (requestParts.Length < 2)
                {
                    await WriteStatusAsync(net, "400 Bad Request", null, ct).ConfigureAwait(false);
                    return;
                }

                string method = requestParts[0].ToUpperInvariant();
                if (method is not ("GET" or "HEAD"))
                {
                    await WriteStatusAsync(net, "405 Method Not Allowed", null, ct).ConfigureAwait(false);
                    return;
                }

                string rawTarget = requestParts[1];
                int qIdx = rawTarget.IndexOf('?');
                string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

                if (!path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(net, "404 Not Found", null, ct).ConfigureAwait(false);
                    return;
                }

                string token = path["/media/".Length..].Trim('/');
                string? filePath = ResolveToken(token);
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                {
                    await WriteStatusAsync(net, "404 Not Found", null, ct).ConfigureAwait(false);
                    return;
                }

                string? rangeHeader = null;
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon > 0 && lines[i][..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                    {
                        rangeHeader = lines[i][(colon + 1)..].Trim();
                        break;
                    }
                }

                await using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    StreamBufferBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                long totalLength = fs.Length;
                string contentType = GetMimeType(filePath);

                long start = 0;
                long end = Math.Max(0, totalLength - 1);
                bool isPartial = false;

                if (!string.IsNullOrWhiteSpace(rangeHeader))
                {
                    if (!TryParseRange(rangeHeader, totalLength, out start, out end))
                    {
                        await WriteStatusAsync(net, "416 Range Not Satisfiable", $"Content-Range: bytes */{totalLength}\r\n", ct).ConfigureAwait(false);
                        return;
                    }
                    isPartial = true;
                }

                long contentLength = totalLength == 0 ? 0 : (end - start + 1);
                var headerSb = new StringBuilder();
                headerSb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                headerSb.Append("Content-Type: ").Append(contentType).Append("\r\n");
                headerSb.Append("Accept-Ranges: bytes\r\n");
                if (isPartial)
                {
                    headerSb.Append("Content-Range: bytes ")
                        .Append(start)
                        .Append('-')
                        .Append(end)
                        .Append('/')
                        .Append(totalLength)
                        .Append("\r\n");
                }
                headerSb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
                headerSb.Append("Cache-Control: no-store\r\n");
                headerSb.Append("Connection: close\r\n\r\n");

                byte[] headerBytes = Encoding.ASCII.GetBytes(headerSb.ToString());
                await net.WriteAsync(headerBytes, ct).ConfigureAwait(false);

                if (method == "GET" && contentLength > 0)
                {
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
                    try
                    {
                        long remaining = contentLength;
                        while (remaining > 0 && !ct.IsCancellationRequested)
                        {
                            int toRead = (int)Math.Min(buffer.Length, remaining);
                            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                break;
                            }

                            await net.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            remaining -= read;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                await net.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Client disconnected mid-stream (normal when Chromium aborts/seeks a range).
            }
            catch (SocketException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }
    }

    private static async Task<string?> ReadHttpHeadersAsync(NetworkStream net, CancellationToken ct)
    {
        byte[] buf = new byte[MaxHeaderBytes];
        int total = 0;

        while (total < MaxHeaderBytes)
        {
            int read = await net.ReadAsync(buf.AsMemory(total, MaxHeaderBytes - total), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            total += read;

            // Scan for "\r\n\r\n" end-of-headers marker.
            for (int i = Math.Max(0, total - read - 3); i <= total - 4; i++)
            {
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                {
                    return Encoding.ASCII.GetString(buf, 0, i);
                }
            }
        }

        return total > 0 ? Encoding.ASCII.GetString(buf, 0, total) : null;
    }

    private static async Task WriteStatusAsync(NetworkStream net, string status, string? extraHeaders, CancellationToken ct)
    {
        string resp = $"HTTP/1.1 {status}\r\n{extraHeaders ?? string.Empty}Content-Length: 0\r\nConnection: close\r\n\r\n";
        byte[] bytes = Encoding.ASCII.GetBytes(resp);
        await net.WriteAsync(bytes, ct).ConfigureAwait(false);
        await net.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static bool TryParseRange(string rangeHeader, long totalLength, out long start, out long end)
    {
        start = 0;
        end = 0;
        if (totalLength <= 0)
        {
            return false;
        }

        string trimmed = rangeHeader.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = trimmed["bytes=".Length..].Trim();
        if (spec.Contains(','))
        {
            return false;
        }

        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        string left = spec[..dash].Trim();
        string right = spec[(dash + 1)..].Trim();

        if (string.IsNullOrEmpty(left))
        {
            if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
            {
                return false;
            }
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start >= totalLength)
        {
            return false;
        }

        if (string.IsNullOrEmpty(right))
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
        {
            return false;
        }

        end = Math.Min(end, totalLength - 1);
        return true;
    }

    private static string GetMimeType(string filePath)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".wmv" => "video/x-ms-wmv",
            ".avi" => "video/x-msvideo",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            _ => "application/octet-stream"
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        Clear();
    }
}
