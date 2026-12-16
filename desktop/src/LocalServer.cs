using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyMusicLibrary;

/// <summary>
/// A tiny private HTTP engine that serves the library UI, the JSON API and the
/// song files. It only ever listens on 127.0.0.1, so nothing leaves the PC.
/// </summary>
public sealed class LocalServer : IDisposable
{
    private static readonly string[] AllowedExt =
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".wav", ".ogg", ".oga", ".opus",
        ".flac", ".webm", ".weba", ".mp4", ".aiff", ".aif", ".wma"
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _root;
    private readonly string _mediaDir;
    private readonly string _dataDir;
    private readonly string _libFile;
    private readonly string _indexFile;
    private readonly string _appDir;
    private readonly HttpListener _listener = new();
    private readonly object _io = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public int Port { get; private set; }
    public string Url => $"http://127.0.0.1:{Port}/";
    public string MediaDir => _mediaDir;

    public LocalServer(string root)
    {
        _root = root;
        _mediaDir = Path.Combine(root, "media");
        _dataDir = Path.Combine(root, "data");
        _libFile = Path.Combine(_dataDir, "library.json");
        _indexFile = Path.Combine(root, "app", "index.html");
        _appDir = Path.Combine(root, "app");

        Directory.CreateDirectory(_mediaDir);
        Directory.CreateDirectory(_dataDir);
        if (!File.Exists(_libFile))
            File.WriteAllText(_libFile, "[]", new UTF8Encoding(false));

        SoundCloud.Init(_dataDir);
    }

