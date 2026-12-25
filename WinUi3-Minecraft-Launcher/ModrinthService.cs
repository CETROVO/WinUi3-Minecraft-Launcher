using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    // ===================== 数据模型 =====================

    public class MrProject : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public string ProjectId { get; set; } = "";
        public string Slug { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string Author { get; set; } = "";
        public string IconUrl { get; set; } = "";
        public string ProjectType { get; set; } = "";
        public long Downloads { get; set; }
        public int Follows { get; set; }
        public List<string> Categories { get; set; } = new();
        public List<string> GameVersions { get; set; } = new();
        public List<string> Loaders { get; set; } = new();

        public string DownloadsText => Downloads >= 1000000
            ? $"{Downloads / 1000000.0:F1}M 次下载"
            : Downloads >= 1000 ? $"{Downloads / 1000.0:F1}K 次下载" : $"{Downloads} 次下载";

        public string MetaText => string.IsNullOrEmpty(Author) ? DownloadsText : $"{Author} · {DownloadsText}";

        private Microsoft.UI.Xaml.Media.ImageSource? _imageSource;
        /// <summary>
        /// 图标：不靠 Uri 直接绑（WinUI 里经常拉不下来，空白一片），
        /// 由 LoadIconsAsync 下载字节后 SetSourceAsync 塞进来。
        /// </summary>
        public Microsoft.UI.Xaml.Media.ImageSource? ImageSource
        {
            get => _imageSource;
            set { _imageSource = value; Notify(); }
        }
    }

    public class MrVersion
    {
        public string Id { get; set; } = "";
        public string ProjectId { get; set; } = "";
        public string Name { get; set; } = "";
        public string VersionNumber { get; set; } = "";
        public string VersionType { get; set; } = "";
        public DateTime Published { get; set; }
        public List<string> GameVersions { get; set; } = new();
        public List<string> Loaders { get; set; } = new();
        public List<MrFile> Files { get; set; } = new();
        public List<MrDependency> Dependencies { get; set; } = new();

        public string PublishedText => Published == default ? "" : Published.ToLocalTime().ToString("yyyy-MM-dd");

        public string TagText
        {
            get
            {
                var gv = GameVersions.Count > 0 ? GameVersions[0] : "—";
                var ld = Loaders.Count > 0 ? string.Join("/", Loaders.Take(2)) : "";
                return string.IsNullOrEmpty(ld) ? gv : $"{gv} · {ld}";
            }
        }

        public string TypeText => VersionType switch
        {
            "release" => "正式版",
            "beta" => "Beta",
            "alpha" => "Alpha",
            _ => VersionType
        };

        public MrFile? PrimaryFile => Files.FirstOrDefault(f => f.Primary) ?? Files.FirstOrDefault();
    }

    public class MrFile
    {
        public string Url { get; set; } = "";
        public string FileName { get; set; } = "";
        public long Size { get; set; }
        public string Sha1 { get; set; } = "";
        public bool Primary { get; set; }
    }

    public class MrDependency
    {
        public string ProjectId { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string DependencyType { get; set; } = ""; // required / optional / incompatible / embedded
    }

    /// <summary>页面之间传参用，别塞一堆匿名类型。</summary>
    public class ResourceNavArgs
    {
        public string ProjectId { get; set; } = "";
        public string ProjectType { get; set; } = "mod";
        public string Title { get; set; } = "";

        /// <summary>「世界」分类：数据包 + worldgen 标签。</summary>
        public bool WorldgenOnly { get; set; }
    }

    /// <summary>一个待下载的文件。</summary>
    public class MrDownloadItem
    {
        public string Label { get; set; } = "";
        public string Url { get; set; } = "";
        public string FileName { get; set; } = "";
        public long Size { get; set; }
        public string Sha1 { get; set; } = "";
        public string TargetDir { get; set; } = "";
    }

    public class MrDownloadOutcome
    {
        public List<string> Saved { get; } = new();
        public List<string> Skipped { get; } = new();
        public List<string> Failed { get; } = new();
    }

    // ===================== 服务 =====================

    public static class ModrinthService
    {
        private static readonly HttpClient Http = CreateClient();

        /// <summary>最近一次搜索实际发给 Modrinth 的关键词（中文查询被翻译后的样子），便于界面上提示。</summary>
        public static string LastQueryTranslation { get; private set; } = "";

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0 (WinUI3 Minecraft Launcher)");
            return c;
        }

        // ---------- 搜索 ----------

        /// <summary>
        /// PCL 式搜索：按类型 + 关键词 + 游戏版本 + 加载器筛选，支持分页。
        /// projectType: mod / modpack / resourcepack / shader
        /// </summary>
        public static async Task<(List<MrProject> hits, int total)> SearchAsync(
            string projectType, string query, string? gameVersion, string? loader,
            int offset, int limit, string sortBy, bool worldgenOnly = false, CancellationToken ct = default)
        {
            var facets = new List<List<string>> { new() { $"project_type:{projectType}" } };

            // Modrinth 没有独立的 world 类型，所以「世界」= 数据包 + worldgen 标签
            if (worldgenOnly)
                facets.Add(new List<string> { "categories:worldgen" });

            if (!string.IsNullOrWhiteSpace(loader) && loader != "全部")
            {
                // 模组和整合包的加载器在 Modrinth 里就是 categories
                if (projectType == "mod" || projectType == "modpack")
                    facets.Add(new List<string> { $"categories:{loader.ToLowerInvariant()}" });
            }

            if (!string.IsNullOrWhiteSpace(gameVersion) && gameVersion != "全部版本")
                facets.Add(new List<string> { $"versions:{gameVersion}" });

            // Modrinth 只吃英文，中文关键词先翻译一遍（词典优先，拼不出来再走在线翻译）
            var effectiveQuery = await QueryTranslator.ToEnglishAsync(query ?? "", ct);
            LastQueryTranslation = effectiveQuery;

            var queryParts = new List<string>
            {
                $"query={Uri.EscapeDataString(effectiveQuery)}",
                $"facets={Uri.EscapeDataString(JsonSerializer.Serialize(facets))}",
                $"index={sortBy}",
                $"offset={offset}",
                $"limit={limit}"
            };

            var url = "https://api.modrinth.com/v2/search?" + string.Join("&", queryParts);

            using var resp = await Http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new Exception($"搜索失败（HTTP {(int)resp.StatusCode}）：{Trim(body)}");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var hits = new List<MrProject>();
            if (root.TryGetProperty("hits", out var hitsEl))
            {
                foreach (var h in hitsEl.EnumerateArray())
                {
                    var p = new MrProject
                    {
                        ProjectId = GetString(h, "project_id"),
                        Slug = GetString(h, "slug"),
                        Title = GetString(h, "title"),
                        Description = GetString(h, "description"),
                        Author = GetString(h, "author"),
                        IconUrl = GetString(h, "icon_url"),
                        ProjectType = GetString(h, "project_type"),
                        Downloads = GetLong(h, "downloads"),
                        Follows = (int)GetLong(h, "follows")
                    };

                    if (h.TryGetProperty("categories", out var cats))
                        foreach (var c in cats.EnumerateArray()) p.Categories.Add(c.GetString() ?? "");
                    if (h.TryGetProperty("versions", out var vers))
                        foreach (var v in vers.EnumerateArray()) p.GameVersions.Add(v.GetString() ?? "");
                    if (h.TryGetProperty("loaders", out var lds))
                        foreach (var l in lds.EnumerateArray()) p.Loaders.Add(l.GetString() ?? "");

                    hits.Add(p);
                }
            }

            var total = (int)GetLong(root, "total_hits");
            return (hits, total);
        }

        // ---------- 详情 ----------

        public static async Task<MrProject> GetProjectAsync(string idOrSlug, CancellationToken ct = default)
        {
            var url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(idOrSlug)}";
            using var resp = await Http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new Exception($"获取项目信息失败（HTTP {(int)resp.StatusCode}）");

            using var doc = JsonDocument.Parse(body);
            var h = doc.RootElement;

            var p = new MrProject
            {
                ProjectId = GetString(h, "id"),
                Slug = GetString(h, "slug"),
                Title = GetString(h, "title"),
                Description = GetString(h, "description"),
                IconUrl = GetString(h, "icon_url"),
                ProjectType = GetString(h, "project_type"),
                Downloads = GetLong(h, "downloads"),
                Follows = (int)GetLong(h, "followers")
            };

            if (h.TryGetProperty("game_versions", out var gv))
                foreach (var v in gv.EnumerateArray()) p.GameVersions.Add(v.GetString() ?? "");
            if (h.TryGetProperty("loaders", out var ld))
                foreach (var v in ld.EnumerateArray()) p.Loaders.Add(v.GetString() ?? "");
            if (h.TryGetProperty("categories", out var cats))
                foreach (var v in cats.EnumerateArray()) p.Categories.Add(v.GetString() ?? "");

            return p;
        }

        /// <summary>拿某个项目的可用版本列表，可按游戏版本 / 加载器过滤。</summary>
        public static async Task<List<MrVersion>> GetVersionsAsync(
            string idOrSlug, string? gameVersion, string? loader, CancellationToken ct = default)
        {
            var url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(idOrSlug)}/version";

            var queryParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(gameVersion) && gameVersion != "全部版本")
                queryParts.Add($"game_versions={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { gameVersion }))}");
            if (!string.IsNullOrWhiteSpace(loader) && loader != "全部")
                queryParts.Add($"loaders={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader.ToLowerInvariant() }))}");
            if (queryParts.Count > 0) url += "?" + string.Join("&", queryParts);

            using var resp = await Http.GetAsync(url, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new Exception($"获取版本列表失败（HTTP {(int)resp.StatusCode}）");

            using var doc = JsonDocument.Parse(body);
            var list = new List<MrVersion>();

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var v in doc.RootElement.EnumerateArray())
                    list.Add(ParseVersion(v));
            }

            return list.OrderByDescending(v => v.Published).ToList();
        }

        private static MrVersion ParseVersion(JsonElement v)
        {
            var ver = new MrVersion
            {
                Id = GetString(v, "id"),
                ProjectId = GetString(v, "project_id"),
                Name = GetString(v, "name"),
                VersionNumber = GetString(v, "version_number"),
                VersionType = GetString(v, "version_type")
            };

            var dateStr = GetString(v, "date_published");
            if (DateTime.TryParse(dateStr, out var dt)) ver.Published = dt;

            if (v.TryGetProperty("game_versions", out var gv))
                foreach (var x in gv.EnumerateArray()) ver.GameVersions.Add(x.GetString() ?? "");
            if (v.TryGetProperty("loaders", out var ld))
                foreach (var x in ld.EnumerateArray()) ver.Loaders.Add(x.GetString() ?? "");

            if (v.TryGetProperty("files", out var files))
            {
                foreach (var f in files.EnumerateArray())
                {
                    var hashes = f.TryGetProperty("hashes", out var hs) ? hs : default;
                    ver.Files.Add(new MrFile
                    {
                        Url = GetString(f, "url"),
                        FileName = GetString(f, "filename"),
                        Size = GetLong(f, "size"),
                        Primary = f.TryGetProperty("primary", out var pr) && pr.ValueKind == JsonValueKind.True,
                        Sha1 = hashes.ValueKind == JsonValueKind.Object ? GetString(hashes, "sha1") : ""
                    });
                }
            }

            if (v.TryGetProperty("dependencies", out var deps))
            {
                foreach (var d in deps.EnumerateArray())
                {
                    ver.Dependencies.Add(new MrDependency
                    {
                        ProjectId = GetString(d, "project_id"),
                        VersionId = GetString(d, "version_id"),
                        DependencyType = GetString(d, "dependency_type")
                    });
                }
            }

            return ver;
        }

        // ---------- 下载目标目录 ----------

        /// <summary>按资源类型算落到实例里的哪个子目录，和 PCL 一致。</summary>
        public static string GetTargetDir(string instanceDir, string projectType) => projectType switch
        {
            "mod" => Path.Combine(instanceDir, "mods"),
            "resourcepack" => Path.Combine(instanceDir, "resourcepacks"),
            "shader" => Path.Combine(instanceDir, "shaderpacks"),
            "datapack" => Path.Combine(instanceDir, "datapacks"),
            _ => instanceDir
        };

        // ---------- 组装下载队列 ----------

        /// <summary>
        /// 组装要下的文件：主文件 + （模组时）递归收集 required 前置。
        /// 对应 PCL 的「自动补前置」行为。
        /// </summary>
        public static async Task<List<MrDownloadItem>> BuildQueueAsync(
            MrVersion version, MrProject project, string targetDir,
            bool withDependencies, string? gameVersion, string? loader, CancellationToken ct = default)
        {
            var queue = new List<MrDownloadItem>();
            var seenProjects = new HashSet<string> { project.ProjectId };
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFile(MrVersion v, string label)
            {
                var file = v.PrimaryFile;
                if (file == null) return;
                if (!seenFiles.Add(file.FileName)) return;

                queue.Add(new MrDownloadItem
                {
                    Label = label,
                    Url = file.Url,
                    FileName = file.FileName,
                    Size = file.Size,
                    Sha1 = file.Sha1,
                    TargetDir = targetDir
                });
            }

            AddFile(version, project.Title);

            if (!withDependencies || project.ProjectType != "mod") return queue;

            // 广度优先抓 required 依赖
            var pending = new Queue<MrVersion>();
            pending.Enqueue(version);
            int depth = 0;

            while (pending.Count > 0 && depth < 5)
            {
                depth++;
                var count = pending.Count;
                for (int i = 0; i < count; i++)
                {
                    var cur = pending.Dequeue();
                    foreach (var dep in cur.Dependencies.Where(d => d.DependencyType == "required"))
                    {
                        if (string.IsNullOrEmpty(dep.ProjectId)) continue;
                        if (!seenProjects.Add(dep.ProjectId)) continue;

                        ct.ThrowIfCancellationRequested();

                        MrVersion? depVersion = null;
                        try
                        {
                            if (!string.IsNullOrEmpty(dep.VersionId))
                            {
                                var direct = await GetVersionByIdAsync(dep.VersionId, ct);
                                if (direct != null) depVersion = direct;
                            }

                            depVersion ??= (await GetVersionsAsync(dep.ProjectId, gameVersion, loader, ct)).FirstOrDefault();
                        }
                        catch { }

                        if (depVersion == null) continue;

                        var depProject = await SafeGetProjectAsync(dep.ProjectId, ct);
                        AddFile(depVersion, depProject?.Title ?? depVersion.Name);
                        pending.Enqueue(depVersion);
                    }
                }
            }

            return queue;
        }

        private static async Task<MrVersion?> GetVersionByIdAsync(string versionId, CancellationToken ct)
        {
            var url = $"https://api.modrinth.com/v2/version/{Uri.EscapeDataString(versionId)}";
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return ParseVersion(doc.RootElement);
        }

        private static async Task<MrProject?> SafeGetProjectAsync(string id, CancellationToken ct)
        {
            try { return await GetProjectAsync(id, ct); } catch { return null; }
        }

        // ---------- 执行下载 ----------

        /// <summary>
        /// 顺序下载队列，整体进度按字节加权；每个文件先落 .tmp 再替换，避免半截文件。
        /// 进度与取消都接到 DownloadCenter。
        /// </summary>
        public static async Task<MrDownloadOutcome> RunQueueAsync(
            List<MrDownloadItem> queue, string taskTitle, CancellationToken ct)
        {
            var outcome = new MrDownloadOutcome();
            long totalBytes = queue.Sum(q => q.Size > 0 ? q.Size : 1);
            long doneBytes = 0;

            DownloadCenter.Begin(taskTitle);
            DownloadCenter.Report("正在准备下载…", "", 0);

            foreach (var item in queue)
            {
                ct.ThrowIfCancellationRequested();

                Directory.CreateDirectory(item.TargetDir);
                var finalPath = Path.Combine(item.TargetDir, item.FileName);
                var tmpPath = finalPath + ".tmp";

                DownloadCenter.Report($"正在下载：{item.Label}", item.FileName, totalBytes > 0 ? doneBytes * 100.0 / totalBytes : 0);

                try
                {
                    // 已经存在且哈希对得上就跳过
                    if (File.Exists(finalPath) && (string.IsNullOrEmpty(item.Sha1) || Sha1Of(finalPath) == item.Sha1))
                    {
                        outcome.Skipped.Add(item.FileName);
                        doneBytes += item.Size > 0 ? item.Size : 1;
                        continue;
                    }

                    using (var resp = await Http.GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        resp.EnsureSuccessStatusCode();
                        var len = resp.Content.Headers.ContentLength ?? item.Size;

                        await using var src = await resp.Content.ReadAsStreamAsync(ct);
                        await using var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                        var buffer = new byte[81920];
                        long fileRead = 0;
                        int read;
                        while ((read = await src.ReadAsync(buffer, ct)) > 0)
                        {
                            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                            fileRead += read;

                            if (len > 0)
                            {
                                var percent = (doneBytes + fileRead) * 100.0 / totalBytes;
                                DownloadCenter.Report(null, item.FileName, percent);
                            }

                            ct.ThrowIfCancellationRequested();
                        }
                    }

                    if (File.Exists(finalPath)) File.Delete(finalPath);
                    File.Move(tmpPath, finalPath);

                    doneBytes += item.Size > 0 ? item.Size : 1;
                    DownloadCenter.Report(null, item.FileName, totalBytes > 0 ? doneBytes * 100.0 / totalBytes : 100);
                    outcome.Saved.Add(item.FileName);
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    outcome.Failed.Add($"{item.FileName}：{ex.Message}");
                    doneBytes += item.Size > 0 ? item.Size : 1;
                }
            }

            return outcome;
        }

        // ---------- 图标 ----------

        /// <summary>把图片下成内存流再给 BitmapImage，绕开 UriSource 的玄学失败。</summary>
        // 图片三级缓存：内存 → 磁盘 → 网络。同一 URL 并发只发一次请求。
        private static readonly ConcurrentDictionary<string, Microsoft.UI.Xaml.Media.Imaging.BitmapImage> ImageCache = new();
        private static readonly ConcurrentDictionary<string, Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?>> ImageInflight = new();

        private static string ImageCacheDir => Path.Combine(AppPaths.Root, "Cache", "images");

        // 图片单独一个带浏览器 UA 的客户端：Wiki 的 Special:FilePath 会拦启动器 UA（直接 403），
        // Modrinth 的 CDN 也认浏览器头，图片走这个不吃亏。
        private static readonly HttpClient ImageHttp = CreateImageClient();

        private static HttpClient CreateImageClient()
        {
            var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            return c;
        }

        public static async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> LoadImageAsync(
            string url, CancellationToken ct = default, int decodeWidth = 800)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            if (ImageCache.TryGetValue(url, out var memHit)) return memHit;
            if (ImageInflight.TryGetValue(url, out var running)) return await running;

            var task = LoadImageCoreAsync(url, ct, decodeWidth);
            ImageInflight[url] = task;
            try { return await task; }
            finally { ImageInflight.TryRemove(url, out _); }
        }

        private static async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> LoadImageCoreAsync(
            string url, CancellationToken ct, int decodeWidth)
        {
            try
            {
                Directory.CreateDirectory(ImageCacheDir);
                var file = Path.Combine(ImageCacheDir, Sha1Hex(url) + ".img");

                byte[]? bytes = null;
                try
                {
                    if (File.Exists(file) && new FileInfo(file).Length > 0)
                        bytes = await File.ReadAllBytesAsync(file, ct);
                }
                catch { }

                if (bytes == null || bytes.Length == 0)
                {
                    bytes = await ImageHttp.GetByteArrayAsync(url, ct);
                    if (bytes.Length == 0) return null;

                    // 落盘失败无所谓，下次再下
                    try { await File.WriteAllBytesAsync(file, bytes, ct); } catch { }
                }

                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                // 卡片图最大也就几百像素宽，别整张原图解码进内存
                if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;

                using var ms = new MemoryStream(bytes);
                await bmp.SetSourceAsync(ms.AsRandomAccessStream());

                ImageCache[url] = bmp;
                return bmp;
            }
            catch { return null; }
        }

        private static string Sha1Hex(string text)
        {
            using var sha = SHA1.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>批量给列表项灌图标，限制并发，别一次把 CDN 打穿。</summary>
        public static async Task LoadIconsAsync(IEnumerable<MrProject> projects, int concurrency = 6, CancellationToken ct = default)
        {
            var list = projects.Where(p => p.ImageSource == null && !string.IsNullOrEmpty(p.IconUrl)).ToList();
            if (list.Count == 0) return;

            using var gate = new SemaphoreSlim(concurrency);

            var tasks = list.Select(async p =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var bmp = await LoadImageAsync(p.IconUrl, ct);
                    if (bmp != null) p.ImageSource = bmp;
                }
                catch { }
                finally { gate.Release(); }
            });

            await Task.WhenAll(tasks);
        }

        // ---------- 杂项 ----------

        public static string Sha1Of(string path)
        {
            using var fs = File.OpenRead(path);
            using var sha = SHA1.Create();
            var hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string GetString(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static long GetLong(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;

        private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
    }
}
