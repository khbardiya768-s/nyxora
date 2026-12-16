using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyMusicLibrary;

/// <summary>
/// Looks up SoundCloud tracks for the import box and the in-app search.
/// It only talks to SoundCloud when the person asks for something.
/// </summary>
internal static class SoundCloud
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    private static readonly HttpClient Http = CreateHttp();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Regex ClientIdPattern = new("client_id\\s*[:=]\\s*\"([A-Za-z0-9]{32})\"", RegexOptions.Compiled);
    private static readonly Regex AssetPattern = new("https://a-v2\\.sndcdn\\.com/assets/[A-Za-z0-9_\\-.]+?\\.js", RegexOptions.Compiled);
    private static readonly Regex PlaylistLine = new("(?m)^(?!#)(\\S+)\\s*$", RegexOptions.Compiled);
    private static readonly Regex MapPattern = new("#EXT-X-MAP:URI=\"([^\"]+)\"", RegexOptions.Compiled);

    private static string _clientId = "";
    private static string _cacheFile = "";

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(4) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return http;
    }

    public static void Init(string dataDir)
    {
        _cacheFile = Path.Combine(dataDir, "soundcloud.json");
        try
        {
            if (!File.Exists(_cacheFile)) return;
            var node = JsonNode.Parse(File.ReadAllText(_cacheFile)) as JsonObject;
            var id = node?["client_id"]?.GetValue<string>() ?? "";
            if (id.Length == 32) _clientId = id;
        }
        catch { }
    }

    public static bool IsTrackUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return host == "soundcloud.com" || host.EndsWith(".soundcloud.com") ||
               host == "snd.sc" || host.EndsWith(".snd.sc");
    }

    // ------------------------------------------------------------ client id

    private static async Task<string> ClientIdAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && _clientId.Length == 32) return _clientId;

        await Gate.WaitAsync(ct);
        try
        {
            if (!refresh && _clientId.Length == 32) return _clientId;

            string page;
            try { page = await Http.GetStringAsync("https://soundcloud.com/", ct); }
            catch (Exception ex) { throw new InvalidOperationException("SoundCloud could not be reached. " + ex.Message); }

            var assets = AssetPattern.Matches(page).Select(m => m.Value).Distinct().TakeLast(14).ToList();
            foreach (var asset in assets)
            {
                string js;
                try { js = await Http.GetStringAsync(asset, ct); }
                catch { continue; }

                var hit = ClientIdPattern.Match(js);
                if (!hit.Success) continue;

                _clientId = hit.Groups[1].Value;
                try
                {
                    File.WriteAllText(_cacheFile,
                        new JsonObject { ["client_id"] = _clientId, ["saved"] = DateTimeOffset.UtcNow.ToString("o") }
                            .ToJsonString(), new UTF8Encoding(false));
                }
                catch { }
                return _clientId;
            }

            throw new InvalidOperationException("SoundCloud did not give out a key. Try again in a minute.");
        }
        finally { Gate.Release(); }
    }

    // ------------------------------------------------------------ lookups

    private static async Task<JsonObject> ResolveAsync(string url, CancellationToken ct, bool retry = true)
    {
        var clientId = await ClientIdAsync(false, ct);
        var request = "https://api-v2.soundcloud.com/resolve?url=" + Uri.EscapeDataString(url) + "&client_id=" + clientId;
        using var response = await Http.GetAsync(request, ct);

        if (retry && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            _clientId = "";
            await ClientIdAsync(true, ct);
            return await ResolveAsync(url, ct, false);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(response.StatusCode == HttpStatusCode.NotFound
                ? "SoundCloud has no track at that link"
                : "SoundCloud answered " + (int)response.StatusCode);
        }

        var text = await response.Content.ReadAsStringAsync(ct);
        return JsonNode.Parse(text) as JsonObject
               ?? throw new InvalidOperationException("SoundCloud sent an answer I could not read");
    }

    public static async Task<JsonArray> SearchAsync(string query, int limit, CancellationToken ct)
    {
        var clientId = await ClientIdAsync(false, ct);
        var request = "https://api-v2.soundcloud.com/search/tracks?q=" + Uri.EscapeDataString(query) +
                      "&client_id=" + clientId + "&limit=" + limit + "&offset=0";

        using var response = await Http.GetAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("Search failed with code " + (int)response.StatusCode);

        var text = await response.Content.ReadAsStringAsync(ct);
        var root = JsonNode.Parse(text) as JsonObject;
        var collection = root?["collection"] as JsonArray ?? new JsonArray();
        var results = new JsonArray();

        foreach (var entry in collection)
        {
            if (entry is not JsonObject track) continue;
            if ((track["kind"]?.GetValue<string>() ?? "") != "track") continue;
            if (track["streamable"]?.GetValue<bool>() == false) continue;

            var artwork = Artwork(track["artwork_url"]?.GetValue<string>() ?? "");
            results.Add(new JsonObject
            {
                ["title"] = track["title"]?.GetValue<string>() ?? "Untitled",
                ["artist"] = track["user"]?["username"]?.GetValue<string>() ?? "",
                ["duration"] = (track["duration"]?.GetValue<long>() ?? 0) / 1000.0,
                ["art"] = artwork,
                ["url"] = track["permalink_url"]?.GetValue<string>() ?? ""
            });
        }

        return results;
    }

    // ------------------------------------------------------------ import

    public static async Task<JsonObject> ImportAsync(Uri uri, string mediaDir, CancellationToken ct)
    {
        var track = await ResolveAsync(uri.AbsoluteUri, ct);
        var kind = track["kind"]?.GetValue<string>() ?? "";
        if (kind != "track") throw new InvalidOperationException("That link is not a SoundCloud track");

        var title = track["title"]?.GetValue<string>() ?? "SoundCloud track";
        var artist = track["user"]?["username"]?.GetValue<string>() ?? "";
        var duration = (track["duration"]?.GetValue<long>() ?? 0) / 1000.0;

        var transcodings = track["media"]?["transcodings"] as JsonArray;
        if (transcodings is null || transcodings.Count == 0)
            throw new InvalidOperationException("This track cannot be streamed (it may be private or blocked)");

        var id = Guid.NewGuid().ToString("N");
        var clientId = _clientId;
        var progressive = transcodings.OfType<JsonObject>()
            .FirstOrDefault(t => (t["format"]?["protocol"]?.GetValue<string>() ?? "") == "progressive");

        string ext, temporary;
        if (progressive is not null)
        {
            ext = ".mp3";
            temporary = Path.Combine(mediaDir, id + ".part");
            var mediaUrl = await MediaUrlAsync(progressive, clientId, ct);
            await SaveAsync(mediaUrl, temporary, ct);
        }
        else
        {
            var hls = transcodings.OfType<JsonObject>()
                          .FirstOrDefault(t => (t["format"]?["mime_type"]?.GetValue<string>() ?? "").Contains("mp4"))
                      ?? transcodings.OfType<JsonObject>().FirstOrDefault();
            if (hls is null) throw new InvalidOperationException("This track has no playable stream");

            ext = ".m4a";
            temporary = Path.Combine(mediaDir, id + ".part");
            var playlist = await MediaUrlAsync(hls, clientId, ct);
            await SaveHlsAsync(playlist, temporary, ct);
        }

        var size = new FileInfo(temporary).Length;
        if (size < 2048)
        {
            TryDelete(temporary);
            throw new InvalidOperationException("The stream came back empty");
        }

        var file = id + ext;
        File.Move(temporary, Path.Combine(mediaDir, file), true);

        return new JsonObject
        {
            ["id"] = id,
            ["file"] = file,
            ["name"] = FileName(title, artist, ext),
            ["title"] = title,
            ["artist"] = artist,
            ["album"] = "",
            ["art"] = await ArtDataAsync(track["artwork_url"]?.GetValue<string>() ?? "", ct),
            ["favorite"] = false,
            ["added"] = DateTimeOffset.Now.ToString("o"),
            ["size"] = size,
            ["duration"] = duration,
            ["edited"] = false
        };
    }

    private static async Task<string> MediaUrlAsync(JsonObject transcoding, string clientId, CancellationToken ct)
    {
        var url = (transcoding["url"]?.GetValue<string>() ?? "") + "?client_id=" + clientId;
        using var response = await Http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct);
        var node = JsonNode.Parse(text) as JsonObject;
        var stream = node?["url"]?.GetValue<string>() ?? "";
        if (stream.Length == 0) throw new InvalidOperationException("SoundCloud did not return a stream");
        return stream;
    }

    private static async Task SaveAsync(string url, string path, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(path);
        await input.CopyToAsync(output, ct);
    }

    private static async Task SaveHlsAsync(string playlistUrl, string path, CancellationToken ct)
    {
        var text = await Http.GetStringAsync(playlistUrl, ct);
        var baseUri = new Uri(playlistUrl);

        await using var output = File.Create(path);

        var map = MapPattern.Match(text);
        if (map.Success) await AppendAsync(baseUri, map.Groups[1].Value, output, ct);

        foreach (Match line in PlaylistLine.Matches(text))
            await AppendAsync(baseUri, line.Groups[1].Value, output, ct);
    }

    private static async Task AppendAsync(Uri baseUri, string reference, Stream output, CancellationToken ct)
    {
        var url = reference.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? reference
            : new Uri(baseUri, reference).AbsoluteUri;

        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var part = await response.Content.ReadAsStreamAsync(ct);
        await part.CopyToAsync(output, ct);
    }

    // ------------------------------------------------------------ artwork / names

    private static string Artwork(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        return url.Replace("-large.", "-t500x500.", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ArtDataAsync(string url, CancellationToken ct)
    {
        var full = Artwork(url);
        if (full.Length == 0) return "";
        try
        {
            var bytes = await Http.GetByteArrayAsync(full, ct);
            if (bytes.Length < 1024 || bytes.Length > 2_000_000) return "";
            var mime = full.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        }
        catch { return ""; }
    }

    private static string FileName(string title, string artist, string ext)
    {
        var name = (title + (artist.Length > 0 ? " - " + artist : "")).Trim();
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, ' ');
        name = Regex.Replace(name, "\\s+", " ").Trim();
        if (name.Length == 0) name = "SoundCloud track";
        if (name.Length > 100) name = name[..100].Trim();
        return name + ext;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