    public int Start()
    {
        _listener.IgnoreWriteExceptions = true;
        Exception? last = null;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var port = FindFreePort();
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                _listener.Start();
                Port = port;
                _loop = Task.Run(() => AcceptLoop(_cts.Token));
                return port;
            }
            catch (Exception ex)
            {
                last = ex;
                try { _listener.Close(); } catch { }
            }
        }

        throw new InvalidOperationException("Could not start the local music engine.", last);
    }

    private static int FindFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private async Task AcceptLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (InvalidOperationException) { break; }

            _ = Task.Run(() => Handle(ctx), CancellationToken.None);
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        try
        {
            Route(ctx);
        }
        catch (HttpListenerException) { /* client went away */ }
        catch (IOException) { /* stream closed */ }
        catch (Exception ex)
        {
            try { SendText(ctx, "Server error: " + ex.Message, 500); } catch { }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private void Route(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var path = req.Url?.AbsolutePath ?? "/";
        var method = req.HttpMethod;

        if (method == "OPTIONS")
        {
            ctx.Response.StatusCode = 204;
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            ctx.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            return;
        }

        switch (path)
        {
            case "/":
            case "/index.html":
                SendFile(ctx, _indexFile, "text/html; charset=utf-8");
                return;
            case "/favicon.ico":
                SendBytes(ctx, Array.Empty<byte>(), "image/x-icon", 204);
                return;
            case "/api/songs":
                SendJson(ctx, ReadLibrary());
                return;
            case "/api/upload":
                HandleUpload(ctx);
                return;
            case "/api/update":
                HandleUpdate(ctx);
                return;
            case "/api/delete":
                HandleDelete(ctx);
                return;
            case "/api/import":
                HandleImport(ctx);
                return;
            case "/api/search":
                HandleSearch(ctx);
                return;
            case "/api/open-folder":
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_mediaDir}\"") { UseShellExecute = true }); }
                catch { }
                SendJson(ctx, new JsonObject { ["ok"] = true });
                return;
            case "/api/_log":
                try
                {
                    var body = ReadBody(ctx);
                    File.AppendAllText(Path.Combine(_dataDir, "_test.log"), body + "\r\n", new UTF8Encoding(false));
                }
                catch { }
                SendJson(ctx, new JsonObject { ["ok"] = true });
                return;
        }

        if (path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
        {
            SendMedia(ctx, Uri.UnescapeDataString(path.Substring(7)));
            return;
        }

        if (path.StartsWith("/app/", StringComparison.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(Uri.UnescapeDataString(path.Substring(5)));
            var full = Path.Combine(_appDir, name);
            var type = MimeForAsset(Path.GetExtension(name));
            SendFile(ctx, full, type);
            return;
        }

        SendText(ctx, "Not found", 404);
    }

    // ------------------------------------------------------------------ API

    private JsonArray ReadLibrary()
    {
        lock (_io)
        {
            try
            {
                if (!File.Exists(_libFile)) return new JsonArray();
                var raw = File.ReadAllText(_libFile, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw)) return new JsonArray();
                return JsonNode.Parse(raw) as JsonArray ?? new JsonArray();
            }
            catch
            {
                return new JsonArray();
            }
        }
    }

    private void WriteLibrary(JsonArray items)
    {
        lock (_io)
        {
            var tmp = _libFile + ".tmp";
            File.WriteAllText(tmp, items.ToJsonString(WriteOptions), new UTF8Encoding(false));
            File.Move(tmp, _libFile, true);
        }
    }

    private static JsonObject? FindById(JsonArray lib, string id)
    {
        foreach (var node in lib)
        {
            if (node is JsonObject obj && Str(obj["id"]) == id) return obj;
        }
        return null;
    }

    private void HandleUpload(HttpListenerContext ctx)
    {
        var rawName = ctx.Request.QueryString["name"];
        var name = Path.GetFileName(string.IsNullOrWhiteSpace(rawName) ? "song.mp3" : rawName);
        var ext = Path.GetExtension(name).ToLowerInvariant();

        if (!AllowedExt.Contains(ext))
        {
            SendJson(ctx, new JsonObject { ["error"] = "Unsupported file type: " + ext });
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        var file = id + ext;
        var dest = Path.Combine(_mediaDir, file);
        long size;

        using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, false))
        {
            ctx.Request.InputStream.CopyTo(fs);
            size = fs.Length;
        }

        if (size <= 0)
        {
            TryDelete(dest);
            SendJson(ctx, new JsonObject { ["error"] = "Empty upload" });
            return;
        }

        var item = new JsonObject
        {
            ["id"] = id,
            ["file"] = file,
            ["name"] = name,
            ["title"] = Path.GetFileNameWithoutExtension(name),
            ["artist"] = "",
            ["album"] = "",
            ["art"] = "",
            ["favorite"] = false,
            ["added"] = DateTimeOffset.Now.ToString("o"),
            ["size"] = size,
            ["duration"] = 0,
            ["edited"] = false
        };

        var lib = ReadLibrary();
        lib.Add(item.DeepClone());
        WriteLibrary(lib);

        SendJson(ctx, item);
    }

    private void HandleUpdate(HttpListenerContext ctx)
    {
        JsonObject? patch;
        try
        {
            patch = JsonNode.Parse(ReadBody(ctx)) as JsonObject;
        }
        catch
        {
            patch = null;
        }

        var id = patch is null ? "" : Str(patch["id"]);
        if (string.IsNullOrEmpty(id))
        {
            SendJson(ctx, new JsonObject { ["error"] = "Bad request" });
            return;
        }

        var lib = ReadLibrary();
        var found = FindById(lib, id);
        if (found is null)
        {
            SendJson(ctx, new JsonObject { ["error"] = "Song not found" });
            return;
        }

        foreach (var key in new[] { "title", "artist", "album", "favorite", "duration", "edited", "art" })
        {
            if (!patch!.TryGetPropertyValue(key, out var value) || value is null) continue;

            if (key == "art")
            {
                var art = Str(value);
                found[key] = art.Length > 3_000_000 ? "" : art;
            }
            else
            {
                found[key] = value.DeepClone();
            }
        }

        WriteLibrary(lib);
        SendJson(ctx, found);
    }

    private void HandleDelete(HttpListenerContext ctx)
    {
        var id = ctx.Request.QueryString["id"] ?? "";
        var lib = ReadLibrary();
        var hit = false;

        for (var i = lib.Count - 1; i >= 0; i--)
        {
            if (lib[i] is not JsonObject obj || Str(obj["id"]) != id) continue;
            var file = Str(obj["file"]);
            if (file.Length > 0) TryDelete(Path.Combine(_mediaDir, Path.GetFileName(file)));
            lib.RemoveAt(i);
            hit = true;
        }

        if (!hit)
        {
            SendJson(ctx, new JsonObject { ["error"] = "Song not found" });
            return;
        }

        WriteLibrary(lib);
        SendJson(ctx, new JsonObject { ["ok"] = true });
    }

    // ------------------------------------------------------------------ import from link

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    private void HandleImport(HttpListenerContext ctx)
    {
        var raw = ctx.Request.QueryString["url"] ?? "";
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https") ||
            uri.IsLoopback)
        {
            SendJson(ctx, new JsonObject { ["error"] = "Paste a full http(s) link to an audio file" });
            return;
        }

        if (SoundCloud.IsTrackUrl(uri))
        {
            HandleSoundCloudImport(ctx, uri);
            return;
        }

        var dest = "";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) NYXORA/2.0");

            using var response = Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                .GetAwaiter().GetResult();

            if (!response.IsSuccessStatusCode)
            {
                SendJson(ctx, new JsonObject { ["error"] = "The link answered with " + (int)response.StatusCode });
                return;
            }

            var name = NameFrom(response, uri);
            var ext = Path.GetExtension(name).ToLowerInvariant();

            if (!AllowedExt.Contains(ext))
            {
                ext = ExtFromMime(response.Content.Headers.ContentType?.MediaType ?? "");
                if (ext.Length == 0)
                {
                    SendJson(ctx, new JsonObject { ["error"] = "That link is not an audio file" });
                    return;
                }
                name = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(name) ? "download" : name);
                if (name.Length > 100) name = name.Substring(0, 100);
                name += ext;
            }

            name = Path.GetFileName(name);
            if (name.Length > 120) name = name.Substring(0, 110) + ext;

            var id = Guid.NewGuid().ToString("N");
            var file = id + ext;
            dest = Path.Combine(_mediaDir, file);
            long size = 0;

            using (var input = response.Content.ReadAsStream())
            using (var fs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 81920, false))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    size += read;
                    if (size > 500L * 1024 * 1024)
                    {
                        fs.Close();
                        TryDelete(dest);
                        SendJson(ctx, new JsonObject { ["error"] = "That file is larger than 500 MB" });
                        return;
                    }
                    fs.Write(buffer, 0, read);
                }
            }

            if (size <= 0)
            {
                TryDelete(dest);
                SendJson(ctx, new JsonObject { ["error"] = "The link returned an empty file" });
                return;
            }

            var item = new JsonObject
            {
                ["id"] = id,
                ["file"] = file,
                ["name"] = name,
                ["title"] = Path.GetFileNameWithoutExtension(name),
                ["artist"] = "",
                ["album"] = "",
                ["art"] = "",
                ["favorite"] = false,
                ["added"] = DateTimeOffset.Now.ToString("o"),
                ["size"] = size,
                ["duration"] = 0,
                ["edited"] = false
            };

            var lib = ReadLibrary();
            lib.Add(item.DeepClone());
            WriteLibrary(lib);
            SendJson(ctx, item);
        }
        catch (Exception ex)
        {
            if (dest.Length > 0) TryDelete(dest);
            SendJson(ctx, new JsonObject { ["error"] = "Download failed: " + ex.Message });
        }
    }

    private void HandleSoundCloudImport(HttpListenerContext ctx, Uri uri)
    {
        try
        {
            var item = SoundCloud.ImportAsync(uri, _mediaDir, CancellationToken.None).GetAwaiter().GetResult();
            var lib = ReadLibrary();
            lib.Add(item.DeepClone());
            WriteLibrary(lib);
            SendJson(ctx, item);
        }
        catch (Exception ex)
        {
            SendJson(ctx, new JsonObject { ["error"] = ex.Message });
        }
    }

    private void HandleSearch(HttpListenerContext ctx)
    {
        var query = (ctx.Request.QueryString["q"] ?? "").Trim();
        if (query.Length < 2)
        {
            SendJson(ctx, new JsonObject { ["error"] = "Type at least two letters" });
            return;
        }

        try
        {
            var results = SoundCloud.SearchAsync(query, 15, CancellationToken.None).GetAwaiter().GetResult();
            SendJson(ctx, new JsonObject { ["results"] = results });
        }
        catch (Exception ex)
        {
            SendJson(ctx, new JsonObject { ["error"] = ex.Message });
        }
    }

    private static string NameFrom(HttpResponseMessage response, Uri uri)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        if (disposition is not null)
        {
            var name = disposition.FileNameStar ?? disposition.FileName;
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim('"');
        }

        var last = uri.Segments.Length > 0 ? uri.Segments[^1] : "";
        last = Uri.UnescapeDataString(last);
        return string.IsNullOrWhiteSpace(last) ? "download" : last;
    }

    private static string ExtFromMime(string mime) => mime.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/mp4" or "audio/x-m4a" or "audio/m4a" => ".m4a",
        "audio/aac" => ".aac",
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/ogg" or "application/ogg" => ".ogg",
        "audio/opus" => ".opus",
        "audio/flac" or "audio/x-flac" => ".flac",
        "audio/webm" => ".webm",
        "audio/aiff" or "audio/x-aiff" => ".aiff",
        "audio/x-ms-wma" => ".wma",
        _ => ""
    };

    // ------------------------------------------------------------------ files

    private void SendMedia(HttpListenerContext ctx, string name)
    {
        name = Path.GetFileName(name);
        var full = Path.Combine(_mediaDir, name);
        if (!File.Exists(full))
        {
            SendText(ctx, "File not found", 404);
            return;
        }

        var len = new FileInfo(full).Length;
        long start = 0, end = len - 1;
        var partial = false;

        var range = ctx.Request.Headers["Range"];
        if (!string.IsNullOrEmpty(range))
        {
            var m = Regex.Match(range, @"^bytes=(\d*)-(\d*)$");
            if (m.Success)
            {
                var s = m.Groups[1].Value;
                var e = m.Groups[2].Value;

                if (s.Length > 0 && e.Length > 0) { start = long.Parse(s); end = long.Parse(e); }
                else if (s.Length > 0) { start = long.Parse(s); end = len - 1; }
                else if (e.Length > 0) { start = Math.Max(0, len - long.Parse(e)); end = len - 1; }

                if (start < 0) start = 0;
                if (end >= len) end = len - 1;

                if (start > end)
                {
                    ctx.Response.StatusCode = 416;
                    ctx.Response.Headers["Content-Range"] = $"bytes */{len}";
                    ctx.Response.ContentLength64 = 0;
                    return;
                }

                partial = true;
            }
        }

        var res = ctx.Response;
        res.StatusCode = partial ? 206 : 200;
        res.ContentType = MimeFor(Path.GetExtension(name));
        res.Headers["Accept-Ranges"] = "bytes";
        res.Headers["Cache-Control"] = "public, max-age=3600";
        if (partial) res.Headers["Content-Range"] = $"bytes {start}-{end}/{len}";

        var count = end - start + 1;
        res.ContentLength64 = count;

        if (ctx.Request.HttpMethod != "HEAD")
        {
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, true);
            fs.Seek(start, SeekOrigin.Begin);
            CopyRange(fs, res.OutputStream, count);
        }
    }

    private static void CopyRange(Stream src, Stream dst, long count)
    {
        var buf = new byte[64 * 1024];
        while (count > 0)
        {
            var want = (int)Math.Min(buf.Length, count);
            var read = src.Read(buf, 0, want);
            if (read <= 0) break;
            dst.Write(buf, 0, read);
            count -= read;
        }
    }

    private void SendFile(HttpListenerContext ctx, string path, string type)
    {
        if (!File.Exists(path))
        {
            SendText(ctx, "Not found", 404);
            return;
        }

        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch { SendText(ctx, "Not found", 404); return; }
        SendBytes(ctx, bytes, type, 200);
    }

    private void SendBytes(HttpListenerContext ctx, byte[] bytes, string type, int status)
    {
        var res = ctx.Response;
        res.StatusCode = status;
        res.ContentType = type;
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        if (ctx.Request.HttpMethod != "HEAD" && bytes.Length > 0)
            res.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static void SendText(HttpListenerContext ctx, string text, int status)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var res = ctx.Response;
        res.StatusCode = status;
        res.ContentType = "text/plain; charset=utf-8";
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        if (ctx.Request.HttpMethod != "HEAD" && bytes.Length > 0)
            res.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static void SendJson(HttpListenerContext ctx, JsonNode node, int status = 200)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString(WriteOptions));
        var res = ctx.Response;
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        if (ctx.Request.HttpMethod != "HEAD" && bytes.Length > 0)
            res.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static string ReadBody(HttpListenerContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Str(JsonNode? node)
    {
        try { return node?.GetValue<string>() ?? ""; }
        catch { return node?.ToJsonString() ?? ""; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string MimeForAsset(string ext) => ext.ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".flac" => "audio/flac",
        _ => "application/octet-stream"
    };

    private static string MimeFor(string ext) => ext.ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg",
        ".m4a" or ".m4b" or ".mp4" => "audio/mp4",
        ".aac" => "audio/aac",
        ".wav" => "audio/wav",
        ".ogg" or ".oga" or ".opus" => "audio/ogg",
        ".flac" => "audio/flac",
        ".webm" or ".weba" => "audio/webm",
        ".aiff" or ".aif" => "audio/aiff",
        ".wma" => "audio/x-ms-wma",
        ".html" => "text/html; charset=utf-8",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
