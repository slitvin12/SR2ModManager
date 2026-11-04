// Online.cs — моды из интернета: Nexus Mods (список и файлы — GraphQL v2 без ключа, ссылка на скачивание — API v1
// с личным ключом) и GitHub (репозитории с модами SR2, файлы — из релизов). Списки и картинки кэшируются в
// UserData\ModManager\cache, скачанное ложится в ModManager\Library (её видит каталог), откуда поставлен мод —
// в UserData\ModManager\sources.json. Здесь же: ссылки nxm:// («Mod Manager Download» на Nexus) и обновление
// самого менеджера с GitHub.
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SR2ModManager.Core;

namespace SR2ModManager.Launcher;

internal sealed class OnlineFile
{
    public string Name = "", Version = "", FileName = "", Category = "", Description = "", Url = "";
    public long Size;
    public DateTime Date;
    public int NexusFileId;
    public bool Primary;
    public long Downloads;

    /// Nexus GraphQL не отдаёт имя файла (uri — внутренний путь хранилища): имя узнаём из v1 (с ключом) или при скачивании.
    public bool NameUnknown => FileName.Length == 0;
    public bool Installable => NameUnknown || FileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    /// Что показать вместо имени файла, если оно неизвестно.
    public string Shown => FileName.Length > 0 ? FileName : Name.Length > 0 ? Name : "файл";
    /// Основной файл: MAIN на Nexus, последний релиз на GitHub. Старые и архивные — свёрнуты.
    public bool IsOld => Category is "OLD_VERSION" or "ARCHIVED" or "OLD" or "DELETED";
    public string CategoryText => Category switch
    {
        "MAIN" => "основной",
        "OPTIONAL" => "дополнительно",
        "UPDATE" => "обновление",
        "MISCELLANEOUS" => "разное",
        "OLD_VERSION" or "OLD" => "старая версия",
        "ARCHIVED" => "архив",
        "LATEST" => "последний релиз",
        "PRERELEASE" => "пре-релиз",
        _ => Category.ToLowerInvariant(),
    };
}

internal sealed class OnlineMod
{
    public string Source = "";        // nexus | github
    public int NexusId;
    public string Repo = "";          // owner/repo
    public string Name = "", Summary = "", Author = "", Version = "", Picture = "", Thumb = "", Page = "", Category = "", Branch = "";
    public long Downloads;
    public int Endorsements, Stars;
    public DateTime Updated;
    public bool Curated;              // из встроенного списка (GitHub)

    [JsonIgnore] public string Key => Source == "nexus" ? "nexus:" + NexusId : "github:" + Repo.ToLowerInvariant();
    [JsonIgnore] public string SourceName => Source == "nexus" ? "Nexus Mods" : "GitHub";
    [JsonIgnore] public string FilesPage => Source == "nexus" ? Page + "?tab=files" : Page + "/releases";
    [JsonIgnore] public string AuthorPage => Source == "github" ? "https://github.com/" + Repo.Split('/')[0] : "";
}

/// Подробности мода — подгружаются при открытии (описание, картинки, файлы, ссылки).
internal sealed class OnlineDetails
{
    public string Description = "";
    public List<string> Images = new();
    public List<WebLink> Links = new();
    public List<OnlineFile> Files = new();
    public string Notes = "";         // GitHub: что нового в последнем релизе
    public string LatestVersion = "";
    public DateTime At;
}

internal sealed class WebLink
{
    public string Text = "", Url = "";
    public WebLink() { }
    public WebLink(string text, string url) { Text = text; Url = url; }
}

internal sealed class ModOrigin
{
    public string Source { get; set; } = "";
    public int NexusId { get; set; }
    public int FileId { get; set; }
    public string Repo { get; set; } = "";
    public string Version { get; set; } = "";
    public string File { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTime At { get; set; }
}

internal sealed class NexusUser
{
    public string Name = "";
    public bool Premium;
}

internal sealed class SelfUpdate
{
    public string Version = "", Tag = "", Notes = "", Page = "";
    public string? SetupUrl, ExeUrl, PluginUrl;
    public long SetupSize, ExeSize;
    public DateTime Date;
}

internal sealed class OnlineException : Exception
{
    public bool NeedsPremium;
    public OnlineException(string m, bool premium = false) : base(m) { NeedsPremium = premium; }
}

internal sealed class OnlineHub
{
    public const string NexusGame = "slimerancher2";
    public const int NexusGameId = 4823;
    public const string SelfRepo = "slitvin12/SR2ModManager";
    public const string ApiKeyPage = "https://next.nexusmods.com/settings/api-keys";

    /// Репозитории модов SR2, которые показываются всегда (кроме найденных поиском по темам).
    public static readonly string[] CuratedRepos =
    {
        "pyeight/SlimeRancher2Multiplayer", "ThatFinn/Starlight", "rylaix/LYCOREIA", "PieKing1215/SR2_Interpolator",
        "YLohkuhl/Variants", "Tr7nCatc4M3/SRML2", "markekraus/MoreYolkySlimes", "markekraus/NoFleeGoldSlime",
        "slitvin12/SR2-CreatorToolkit", "slitvin12/ClassicSlimes", "0PigPizza/PhosphorAlwaysActive",
    };
    private static readonly string[] SearchQueries = { "topic:slime-rancher-2", "topic:slimerancher2", "\"slime rancher 2\" melonloader" };
    private static readonly TimeSpan ListTtl = TimeSpan.FromHours(6), DetailsTtl = TimeSpan.FromHours(3);

    public static OnlineHub? Instance;

    private readonly ModStore _store;
    public List<OnlineMod> Nexus = new(), GitHub = new();
    public DateTime NexusAt, GitHubAt;
    public string? NexusError, GitHubError;
    public bool Loading;
    public Dictionary<string, ModOrigin> Origins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OnlineDetails> _details = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<OnlineDetails>> _detailsTasks = new(StringComparer.OrdinalIgnoreCase);
    public string ApiKey = "";
    public NexusUser? User;
    /// Списки или подробности изменились (вызывается в потоке окна).
    public event Action? Changed;

    public static readonly string AppVersion = FormatVersion(typeof(OnlineHub).Assembly.GetName().Version);
    private static string FormatVersion(Version? v) => v == null ? "1.0" : v.Build > 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";

    private static readonly HttpClient Api = MakeHttp(TimeSpan.FromSeconds(40));
    private static readonly HttpClient Dl = MakeHttp(Timeout.InfiniteTimeSpan);
    private static HttpClient MakeHttp(TimeSpan timeout)
    {
        var h = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli };
        var c = new HttpClient(h) { Timeout = timeout };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SR2ModManager/" + AppVersion + " (+https://github.com/" + SelfRepo + ")");
        return c;
    }

    internal static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public OnlineHub(ModStore store)
    {
        _store = store;
        LoadOrigins();
        ApiKey = LoadKey();
        LoadListCache();
    }

    public string CacheDir => Path.Combine(_store.ConfigDir, "cache");
    /// Версия формата кэша подробностей: при изменении разбора старые файлы просто не читаются.
    private const string DetailsVer = "-2";
    private string OriginsPath => Path.Combine(_store.ConfigDir, "sources.json");
    private string KeyPath => Path.Combine(_store.ConfigDir, "nexus.key");
    public string DownloadDir => _store.LibraryDir;
    public IEnumerable<OnlineMod> All => Nexus.Concat(GitHub);
    public bool HasKey => ApiKey.Length > 0;

    private void Notify() { try { Changed?.Invoke(); } catch { } }

    // ───────── кэш на диске ─────────

    private sealed class ListCache { public DateTime At; public List<OnlineMod> Mods = new(); }

    private void LoadListCache()
    {
        var n = ReadJson<ListCache>(Path.Combine(CacheDir, "nexus-mods.json"));
        if (n != null) { Nexus = n.Mods; NexusAt = n.At; }
        var g = ReadJson<ListCache>(Path.Combine(CacheDir, "github-mods.json"));
        if (g != null) { GitHub = g.Mods; GitHubAt = g.At; }
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null; }
        catch { return null; }
    }

    private static void WriteJson(string path, object value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, value.GetType(), Json), new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
        catch { }
    }

    private static string Hash(string s)
    {
        var b = SHA1.HashData(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(b, 0, 10).ToLowerInvariant();
    }

    // ───────── откуда поставлен мод ─────────

    private void LoadOrigins()
    {
        try
        {
            if (File.Exists(OriginsPath))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, ModOrigin>>(File.ReadAllText(OriginsPath), Json);
                if (d != null) Origins = new Dictionary<string, ModOrigin>(d, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { }
    }

    public void SaveOrigin(IEnumerable<string> ids, ModOrigin o)
    {
        foreach (var id in ids) Origins[id] = o;
        _matchCache.Clear();
        try
        {
            Directory.CreateDirectory(_store.ConfigDir);
            File.WriteAllText(OriginsPath, JsonSerializer.Serialize(Origins, new JsonSerializerOptions(Json) { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch { }
    }

    // ───────── личный ключ Nexus (зашифрован DPAPI для текущего пользователя Windows) ─────────

    private string LoadKey()
    {
        try
        {
            if (!File.Exists(KeyPath)) return "";
            var raw = Convert.FromBase64String(File.ReadAllText(KeyPath).Trim());
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser)).Trim();
        }
        catch { return ""; }
    }

    public void SetKey(string key)
    {
        ApiKey = (key ?? "").Trim();
        User = null;
        try
        {
            if (ApiKey.Length == 0) { if (File.Exists(KeyPath)) File.Delete(KeyPath); return; }
            Directory.CreateDirectory(_store.ConfigDir);
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(ApiKey), null, DataProtectionScope.CurrentUser);
            File.WriteAllText(KeyPath, Convert.ToBase64String(enc));
        }
        catch { }
    }

    public async Task<NexusUser> ValidateKey(string key, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.nexusmods.com/v1/users/validate.json");
        NexusHeaders(req, key);
        using var resp = await Api.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new OnlineException("Nexus Mods не принял ключ — проверьте, что скопирован весь ключ целиком.");
        if (!resp.IsSuccessStatusCode) throw new OnlineException("Nexus Mods: " + (int)resp.StatusCode + " " + Short(text));
        var j = JsonNode.Parse(text);
        var u = new NexusUser { Name = Str(j?["name"]), Premium = Bool(j?["is_premium"]) || Bool(j?["is_premium?"]) };
        if (key == ApiKey) User = u;
        return u;
    }

    private static void NexusHeaders(HttpRequestMessage req, string? key)
    {
        req.Headers.TryAddWithoutValidation("Application-Name", "SR2ModManager");
        req.Headers.TryAddWithoutValidation("Application-Version", AppVersion);
        if (!string.IsNullOrEmpty(key)) req.Headers.TryAddWithoutValidation("apikey", key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    // ───────── JSON ─────────

    internal static string Str(JsonNode? n)
    {
        try { return n == null ? "" : n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() ?? "" : n.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? n.ToJsonString() : ""; }
        catch { return ""; }
    }

    internal static long Num(JsonNode? n)
    {
        try
        {
            if (n == null) return 0;
            if (n.GetValueKind() == JsonValueKind.Number) return (long)n.GetValue<double>();
            return long.TryParse(Str(n), out var v) ? v : 0;
        }
        catch { return 0; }
    }

    internal static bool Bool(JsonNode? n)
    {
        try { return n != null && (n.GetValueKind() == JsonValueKind.True || n.GetValueKind() == JsonValueKind.Number && n.GetValue<double>() != 0); }
        catch { return false; }
    }

    internal static DateTime Date(JsonNode? n)
    {
        try
        {
            if (n == null) return default;
            if (n.GetValueKind() == JsonValueKind.Number) return DateTimeOffset.FromUnixTimeSeconds((long)n.GetValue<double>()).LocalDateTime;
            return DateTime.TryParse(Str(n), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToLocalTime() : default;
        }
        catch { return default; }
    }

    private static string Short(string s)
    {
        s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        try { var j = JsonNode.Parse(s); string m = Str(j?["message"]); if (m.Length > 0) s = m; } catch { }
        return s.Length > 200 ? s.Substring(0, 200) + "…" : s;
    }

    // ───────── Nexus Mods ─────────

    private async Task<JsonNode?> Graph(string query, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.nexusmods.com/v2/graphql");
        NexusHeaders(req, null);
        req.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { ["query"] = query }), Encoding.UTF8, "application/json");
        using var resp = await Api.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new OnlineException("Nexus Mods: " + (int)resp.StatusCode + " " + Short(text));
        var root = JsonNode.Parse(text);
        var data = root?["data"];
        if (data == null)
        {
            string err = root?["errors"] is JsonArray a && a.Count > 0 ? Str(a[0]?["message"]) : "пустой ответ";
            throw new OnlineException("Nexus Mods: " + err);
        }
        return data;
    }

    private async Task<List<OnlineMod>> LoadNexus(CancellationToken ct)
    {
        var list = new List<OnlineMod>();
        for (int offset = 0; offset < 2000; offset += 100)
        {
            string q = "query { mods(filter:{gameDomainName:[{value:\"" + NexusGame + "\"}]}, sort:[{downloads:{direction:DESC}}], count:100, offset:" + offset
                + ") { totalCount nodes { modId name summary version author downloads endorsements updatedAt createdAt pictureUrl thumbnailUrl uploader { name } modCategory { name } } } }";
            var d = await Graph(q, ct);
            var nodes = d?["mods"]?["nodes"] as JsonArray;
            if (nodes == null) break;
            foreach (var n in nodes)
            {
                if (n == null) continue;
                int id = (int)Num(n["modId"]);
                if (id <= 0) continue;
                string author = Str(n["author"]);
                if (author.Length == 0) author = Str(n["uploader"]?["name"]);
                list.Add(new OnlineMod
                {
                    Source = "nexus", NexusId = id, Name = WebUtility.HtmlDecode(Str(n["name"])).Trim(), Summary = WebUtility.HtmlDecode(Str(n["summary"])).Trim(),
                    Version = Str(n["version"]).Trim(), Author = WebUtility.HtmlDecode(author), Downloads = Num(n["downloads"]), Endorsements = (int)Num(n["endorsements"]),
                    Updated = Date(n["updatedAt"]), Picture = Str(n["pictureUrl"]), Thumb = Str(n["thumbnailUrl"]), Category = Str(n["modCategory"]?["name"]),
                    Page = "https://www.nexusmods.com/" + NexusGame + "/mods/" + id,
                });
            }
            long total = Num(d?["mods"]?["totalCount"]);
            if (nodes.Count < 100 || list.Count >= total) break;
        }
        return list;
    }

    private async Task<OnlineDetails> LoadNexusDetails(OnlineMod m, CancellationToken ct)
    {
        string q = "query { mod(modId:" + m.NexusId + ", gameId:" + NexusGameId + ") { description version pictureUrl } modFiles(modId:" + m.NexusId + ", gameId:" + NexusGameId
            + ") { fileId name version category date sizeInBytes primary uri description } }";
        var d = await Graph(q, ct);
        var det = new OnlineDetails { At = DateTime.Now };
        string desc = Str(d?["mod"]?["description"]);
        det.LatestVersion = Str(d?["mod"]?["version"]);
        var text = Markup.FromBBCode(desc);
        det.Description = text.Text;
        det.Links = text.Links;
        if (m.Picture.Length > 0) det.Images.Add(m.Picture);
        foreach (var i in text.Images) if (!det.Images.Contains(i)) det.Images.Add(i);
        if (d?["modFiles"] is JsonArray files)
            foreach (var f in files)
            {
                if (f == null) continue;
                var of = new OnlineFile
                {
                    NexusFileId = (int)Num(f["fileId"]), Name = WebUtility.HtmlDecode(Str(f["name"])), Version = Str(f["version"]).Trim(), Category = Str(f["category"]).ToUpperInvariant(),
                    Date = Date(f["date"]), Size = Num(f["sizeInBytes"]), Primary = Num(f["primary"]) != 0, FileName = NexusUriName(Str(f["uri"])),
                    Description = Markup.FromBBCode(Str(f["description"])).Text,
                };
                if (of.Category == "DELETED") continue;
                det.Files.Add(of);
            }
        // настоящие имена файлов (CreatorToolkit-199-0-8-5-….zip) — из v1 API; нужен любой ключ, Premium не обязателен
        if (HasKey && det.Files.Any(f => f.NameUnknown))
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.nexusmods.com/v1/games/{NexusGame}/mods/{m.NexusId}/files.json");
                NexusHeaders(req, ApiKey);
                using var resp = await Api.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode && JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["files"] is JsonArray v1)
                    foreach (var x in v1)
                    {
                        int id = (int)Num(x?["file_id"]);
                        string fn = Str(x?["file_name"]);
                        var of = det.Files.FirstOrDefault(f => f.NexusFileId == id);
                        if (of != null && of.NameUnknown && fn.Length > 0) of.FileName = fn;
                    }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* без имён — узнаем при скачивании */ }
        det.Files = det.Files.OrderBy(f => f.IsOld).ThenByDescending(f => f.Primary).ThenBy(f => f.Category == "MAIN" ? 0 : 1).ThenByDescending(f => f.Date).ToList();
        return det;
    }

    /// uri из GraphQL: у старых файлов это имя («Mod-60-3-5-1700000000.zip»), у новых — путь хранилища без расширения.
    private static string NexusUriName(string uri)
    {
        string n = uri.Replace('\\', '/');
        n = n.Substring(n.LastIndexOf('/') + 1);
        string ext = Path.GetExtension(n).ToLowerInvariant();
        return ext is ".zip" or ".dll" or ".7z" or ".rar" ? n : "";
    }

    /// Ссылка на скачивание с серверов Nexus. Без Premium нужны key и expires из ссылки nxm:// (кнопка на сайте).
    public async Task<string> NexusDownloadUrl(int modId, int fileId, string? nxmKey, string? expires, CancellationToken ct)
    {
        if (!HasKey) throw new OnlineException("Нужен личный API-ключ Nexus Mods.");
        string url = $"https://api.nexusmods.com/v1/games/{NexusGame}/mods/{modId}/files/{fileId}/download_link.json";
        if (!string.IsNullOrEmpty(nxmKey)) url += "?key=" + Uri.EscapeDataString(nxmKey) + "&expires=" + Uri.EscapeDataString(expires ?? "");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        NexusHeaders(req, ApiKey);
        using var resp = await Api.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Forbidden) throw new OnlineException("Nexus Mods даёт скачивать прямо из программ только с Premium. Без него — кнопкой на сайте.", true);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new OnlineException("Nexus Mods не принял API-ключ — введите его заново.");
        if ((int)resp.StatusCode == 410) throw new OnlineException("Ссылка с сайта устарела — нажмите кнопку скачивания на Nexus ещё раз.");
        if (!resp.IsSuccessStatusCode) throw new OnlineException("Nexus Mods: " + (int)resp.StatusCode + " " + Short(text));
        if (JsonNode.Parse(text) is JsonArray a && a.Count > 0)
        {
            string u = Str(a[0]?["URI"]);
            if (u.Length > 0) return u;
        }
        throw new OnlineException("Nexus Mods не вернул ссылку на файл.");
    }

    // ───────── GitHub ─────────

    private async Task<JsonNode?> GitHubGet(string path, CancellationToken ct, bool raw = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/" + path.TrimStart('/'));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(raw ? "application/vnd.github.raw" : "application/vnd.github+json"));
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        using var resp = await Api.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
        {
            string reset = resp.Headers.TryGetValues("X-RateLimit-Reset", out var v) ? v.FirstOrDefault() ?? "" : "";
            string when = long.TryParse(reset, out var r) ? " — снова можно в " + DateTimeOffset.FromUnixTimeSeconds(r).LocalDateTime.ToString("HH:mm") : "";
            throw new OnlineException("GitHub временно ограничил запросы без входа (60 в час)" + when + ".");
        }
        if (!resp.IsSuccessStatusCode) throw new OnlineException("GitHub: " + (int)resp.StatusCode + " " + Short(text));
        return raw ? JsonValue.Create(text) : JsonNode.Parse(text);
    }

    private static OnlineMod RepoMod(JsonNode r)
    {
        string full = Str(r["full_name"]);
        string name = Str(r["name"]);
        return new OnlineMod
        {
            Source = "github", Repo = full, Name = Pretty(name), Summary = Str(r["description"]).Trim(), Author = Str(r["owner"]?["login"]),
            Stars = (int)Num(r["stargazers_count"]), Updated = Date(r["pushed_at"]), Page = Str(r["html_url"]), Branch = Str(r["default_branch"]),
            Thumb = Str(r["owner"]?["avatar_url"]),
        };
    }

    /// «SR2_Interpolator» → «SR2 Interpolator», «SlimeRancher2Multiplayer» — как есть.
    private static string Pretty(string repo) => repo.Replace('_', ' ').Replace('-', ' ').Trim();

    private async Task<List<OnlineMod>> LoadGitHub(IEnumerable<string> extra, CancellationToken ct)
    {
        var map = new Dictionary<string, OnlineMod>(StringComparer.OrdinalIgnoreCase);
        var curated = CuratedRepos.Concat(extra ?? Array.Empty<string>()).Where(r => r.Contains('/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Exception? last = null;
        foreach (var q in SearchQueries)
        {
            try
            {
                var j = await GitHubGet("search/repositories?q=" + Uri.EscapeDataString(q) + "&sort=stars&per_page=50", ct);
                if (j?["items"] is JsonArray items)
                    foreach (var it in items)
                    {
                        if (it == null || Bool(it["archived"]) && !curated.Contains(Str(it["full_name"]), StringComparer.OrdinalIgnoreCase)) continue;
                        var m = RepoMod(it);
                        if (m.Repo.Equals(SelfRepo, StringComparison.OrdinalIgnoreCase)) continue;
                        map[m.Repo] = m;
                    }
            }
            catch (Exception e) { last = e; }
        }
        foreach (var full in curated)
        {
            if (map.TryGetValue(full, out var have)) { have.Curated = true; continue; }
            try
            {
                var r = await GitHubGet("repos/" + full, ct);
                if (r != null) { var m = RepoMod(r); m.Curated = true; map[m.Repo] = m; }
            }
            catch (Exception e) { last = e; break; }
        }
        if (map.Count == 0 && last != null) throw last;
        // версии — из прошлых подробностей (запрос релизов — только при открытии мода, чтобы не тратить лимит GitHub)
        foreach (var m in map.Values)
            if (_details.TryGetValue(m.Key, out var d) && d.LatestVersion.Length > 0) m.Version = d.LatestVersion;
            else if (GitHub.FirstOrDefault(x => x.Key == m.Key) is { } old && old.Version.Length > 0) m.Version = old.Version;
        return map.Values.OrderByDescending(m => m.Curated).ThenByDescending(m => m.Stars).ThenBy(m => m.Name).ToList();
    }

    private static readonly Regex VersionRx = new(@"v?(\d+(?:\.\d+){1,3}(?:[-_.]?[a-z]+\d*)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// «Beta_0.3.9» → «0.3.9», «v1.2.0» → «1.2.0».
    public static string VersionFrom(string tag, string name)
    {
        foreach (var s in new[] { tag, name })
        {
            var m = VersionRx.Match(s ?? "");
            if (m.Success) return m.Groups[1].Value;
        }
        return (tag ?? "").TrimStart('v', 'V');
    }

    private async Task<OnlineDetails> LoadGitHubDetails(OnlineMod m, CancellationToken ct)
    {
        var det = new OnlineDetails { At = DateTime.Now };
        var rel = await GitHubGet("repos/" + m.Repo + "/releases?per_page=8", ct) as JsonArray;
        bool first = true;
        foreach (var r in rel ?? new JsonArray())
        {
            if (r == null || Bool(r["draft"])) continue;
            bool pre = Bool(r["prerelease"]);
            string tag = Str(r["tag_name"]), ver = VersionFrom(tag, Str(r["name"]));
            var date = Date(r["published_at"]);
            bool latest = first;
            if (first)
            {
                det.LatestVersion = ver;
                det.Notes = Markup.FromMarkdown(Str(r["body"]), m.Repo, m.Branch).Text;
                first = false;
            }
            if (r["assets"] is JsonArray assets)
                foreach (var a in assets)
                {
                    if (a == null) continue;
                    det.Files.Add(new OnlineFile
                    {
                        Name = Str(r["name"]).Length > 0 ? Str(r["name"]) : tag, Version = ver, FileName = Str(a["name"]), Size = Num(a["size"]), Date = date,
                        Url = Str(a["browser_download_url"]), Downloads = Num(a["download_count"]), Category = latest ? (pre ? "PRERELEASE" : "LATEST") : "OLD",
                        Primary = latest, Description = latest ? "" : tag,
                    });
                }
        }
        // README: описание, картинки и ссылки
        try
        {
            var readme = await GitHubGet("repos/" + m.Repo + "/readme", ct, true);
            var md = Markup.FromMarkdown(readme == null ? "" : Str(readme), m.Repo, m.Branch);
            det.Description = md.Text;
            det.Images = md.Images;
            det.Links = md.Links;
        }
        catch when (det.Files.Count > 0) { }
        if (det.Description.Length == 0) det.Description = m.Summary;
        if (det.LatestVersion.Length > 0) m.Version = det.LatestVersion;
        return det;
    }

    // ───────── списки и подробности ─────────

    public bool ListsStale => (DateTime.Now - NexusAt) > ListTtl || (DateTime.Now - GitHubAt) > ListTtl;

    /// Загрузить списки (из кэша, если свежие; force — заново).
    public async Task Refresh(bool force, IEnumerable<string>? extraRepos = null, CancellationToken ct = default)
    {
        if (Loading) return;
        Loading = true;
        Notify();
        try
        {
            var tn = !force && Nexus.Count > 0 && DateTime.Now - NexusAt < ListTtl ? null : LoadNexus(ct);
            var tg = !force && GitHub.Count > 0 && DateTime.Now - GitHubAt < ListTtl ? null : LoadGitHub(extraRepos ?? Array.Empty<string>(), ct);
            if (tn != null)
                try { Nexus = await tn; NexusAt = DateTime.Now; NexusError = null; WriteJson(Path.Combine(CacheDir, "nexus-mods.json"), new ListCache { At = NexusAt, Mods = Nexus }); }
                catch (Exception e) { NexusError = Friendly(e); }
            if (tg != null)
                try { GitHub = await tg; GitHubAt = DateTime.Now; GitHubError = null; WriteJson(Path.Combine(CacheDir, "github-mods.json"), new ListCache { At = GitHubAt, Mods = GitHub }); }
                catch (Exception e) { GitHubError = Friendly(e); }
            _matchCache.Clear();
        }
        finally { Loading = false; Notify(); }
    }

    public static string Friendly(Exception e) => e switch
    {
        OnlineException o => o.Message,
        TaskCanceledException => "сервер не ответил вовремя",
        HttpRequestException h => "нет связи с сервером" + (h.Message.Length > 0 ? " (" + h.Message + ")" : ""),
        _ => e.Message,
    };

    public OnlineDetails? CachedDetails(OnlineMod m) => _details.TryGetValue(m.Key, out var d) ? d : null;

    public Task<OnlineDetails> Details(OnlineMod m, bool force = false, CancellationToken ct = default)
    {
        string key = m.Key;
        if (!force && _details.TryGetValue(key, out var have) && DateTime.Now - have.At < DetailsTtl) return Task.FromResult(have);
        if (!force)
        {
            var disk = ReadJson<OnlineDetails>(Path.Combine(CacheDir, "details", Hash(key) + DetailsVer + ".json"));
            if (disk != null && DateTime.Now - disk.At < DetailsTtl)
            {
                _details[key] = disk;
                if (disk.LatestVersion.Length > 0 && m.Source == "github") m.Version = disk.LatestVersion;
                return Task.FromResult(disk);
            }
        }
        if (_detailsTasks.TryGetValue(key, out var running)) return running;
        var t = LoadDetailsCore(m, ct);
        _detailsTasks[key] = t;
        return t;
    }

    private async Task<OnlineDetails> LoadDetailsCore(OnlineMod m, CancellationToken ct)
    {
        try
        {
            var d = m.Source == "nexus" ? await LoadNexusDetails(m, ct) : await LoadGitHubDetails(m, ct);
            _details[m.Key] = d;
            WriteJson(Path.Combine(CacheDir, "details", Hash(m.Key) + DetailsVer + ".json"), d);
            if (m.Source == "github") WriteJson(Path.Combine(CacheDir, "github-mods.json"), new ListCache { At = GitHubAt, Mods = GitHub });
            Notify();
            return d;
        }
        finally { _detailsTasks.Remove(m.Key); }
    }

    // ───────── установленные моды ↔ моды в интернете ─────────

    private readonly Dictionary<string, OnlineMod?> _matchCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex NexusLinkRx = new(@"nexusmods\.com/slimerancher2/mods/(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex GitHubLinkRx = new(@"github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public OnlineMod? FindNexus(int id) => Nexus.FirstOrDefault(x => x.NexusId == id);
    public OnlineMod? FindRepo(string repo) => GitHub.FirstOrDefault(x => x.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase));

    /// Страница мода в интернете: откуда его ставили, ссылка из DLL, справочник модов Nexus, совпадение названия.
    public OnlineMod? Match(ModEntry m)
    {
        if (m == null) return null;
        string ck = m.Id + "|" + m.Name + "|" + m.Version;
        if (_matchCache.TryGetValue(ck, out var hit)) return hit;
        var r = MatchCore(m);
        _matchCache[ck] = r;
        return r;
    }

    private OnlineMod? MatchCore(ModEntry m)
    {
        if (Origins.TryGetValue(m.Id, out var o))
        {
            var x = o.Source == "nexus" ? FindNexus(o.NexusId) : FindRepo(o.Repo);
            if (x != null) return x;
            if (o.Source == "nexus" && o.NexusId > 0) return Stub("nexus", o.NexusId, "", m);
            if (o.Source == "github" && o.Repo.Length > 0) return Stub("github", 0, o.Repo, m);
        }
        var link = m.Link ?? "";
        var nl = NexusLinkRx.Match(link);
        if (nl.Success && int.TryParse(nl.Groups[1].Value, out int nid)) return FindNexus(nid) ?? Stub("nexus", nid, "", m);
        // ссылка на GitHub: репозиторий из списка — он; нет в списке — сначала поискать тот же мод на Nexus по названию
        string? ghRepo = null;
        var gl = GitHubLinkRx.Match(link);
        if (gl.Success)
        {
            string repo = gl.Groups[1].Value.TrimEnd('.');
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
            var found = FindRepo(repo);
            if (found != null) return found;
            ghRepo = repo;
        }
        var km = KnownMods.Find(m.Name, m.AssemblyName, m.Id);
        if (km != null && FindNexus(km.NexusId) is { } kn) return kn;
        var keys = new[] { m.Name, m.AssemblyName, m.Id }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(KnownMods.Norm).Where(k => k.Length >= 4).ToHashSet();
        if (keys.Count > 0)
        {
            var byName = Nexus.Where(x => keys.Contains(KnownMods.Norm(x.Name))).ToList();
            if (byName.Count == 1) return byName[0];
            var byRepo = GitHub.Where(x => keys.Contains(KnownMods.Norm(x.Repo.Split('/').Last())) || keys.Contains(KnownMods.Norm(x.Name))).ToList();
            if (byRepo.Count == 1) return byRepo[0];
        }
        if (ghRepo != null) return Stub("github", 0, ghRepo, m);
        if (km != null) return Stub("nexus", km.NexusId, "", m, km.Name);
        return null;
    }

    private static OnlineMod Stub(string source, int nexusId, string repo, ModEntry m, string? name = null) => new()
    {
        Source = source, NexusId = nexusId, Repo = repo, Name = name ?? (string.IsNullOrEmpty(m.Name) ? m.Id : m.Name), Author = m.Author,
        Page = source == "nexus" ? "https://www.nexusmods.com/" + NexusGame + "/mods/" + nexusId : "https://github.com/" + repo,
    };

    /// Тот же мод в другом источнике (Nexus ↔ GitHub): например, ставили с GitHub, а в списке Nexus он тоже есть.
    public OnlineMod? Twin(ModEntry m)
    {
        var main = Match(m);
        if (main == null) return null;
        string ck = "twin|" + m.Id + "|" + m.Name + "|" + m.Version;
        if (_matchCache.TryGetValue(ck, out var hit)) return hit;
        OnlineMod? r = null;
        var keys = new[] { m.Name, m.AssemblyName, m.Id, main.Name }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(KnownMods.Norm).Where(k => k.Length >= 4).ToHashSet();
        if (main.Source == "github")
        {
            var km = KnownMods.Find(m.Name, m.AssemblyName, m.Id);
            r = km != null ? FindNexus(km.NexusId) : null;
            if (r == null && keys.Count > 0)
            {
                var byName = Nexus.Where(x => keys.Contains(KnownMods.Norm(x.Name))).ToList();
                if (byName.Count == 1) r = byName[0];
            }
        }
        else
        {
            var gl = GitHubLinkRx.Match(m.Link ?? "");
            if (gl.Success) r = FindRepo(gl.Groups[1].Value.TrimEnd('.'));
            if (r == null && keys.Count > 0)
            {
                var byRepo = GitHub.Where(x => keys.Contains(KnownMods.Norm(x.Repo.Split('/').Last())) || keys.Contains(KnownMods.Norm(x.Name))).ToList();
                if (byRepo.Count == 1) r = byRepo[0];
            }
        }
        if (r != null && r.Key == main.Key) r = null;
        _matchCache[ck] = r;
        return r;
    }

    /// Установленный мод, который соответствует моду в интернете (для меток «установлен» в окне загрузок).
    public ModEntry? InstalledFor(OnlineMod om, IEnumerable<ModEntry> mods)
    {
        foreach (var m in mods)
        {
            var x = Match(m);
            if (x != null && x.Key == om.Key) return m;
        }
        foreach (var m in mods)
            if (Twin(m) is { } t && t.Key == om.Key) return m;
        return null;
    }

    /// Новая версия установленного мода в интернете (null — нет или не знаем).
    public UpdateInfo? UpdateFor(ModEntry m) => UpdateFrom(m, Match(m));

    /// Новее ли версия на этой странице, чем установленная (для «двойника» с другого сайта — тоже).
    public UpdateInfo? UpdateFrom(ModEntry m, OnlineMod? om)
    {
        if (m.Available) return null;
        if (om == null || om.Version.Length == 0 || !Nexus.Contains(om) && !GitHub.Contains(om)) return null;
        // ставили из интернета именно эту версию — даже если в DLL автор написал другую, обновления нет
        if (Origins.TryGetValue(m.Id, out var o) && o.Source == om.Source && o.Version.Length > 0 && VersionUtil.Compare(o.Version, om.Version) >= 0) return null;
        if (string.IsNullOrWhiteSpace(m.Version) || !VersionUtil.IsNewer(om.Version, m.Version)) return null;
        return new UpdateInfo { Id = m.Id, Current = m.Version, Version = om.Version, Kind = "online", Online = om, Reason = om.SourceName };
    }

    /// Для модов с GitHub версия известна только из релизов: подтянуть её для установленных (немного запросов).
    public async Task RefreshInstalledVersions(IEnumerable<ModEntry> mods, CancellationToken ct = default)
    {
        var todo = mods.Select(Match).Where(x => x != null && x.Source == "github" && GitHub.Contains(x) && CachedDetails(x) == null).Distinct().Take(8).ToList();
        foreach (var om in todo)
        {
            try { await Details(om!, false, ct); } catch { }
        }
    }

    // ───────── картинки ─────────

    private readonly ConcurrentDictionary<string, Image?> _images = new();
    private readonly ConcurrentDictionary<string, Task<Image?>> _imageTasks = new();

    /// Картинка из кэша (память, диск) или null — тогда она грузится, и по готовности вызывается ready (в потоке окна).
    public Image? TryImage(string? url, Action? ready)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (_images.TryGetValue(url, out var img)) return img;
        var ctx = SynchronizationContext.Current;
        var t = _imageTasks.GetOrAdd(url, u => Task.Run(() => LoadImage(u)));
        if (ready != null)
            t.ContinueWith(_ => { if (ctx != null) ctx.Post(__ => ready(), null); else ready(); }, TaskScheduler.Default);
        return null;
    }

    private async Task<Image?> LoadImage(string url)
    {
        Image? img = null;
        try
        {
            string dir = Path.Combine(CacheDir, "img");
            string path = Path.Combine(dir, Hash(url) + ".bin");
            byte[]? data = null;
            if (File.Exists(path)) data = await File.ReadAllBytesAsync(path);
            else
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var resp = await Api.GetAsync(url, cts.Token);
                if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength is null or < 12_000_000)
                {
                    data = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                    Directory.CreateDirectory(dir);
                    await File.WriteAllBytesAsync(path, data);
                }
            }
            if (data != null && data.Length > 0)
            {
                // Nexus отдаёт картинки в WebP — GDI+ его не читает, а WIC (кодек Windows) — да
                bool webp = data.Length > 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';
                using var ms = new MemoryStream(data);
                Image? decoded = null;
                if (!webp) try { decoded = Image.FromStream(ms); } catch { decoded = null; }
                decoded ??= File.Exists(path) ? Wic.Decode(path) : null;
                if (decoded == null) throw new InvalidDataException("формат картинки не поддерживается");
                using var raw = decoded;
                // крупные картинки — уменьшить сразу: окну больше 900 px по ширине не нужно
                int w = raw.Width, h = raw.Height;
                double k = Math.Min(1.0, 960.0 / Math.Max(1, w));
                var bmp = new Bitmap(Math.Max(1, (int)(w * k)), Math.Max(1, (int)(h * k)));
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(raw, 0, 0, bmp.Width, bmp.Height);
                }
                img = bmp;
            }
        }
        catch { img = null; } // svg, webp и прочее, что GDI+ не понимает, — просто без картинки
        _images[url] = img;
        _imageTasks.TryRemove(url, out _);
        return img;
    }

    // ───────── скачивание ─────────

    /// Скачать файл в ModManager\Library (заменяя одноимённый). progress — (скачано, всего; всего = -1, если неизвестно).
    public async Task<string> Download(string url, string fileName, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(DownloadDir);
        string dst, part;
        using (var resp = await Dl.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if (!resp.IsSuccessStatusCode) throw new OnlineException("сервер ответил " + (int)resp.StatusCode + " " + resp.ReasonPhrase);
            // имя: заданное, из Content-Disposition или из адреса (после переадресаций)
            string? cd = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName;
            string final = resp.RequestMessage?.RequestUri?.LocalPath ?? new Uri(url).LocalPath;
            string raw = !string.IsNullOrWhiteSpace(fileName) ? fileName : !string.IsNullOrWhiteSpace(cd) ? cd.Trim('"', ' ') : Uri.UnescapeDataString(Path.GetFileName(final));
            string name = Shell.SafeFileName(raw);
            if (name.Length == 0 || Path.GetExtension(name).Length == 0) name = (name.Length > 0 ? name : "mod-" + Hash(url)) + (resp.Content.Headers.ContentType?.MediaType == "application/x-msdownload" ? ".dll" : ".zip");
            dst = Path.Combine(DownloadDir, name); part = dst + ".part";
            long total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buf = new byte[81920];
                long done = 0;
                var sw = Stopwatch.StartNew();
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (sw.ElapsedMilliseconds > 120) { sw.Restart(); progress?.Report((done, total)); }
                }
                progress?.Report((done, total));
            }
        }
        File.Move(part, dst, true);
        return dst;
    }

    // ───────── nxm:// ─────────

    public sealed class NxmLink { public string Game = ""; public int ModId, FileId; public string Key = "", Expires = "", UserId = ""; }

    /// nxm://slimerancher2/mods/60/files/1234?key=…&expires=…&user_id=…
    public static NxmLink? ParseNxm(string url)
    {
        try
        {
            var u = new Uri(url.Trim());
            if (!u.Scheme.Equals("nxm", StringComparison.OrdinalIgnoreCase)) return null;
            var seg = u.AbsolutePath.Trim('/').Split('/');
            if (seg.Length < 4 || !seg[0].Equals("mods", StringComparison.OrdinalIgnoreCase) || !seg[2].Equals("files", StringComparison.OrdinalIgnoreCase)) return null;
            var q = (u.Query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2)).ToDictionary(p => p[0].ToLowerInvariant(), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");
            var l = new NxmLink { Game = u.Host, ModId = int.Parse(seg[1]), FileId = int.Parse(seg[3]) };
            l.Key = q.TryGetValue("key", out var k) ? k : "";
            l.Expires = q.TryGetValue("expires", out var e) ? e : "";
            l.UserId = q.TryGetValue("user_id", out var id) ? id : "";
            return l;
        }
        catch { return null; }
    }

    private const string NxmKey = @"Software\Classes\nxm";

    /// Кто сейчас открывает ссылки nxm:// (путь к программе или null).
    public static string? NxmHandler()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(NxmKey + @"\shell\open\command")
                          ?? Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"nxm\shell\open\command");
            return k?.GetValue("") as string;
        }
        catch { return null; }
    }

    public static bool NxmIsOurs()
    {
        string? h = NxmHandler();
        string exe = Environment.ProcessPath ?? "";
        return h != null && exe.Length > 0 && h.IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static string? RegisterNxm()
    {
        try
        {
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("не найден путь к программе");
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(NxmKey);
            k.SetValue("", "URL:NXM Protocol");
            k.SetValue("URL Protocol", "");
            using (var ic = k.CreateSubKey("DefaultIcon")) ic.SetValue("", "\"" + exe + "\",0");
            using (var c = k.CreateSubKey(@"shell\open\command")) c.SetValue("", "\"" + exe + "\" --nxm \"%1\"");
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    public static string? UnregisterNxm()
    {
        try { if (NxmIsOurs()) Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(NxmKey, false); return null; }
        catch (Exception e) { return e.Message; }
    }

    // ───────── обновление самого менеджера ─────────

    private sealed class SelfCache { public DateTime At; public SelfUpdate? Update; public string Error = ""; }

    /// Последний релиз менеджера на GitHub, если он новее текущей версии (кэш на 6 часов).
    public async Task<SelfUpdate?> CheckSelf(bool force, CancellationToken ct = default)
    {
        string path = Path.Combine(CacheDir, "self-update.json");
        var c = force ? null : ReadJson<SelfCache>(path);
        SelfUpdate? u;
        if (c != null && DateTime.Now - c.At < ListTtl) u = c.Update;
        else
        {
            u = null;
            var list = await GitHubGet("repos/" + SelfRepo + "/releases?per_page=6", ct) as JsonArray;
            foreach (var r in list ?? new JsonArray())
            {
                if (r == null || Bool(r["draft"]) || Bool(r["prerelease"])) continue;
                string tag = Str(r["tag_name"]);
                u = new SelfUpdate
                {
                    Tag = tag, Version = VersionFrom(tag, Str(r["name"])), Notes = Markup.FromMarkdown(Str(r["body"]), SelfRepo, "main").Text,
                    Page = Str(r["html_url"]), Date = Date(r["published_at"]),
                };
                if (r["assets"] is JsonArray assets)
                    foreach (var a in assets)
                    {
                        string n = Str(a?["name"]), url = Str(a?["browser_download_url"]);
                        long size = Num(a?["size"]);
                        if (n.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase)) { u.SetupUrl = url; u.SetupSize = size; }
                        else if (n.Equals("SR2ModLauncher.exe", StringComparison.OrdinalIgnoreCase)) { u.ExeUrl = url; u.ExeSize = size; }
                        else if (n.Equals("SR2ModManager.dll", StringComparison.OrdinalIgnoreCase)) u.PluginUrl = url;
                    }
                break;
            }
            WriteJson(path, new SelfCache { At = DateTime.Now, Update = u });
        }
        if (u == null || !VersionUtil.IsNewer(u.Version, AppVersion)) return null;
        if (u.SetupUrl == null && u.ExeUrl == null) return null;
        return u;
    }

    /// Лаунчер со встроенной средой .NET (большой файл) — его обновляет только установщик.
    public static bool IsSelfContained
    {
        get { try { return new FileInfo(Environment.ProcessPath ?? "").Length > 20L * 1024 * 1024; } catch { return true; } }
    }

    /// Скачать и поставить новую версию. Возвращает процесс, который надо дождаться (или null — новый лаунчер
    /// уже на месте и запущен); после этого текущее окно нужно закрыть.
    public async Task ApplySelf(SelfUpdate u, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        string exe = Environment.ProcessPath ?? throw new OnlineException("не найден путь к лаунчеру");
        string upd = Path.Combine(_store.ManagerDir, "update");
        Directory.CreateDirectory(upd);
        if (!IsSelfContained && u.ExeUrl != null)
        {   // компактный лаунчер: заменить exe (работающий файл можно переименовать) и подложить плагин
            string tmp = await DownloadTo(u.ExeUrl, Path.Combine(upd, "SR2ModLauncher.new.exe"), progress, ct);
            var fi = new FileInfo(tmp);
            using (var fs = File.OpenRead(tmp)) { if (fi.Length < 100_000 || fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new OnlineException("скачанный файл не похож на программу"); }
            if (u.PluginUrl != null)
            {
                string plug = await DownloadTo(u.PluginUrl, _store.StagedPluginPath + ".part", null, ct);
                File.Move(plug, _store.StagedPluginPath, true);
            }
            string old = exe + ".old";
            try { if (File.Exists(old)) File.Delete(old); } catch { old = exe + ".old-" + DateTime.Now.ToString("yyyyMMddHHmmss"); }
            File.Move(exe, old);
            try { File.Move(tmp, exe); }
            catch { File.Move(old, exe); throw; }
            Process.Start(new ProcessStartInfo(exe, "--updated " + AppVersion) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
            return;
        }
        if (u.SetupUrl == null) throw new OnlineException("в релизе нет установщика");
        string setup = await DownloadTo(u.SetupUrl, Path.Combine(upd, "SR2ModManager_Setup.exe"), progress, ct);
        string log = Path.Combine(upd, "setup.log");
        // установщик ждёт, пока это окно закроется, ставит тихо и снова открывает лаунчер
        string script = Path.Combine(upd, "update.ps1");
        string body = "$ErrorActionPreference = 'SilentlyContinue'\r\n"
            + "Wait-Process -Id " + Environment.ProcessId + " -Timeout 60\r\n"
            + "Start-Sleep -Milliseconds 500\r\n"
            + "$a = '--quiet --dir \"" + _store.GameDir.TrimEnd('\\').Replace("'", "''") + "\" --no-shortcut --log \"" + log.Replace("'", "''") + "\"'\r\n"
            + "Start-Process -FilePath " + PsQ(setup) + " -ArgumentList $a -Wait\r\n"
            + "Start-Process -FilePath " + PsQ(exe) + " -ArgumentList '--updated " + AppVersion + "'\r\n";
        File.WriteAllText(script, body, new UTF8Encoding(true));
        Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"")
        { UseShellExecute = false, CreateNoWindow = true });
    }

    private static string PsQ(string s) => "'" + s.Replace("'", "''") + "'";

    private async Task<string> DownloadTo(string url, string path, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        using var resp = await Dl.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) throw new OnlineException("GitHub ответил " + (int)resp.StatusCode);
        long total = resp.Content.Headers.ContentLength ?? -1;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
        {
            var buf = new byte[81920];
            long done = 0;
            var sw = Stopwatch.StartNew();
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (sw.ElapsedMilliseconds > 150) { sw.Restart(); progress?.Report((done, total)); }
            }
            progress?.Report((done, total));
        }
        return path;
    }
}

/// Описание мода из BBCode (Nexus) или Markdown (GitHub) — в простой текст, плюс картинки и ссылки.
internal static class Markup
{
    public sealed class Result { public string Text = ""; public List<string> Images = new(); public List<WebLink> Links = new(); }

    private static readonly string[] JunkImages = { "shields.io", "buymeacoffee", "ko-fi", "kofi", "paypal", "patreon", "discordapp.com/api/guilds", "badge", "/badges/", "img.icons8", "githubusercontent.com/u/" };

    private static bool GoodImage(string url)
    {
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        string l = url.ToLowerInvariant();
        if (JunkImages.Any(l.Contains)) return false;
        return !l.EndsWith(".svg") && !l.Contains(".svg?");
    }

    private static void AddLink(Result r, string text, string url)
    {
        url = WebUtility.HtmlDecode(url.Trim());
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || r.Links.Any(l => l.Url == url) || r.Links.Count >= 12) return;
        text = Regex.Replace(WebUtility.HtmlDecode(text ?? ""), @"\s+", " ").Trim();
        if (text.Length == 0 || text.StartsWith("http", StringComparison.OrdinalIgnoreCase)) text = LinkTitle(url);
        if (text.Length > 60) text = text.Substring(0, 57) + "…";
        r.Links.Add(new WebLink(text, url));
    }

    public static string LinkTitle(string url)
    {
        try
        {
            var u = new Uri(url);
            string host = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
            if (host.Contains("discord")) return "Discord";
            if (host == "github.com") return "GitHub: " + u.AbsolutePath.Trim('/');
            if (host.Contains("nexusmods")) return "Nexus Mods" + (u.AbsolutePath.Contains("/mods/") ? ": мод #" + u.AbsolutePath.TrimEnd('/').Split('/').Last() : "");
            if (host.Contains("youtube") || host == "youtu.be") return "YouTube";
            string path = u.AbsolutePath.Trim('/');
            return host + (path.Length > 0 ? "/" + (path.Length > 30 ? path.Substring(0, 30) + "…" : path) : "");
        }
        catch { return url; }
    }

    public static Result FromBBCode(string s)
    {
        var r = new Result();
        if (string.IsNullOrWhiteSpace(s)) return r;
        s = s.Replace("\r", "");
        s = Regex.Replace(s, @"<br\s*/?>\n?", "\n", RegexOptions.IgnoreCase);
        foreach (Match m in Regex.Matches(s, @"\[img[^\]]*\]\s*(.*?)\s*\[/img\]", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            string u = WebUtility.HtmlDecode(m.Groups[1].Value.Trim());
            if (GoodImage(u) && !r.Images.Contains(u)) r.Images.Add(u);
        }
        s = Regex.Replace(s, @"\[img[^\]]*\].*?\[/img\]", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"\[url=([^\]]+)\](.*?)\[/url\]", m => { AddLink(r, StripTags(m.Groups[2].Value), m.Groups[1].Value.Trim('"', '\'')); return m.Groups[2].Value; }, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"\[url\](.*?)\[/url\]", m => { AddLink(r, "", m.Groups[1].Value); return m.Groups[1].Value; }, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"\[youtube\](.*?)\[/youtube\]", m => { AddLink(r, "YouTube", "https://youtu.be/" + m.Groups[1].Value.Trim()); return ""; }, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[\*\]", "\n• ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[(h\d|heading)\](.*?)\[/\1\]", "\n$2\n", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"\[line\]|\[hr\]", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[/?(spoiler|quote|code)[^\]]*\]", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[/?[a-z\*]+(=[^\]]*)?\]", "", RegexOptions.IgnoreCase);
        r.Text = Tidy(StripTags(s));
        return r;
    }

    public static Result FromMarkdown(string s, string repo, string branch)
    {
        var r = new Result();
        if (string.IsNullOrWhiteSpace(s)) return r;
        string br = string.IsNullOrEmpty(branch) ? "HEAD" : branch;
        string Abs(string u)
        {
            u = u.Trim().Trim('<', '>');
            int sp = u.IndexOf(' ');
            if (sp > 0) u = u.Substring(0, sp);  // ![x](url "title")
            if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return u.Replace("github.com/" + repo + "/blob/", "raw.githubusercontent.com/" + repo + "/", StringComparison.OrdinalIgnoreCase);
            if (u.StartsWith("#") || u.StartsWith("mailto:")) return "";
            return "https://raw.githubusercontent.com/" + repo + "/" + br + "/" + u.TrimStart('.', '/');
        }
        s = s.Replace("\r", "");
        s = Regex.Replace(s, @"<!--.*?-->", "", RegexOptions.Singleline);
        foreach (Match m in Regex.Matches(s, @"!\[[^\]]*\]\(([^)]+)\)|<img[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
        {
            string u = Abs(m.Groups[1].Success && m.Groups[1].Length > 0 ? m.Groups[1].Value : m.Groups[2].Value);
            if (u.Length > 0 && GoodImage(u) && !r.Images.Contains(u)) r.Images.Add(u);
        }
        s = Regex.Replace(s, @"\[!\[[^\]]*\]\([^)]*\)\]\([^)]*\)", "");           // значки-ссылки
        s = Regex.Replace(s, @"!\[[^\]]*\]\([^)]*\)", "");
        s = Regex.Replace(s, @"<img[^>]*>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?<!!)\[([^\]]+)\]\(([^)]+)\)", m =>
        {
            string u = m.Groups[2].Value.Trim();
            if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) AddLink(r, m.Groups[1].Value, u.Split(' ')[0]);
            return m.Groups[1].Value;
        });
        s = Regex.Replace(s, @"<a[^>]+href=[""']([^""']+)[""'][^>]*>(.*?)</a>", m => { AddLink(r, StripTags(m.Groups[2].Value), m.Groups[1].Value); return m.Groups[2].Value; }, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"^```.*$", "", RegexOptions.Multiline);
        s = Regex.Replace(s, @"^\s{0,3}#{1,6}\s*(.*?)\s*#*\s*$", "\n$1", RegexOptions.Multiline);
        s = Regex.Replace(s, @"^\s*[-*+]\s+", "• ", RegexOptions.Multiline);
        s = Regex.Replace(s, @"^\s*>\s?", "", RegexOptions.Multiline);
        s = Regex.Replace(s, @"^\s*\|?\s*:?-{3,}.*$", "", RegexOptions.Multiline);   // разделители таблиц
        s = Regex.Replace(s, @"^\s*([-*_]\s*){3,}$", "", RegexOptions.Multiline);
        s = s.Replace("|", "  ");
        s = Regex.Replace(s, @"(\*\*|__)(.+?)\1", "$2");
        s = Regex.Replace(s, @"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])", "$1");
        s = Regex.Replace(s, @"`([^`]+)`", "$1");
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        r.Text = Tidy(StripTags(s));
        return r;
    }

    private static string StripTags(string s) => WebUtility.HtmlDecode(Regex.Replace(s ?? "", @"<[^>]+>", ""));

    private static string Tidy(string s)
    {
        var lines = s.Replace("\t", "  ").Split('\n').Select(l => Regex.Replace(l, @"[ \u00A0]{2,}", " ").TrimEnd()).ToList();
        var sb = new StringBuilder();
        int blank = 0;
        foreach (var l in lines)
        {
            if (l.Trim().Length == 0) { blank++; continue; }
            if (sb.Length > 0) sb.Append(blank > 0 ? "\n\n" : "\n");
            blank = 0;
            sb.Append(l.Trim());
        }
        string t = sb.ToString();
        return t.Length > 6000 ? t.Substring(0, 6000).TrimEnd() + "…" : t;
    }
}

/// Декодер картинок Windows Imaging Component: WebP, HEIF и прочее, чего нет в GDI+ (кодеки ставит Windows).
internal static class Wic
{
    private static readonly Guid ClsidFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid Bgra32 = new("6fddc324-4e03-4bfe-b185-3d77768dc90f"); // GUID_WICPixelFormat32bppBGRA

    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        [PreserveSig] int CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string file, IntPtr vendor, uint access, int options, out IWICBitmapDecoder decoder);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        void QueryCapability(); void Initialize(); void GetContainerFormat(); void GetDecoderInfo(); void CopyPalette();
        void GetMetadataQueryReader(); void GetPreview(); void GetColorContexts(); void GetThumbnail();
        [PreserveSig] int GetFrameCount(out uint count);
        [PreserveSig] int GetFrame(uint index, out IWICBitmapSource frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        [PreserveSig] int GetSize(out uint width, out uint height);
        void GetPixelFormat(); void GetResolution(); void CopyPalette();
        [PreserveSig] int CopyPixels(IntPtr rect, uint stride, uint size, IntPtr buffer);
    }

    [DllImport("windowscodecs.dll")]
    private static extern int WICConvertBitmapSource(ref Guid dstFormat, IWICBitmapSource src, out IWICBitmapSource dst);

    public static Bitmap? Decode(string file)
    {
        object? factory = null; IWICBitmapDecoder? dec = null; IWICBitmapSource? frame = null, conv = null;
        try
        {
            var t = Type.GetTypeFromCLSID(ClsidFactory, true)!;
            factory = Activator.CreateInstance(t);
            if (factory is not IWICImagingFactory f) return null;
            if (f.CreateDecoderFromFilename(file, IntPtr.Zero, 0x80000000 /*GENERIC_READ*/, 0, out dec) < 0 || dec == null) return null;
            if (dec.GetFrame(0, out frame) < 0 || frame == null) return null;
            var fmt = Bgra32;
            if (WICConvertBitmapSource(ref fmt, frame, out conv) < 0 || conv == null) return null;
            if (conv.GetSize(out uint w, out uint h) < 0 || w == 0 || h == 0 || w > 16384 || h > 16384) return null;
            var bmp = new Bitmap((int)w, (int)h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, (int)w, (int)h), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            int hr;
            try { hr = conv.CopyPixels(IntPtr.Zero, (uint)bd.Stride, (uint)(bd.Stride * (int)h), bd.Scan0); }
            finally { bmp.UnlockBits(bd); }
            if (hr < 0) { bmp.Dispose(); return null; }
            return bmp;
        }
        catch { return null; }
        finally
        {
            foreach (var o in new object?[] { conv, frame, dec, factory })
                if (o != null && Marshal.IsComObject(o)) try { Marshal.ReleaseComObject(o); } catch { }
        }
    }
}
