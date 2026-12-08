using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CmlLib.Core;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>mrpack 里一个待落盘的文件。</summary>
    public sealed class ModpackFileEntry
    {
        public string Path { get; set; } = "";
        public List<string> Downloads { get; } = new();
        public string Sha1 { get; set; } = "";
        public long FileSize { get; set; }
    }

    /// <summary>modrinth.index.json 的解析结果。</summary>
    public sealed class ModpackIndex
    {
        public string Name { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string McVersion { get; set; } = "";
        public string LoaderType { get; set; } = "vanilla";   // vanilla / fabric / quilt / forge / neoforge
        public string LoaderVersion { get; set; } = "";
        public List<ModpackFileEntry> Files { get; } = new();

        public string LoaderDisplay => LoaderType switch
        {
            "vanilla" => "原版",
            "fabric" => $"Fabric {LoaderVersion}",
            "quilt" => $"Quilt {LoaderVersion}",
            "forge" => $"Forge {LoaderVersion}",
            "neoforge" => $"NeoForge {LoaderVersion}",
            _ => LoaderType
        };
    }

    /// <summary>安装进度：一句话 + 0~100。</summary>
    public sealed class ModpackProgress
    {
        public string Status { get; set; } = "";
        public double Percent { get; set; }
    }

    /// <summary>把 lambda 当 IProgress 用，顺便避开 Progress&lt;T&gt; 默认捕获同步上下文的行为。</summary>
    internal sealed class ActionProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;

        public ActionProgress(Action<T> report) => _report = report;

        public void Report(T value) => _report(value);
    }

    /// <summary>
    /// 装 .mrpack 整合包：解析 index → 建实例（原版 + 加载器）→ 按清单下文件 → 解压 overrides。
    /// 下载页的整合包和本地导入走的是同一套逻辑，区别只在文件是先下下来还是本来就在硬盘上。
    /// </summary>
    public static class ModpackInstallService
    {
        /// <summary>同时下载的文件数。每个大文件内部还会再切 2~4 段，这里 6 已经够跑满家宽。</summary>
        private const int MaxParallelDownloads = 6;

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0");
            return client;
        }

        // ================= 解析 =================

        public static async Task<ModpackIndex> ParseAsync(string mrpackPath, CancellationToken ct = default)
        {
            if (!File.Exists(mrpackPath))
                throw new FileNotFoundException("找不到整合包文件", mrpackPath);

            using var zip = ZipFile.OpenRead(mrpackPath);
            var entry = zip.GetEntry("modrinth.index.json")
                        ?? throw new InvalidDataException("这不是合法的 .mrpack：压缩包里没有 modrinth.index.json");

            ModpackIndex index;

            await using (var stream = entry.Open())
            {
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var root = doc.RootElement;

                index = new ModpackIndex
                {
                    Name = GetString(root, "name"),
                    VersionId = GetString(root, "versionId")
                };

                if (root.TryGetProperty("dependencies", out var deps))
                {
                    index.McVersion = GetString(deps, "minecraft");

                    if (deps.TryGetProperty("fabric-loader", out var fabric) && fabric.GetString() is string f && f.Length > 0)
                    {
                        index.LoaderType = "fabric";
                        index.LoaderVersion = f;
                    }
                    else if (deps.TryGetProperty("quilt-loader", out var quilt) && quilt.GetString() is string q && q.Length > 0)
                    {
                        index.LoaderType = "quilt";
                        index.LoaderVersion = q;
                    }
                    else if (deps.TryGetProperty("neoforge", out var neo) && neo.GetString() is string n && n.Length > 0)
                    {
                        index.LoaderType = "neoforge";
                        index.LoaderVersion = n;
                    }
                    else if (deps.TryGetProperty("forge", out var forge) && forge.GetString() is string o && o.Length > 0)
                    {
                        index.LoaderType = "forge";
                        index.LoaderVersion = o;
                    }
                }

                if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in files.EnumerateArray())
                    {
                        var path = GetString(f, "path");
                        if (string.IsNullOrWhiteSpace(path)) continue;
                        path = path.Replace('\\', '/').TrimStart('/');

                        // 服务端专用文件不装
                        if (f.TryGetProperty("env", out var env)
                            && env.TryGetProperty("client", out var clientEnv)
                            && string.Equals(clientEnv.GetString(), "unsupported", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var item = new ModpackFileEntry
                        {
                            Path = path,
                            FileSize = f.TryGetProperty("fileSize", out var size) && size.TryGetInt64(out var s) ? s : 0
                        };

                        if (f.TryGetProperty("hashes", out var hashes)
                            && hashes.TryGetProperty("sha1", out var sha1)
                            && sha1.GetString() is string hash)
                            item.Sha1 = hash;

                        if (f.TryGetProperty("downloads", out var downloads) && downloads.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var d in downloads.EnumerateArray())
                            {
                                var url = d.GetString();
                                if (!string.IsNullOrWhiteSpace(url)) item.Downloads.Add(url);
                            }
                        }

                        index.Files.Add(item);
                    }
                }
            }

            if (string.IsNullOrEmpty(index.McVersion))
                throw new InvalidDataException("整合包没有声明 Minecraft 版本（dependencies.minecraft 缺失）");

            return index;
        }

        // ================= 安装 =================

        /// <summary>从远程 .mrpack 安装（下载页整合包走这条）。</summary>
        public static async Task InstallFromUrlAsync(
            string url, string fileName, string instanceName, string mcDir,
            IProgress<ModpackProgress>? progress, CancellationToken ct = default)
        {
            var cacheDir = Path.Combine(AppPaths.Root, "Cache", "modpacks");
            Directory.CreateDirectory(cacheDir);

            var local = Path.Combine(cacheDir, SanitizeFileName(fileName));

            if (!File.Exists(local) || new FileInfo(local).Length == 0)
            {
                await DownloadToFileAsync(url, local, 0,
                    p => progress?.Report(new ModpackProgress { Status = "正在下载整合包…", Percent = p * 0.3 }), ct);
            }
            else
            {
                progress?.Report(new ModpackProgress { Status = "命中缓存，跳过下载", Percent = 30 });
            }

            await InstallAsync(local, instanceName, mcDir,
                new ActionProgress<ModpackProgress>(p =>
                    progress?.Report(new ModpackProgress { Status = p.Status, Percent = 30 + p.Percent * 0.7 })), ct);
        }

        /// <summary>从本地 .mrpack 安装（实例管理页导入走这条）。</summary>
        public static async Task InstallAsync(
            string mrpackPath, string instanceName, string mcDir,
            IProgress<ModpackProgress>? progress, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(instanceName))
                throw new ArgumentException("实例名不能为空", nameof(instanceName));

            var index = await ParseAsync(mrpackPath, ct);

            var versionDir = Path.Combine(mcDir, "versions", instanceName);
            var versionJson = Path.Combine(versionDir, instanceName + ".json");

            if (File.Exists(versionJson))
                throw new InvalidOperationException($"实例「{instanceName}」已存在，换个名字再来");

            Directory.CreateDirectory(versionDir);

            var launcher = new MinecraftLauncher(new MinecraftPath(mcDir));

            // 1. 原版核心
            // 纯原版整合包：必须完整装原版本身。
            // 带加载器的整合包：只准备版本 JSON（Forge/NeoForge 安装器额外要 client.jar），
            // 不再先完整装一份原版 —— 库和资源由 CmlLib 顺着 inheritsFrom 补齐。
            if (index.LoaderType == "vanilla")
            {
                progress?.Report(new ModpackProgress { Status = $"正在安装 Minecraft {index.McVersion}…", Percent = 5 });
                await PrefetchCoreAsync(mcDir, index.McVersion, progress, ct);
                await InstallVersionCompat(launcher, index.McVersion, ct);
            }
            else
            {
                progress?.Report(new ModpackProgress { Status = $"正在准备 Minecraft {index.McVersion} 核心…", Percent = 5 });

                // 统一把 client.jar 也准备好：后面硬链接进实例目录要用
                await VanillaCoreService.EnsureCoreAsync(
                    mcDir, index.McVersion, needClientJar: true,
                    new ActionProgress<string>(text =>
                        progress?.Report(new ModpackProgress { Status = text, Percent = 8 })),
                    ct);

                await PrefetchCoreAsync(mcDir, index.McVersion, progress, ct);
            }
            ct.ThrowIfCancellationRequested();

            // 2. 加载器
            progress?.Report(new ModpackProgress { Status = $"正在准备 {index.LoaderDisplay}…", Percent = 30 });

            if (index.LoaderType == "vanilla")
            {
                if (!string.Equals(instanceName, index.McVersion, StringComparison.OrdinalIgnoreCase))
                    InstanceInstallService.WriteVanillaJson(mcDir, instanceName, index.McVersion);
            }
            else if (index.LoaderType is "fabric" or "quilt")
            {
                var url = index.LoaderType == "fabric"
                    ? $"https://meta.fabricmc.net/v2/versions/loader/{index.McVersion}/{index.LoaderVersion}/profile/json"
                    : $"https://meta.quiltmc.org/v3/versions/loader/{index.McVersion}/{index.LoaderVersion}/profile/json";

                var json = await Http.GetStringAsync(url, ct);
                InstanceInstallService.WriteLoaderJson(mcDir, instanceName, json);

                // 原版 jar 硬链接进实例目录，CmlLib 就不会再下一份
                VanillaCoreService.TryLinkClientJar(mcDir, index.McVersion, instanceName);

                progress?.Report(new ModpackProgress { Status = "正在补全加载器依赖库…", Percent = 40 });
                await InstallLoaderVersionWithFallbackAsync(launcher, instanceName, index.McVersion, ct);
            }
            else
            {
                progress?.Report(new ModpackProgress { Status = $"正在运行 {index.LoaderType} 安装器（1~2 分钟）…", Percent = 35 });

                var since = DateTime.UtcNow;
                await RunForgeInstallerAsync(mcDir, index.LoaderType, index.McVersion, index.LoaderVersion, ct);

                var rawJson = InstanceInstallService.TakeInstallerJsonByHint(mcDir, index.LoaderVersion, since, instanceName)
                              ?? InstanceInstallService.TakeInstallerJson(mcDir, $"{index.McVersion}-{index.LoaderType}-{index.LoaderVersion}");

                if (string.IsNullOrEmpty(rawJson))
                    throw new InvalidDataException("加载器安装器没有生成版本 JSON，安装中止");

                InstanceInstallService.WriteLoaderJson(mcDir, instanceName, rawJson);

                progress?.Report(new ModpackProgress { Status = "正在补全加载器依赖库…", Percent = 45 });
                await InstallLoaderVersionWithFallbackAsync(launcher, instanceName, index.McVersion, ct);
            }

            ct.ThrowIfCancellationRequested();

            // 3. 清单里的文件：限流并发下载
            var totalFiles = index.Files.Count;
            var totalMods = index.Files.Count(f => f.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase));

            // 闭包里不能对普通局部变量取 ref，用单元素数组当计数器
            var counters = new int[2];      // 0 = 已完成文件，1 = 已完成模组
            var tickBox = new long[1];      // 上次上报时间，用来节流
            var failures = new List<string>();

            if (totalFiles > 0)
            {
                var watch = Stopwatch.StartNew();

                void ReportFileProgress(bool force = false)
                {
                    var done = Volatile.Read(ref counters[0]);
                    var now = watch.ElapsedMilliseconds;
                    var last = Interlocked.Read(ref tickBox[0]);

                    // 280 个文件全量上报会压死 UI 消息队列，150ms 一次足够丝滑
                    if (!force && done < totalFiles && now - last < 150) return;
                    Interlocked.Exchange(ref tickBox[0], now);

                    var mods = Volatile.Read(ref counters[1]);
                    var modsPart = totalMods > 0 ? $"（模组 {mods}/{totalMods}）" : "";

                    progress?.Report(new ModpackProgress
                    {
                        Status = $"正在安装 {done}/{totalFiles} 个文件{modsPart}…",
                        Percent = 50 + done * 40.0 / Math.Max(1, totalFiles)
                    });
                }

                using var gate = new SemaphoreSlim(MaxParallelDownloads, MaxParallelDownloads);
                var tasks = new List<Task>(totalFiles);

                foreach (var file in index.Files)
                {
                    var item = file;
                    var isMod = item.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase);

                    tasks.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            ct.ThrowIfCancellationRequested();

                            var dest = Path.Combine(versionDir, item.Path.Replace('/', Path.DirectorySeparatorChar));

                            // 先比大小再算 sha1：几百个模组同时算哈希，磁盘会被自己拖死
                            var alreadyThere = File.Exists(dest)
                                && (item.FileSize <= 0 || new FileInfo(dest).Length == item.FileSize)
                                && (item.Sha1.Length == 0
                                    || string.Equals(Sha1Of(dest), item.Sha1, StringComparison.OrdinalIgnoreCase));

                            if (!alreadyThere)
                                await DownloadOneAsync(item, dest, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            lock (failures) failures.Add($"{item.Path}：{ex.Message}");
                        }
                        finally
                        {
                            var done = Interlocked.Increment(ref counters[0]);
                            if (isMod) Interlocked.Increment(ref counters[1]);
                            gate.Release();

                            // 最后一个失败的也要把进度推到 100%
                            ReportFileProgress(done >= totalFiles);
                        }
                    }, ct));
                }

                await Task.WhenAll(tasks);

                if (failures.Count > 0)
                {
                    var preview = string.Join("\n", failures.Take(5));
                    throw new IOException($"有 {failures.Count} 个文件没下下来（其余已装好）：\n{preview}" +
                                          (failures.Count > 5 ? "\n…" : ""));
                }
            }

            // 4. overrides
            progress?.Report(new ModpackProgress { Status = "正在解压覆盖文件…", Percent = 95 });

            await Task.Run(() => ExtractOverrides(mrpackPath, versionDir), ct);

            progress?.Report(new ModpackProgress { Status = $"整合包「{instanceName}」安装完成", Percent = 100 });
        }

        /// <summary>实例名建议：项目名 + 版本号，去掉路径非法字符。</summary>
        public static string SuggestName(string title, string versionNumber)
        {
            var raw = string.IsNullOrWhiteSpace(versionNumber) ? (title ?? "") : $"{title} {versionNumber}";

            var sb = new StringBuilder();
            foreach (var ch in raw)
            {
                if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == ' ')
                    sb.Append(ch);
            }

            var name = sb.ToString();
            while (name.Contains("  ")) name = name.Replace("  ", " ");
            name = name.Trim().Trim('.');

            if (name.Length == 0) name = "modpack";
            if (name.Length > 60) name = name.Substring(0, 60).Trim();

            return name;
        }

        // ================= 内部实现 =================

        /// <summary>
        /// 装加载器实例：正常靠 inheritsFrom 补齐，失败时回退一次完整原版安装再重试。
        /// </summary>
        private static async Task InstallLoaderVersionWithFallbackAsync(
            MinecraftLauncher launcher, string instanceName, string baseVersion, CancellationToken ct)
        {
            try
            {
                await InstallVersionCompat(launcher, instanceName, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (string.Equals(instanceName, baseVersion, StringComparison.OrdinalIgnoreCase)) throw;

                LogService.Warn($"整合包实例 {instanceName} 安装失败，回退完整安装原版 {baseVersion}：{ex.Message}");

                await InstallVersionCompat(launcher, baseVersion, ct);
                await InstallVersionCompat(launcher, instanceName, ct);
            }
        }

        /// <summary>并发预取原版核心文件；失败只记日志，交给 CmlLib 补。</summary>
        private static async Task PrefetchCoreAsync(
            string mcDir, string mcVersion, IProgress<ModpackProgress>? progress, CancellationToken ct)
        {
            try
            {
                await CoreFilePrefetcher.PrefetchAsync(
                    mcDir, mcVersion, includeClientJar: true,
                    new ActionProgress<CoreFilePrefetcher.PrefetchProgress>(p =>
                        progress?.Report(new ModpackProgress
                        {
                            Status = p.Status,
                            Percent = 8 + p.Percent * 0.15
                        })), ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogService.Warn($"整合包核心预取失败，回退串行安装：{ex.Message}");
            }
        }

        private static async Task InstallVersionCompat(MinecraftLauncher launcher, string versionName, CancellationToken ct)
        {
            try
            {
                var method = typeof(MinecraftLauncher).GetMethods()
                    .FirstOrDefault(m => m.Name == "InstallAsync"
                        && m.GetParameters().Length == 2
                        && m.GetParameters()[1].ParameterType == typeof(CancellationToken));

                if (method != null)
                {
                    var result = method.Invoke(launcher, new object[] { versionName, ct });

                    switch (result)
                    {
                        case Task task:
                            await task;
                            return;
                        case ValueTask valueTask:
                            await valueTask;
                            return;
                    }
                }
            }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException != null)
            {
                throw tie.InnerException;
            }

            ct.ThrowIfCancellationRequested();
            await launcher.InstallAsync(versionName);
        }

        private static async Task RunForgeInstallerAsync(
            string mcDir, string loaderType, string mcVersion, string loaderVersion, CancellationToken ct)
        {
            string url;
            string fileName;

            if (loaderType == "forge")
            {
                url = $"https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/{mcVersion}-{loaderVersion}/forge-{mcVersion}-{loaderVersion}-installer.jar";
                fileName = $"forge-{mcVersion}-{loaderVersion}-installer.jar";
            }
            else if (mcVersion == "1.20.1")
            {
                url = $"https://bmclapi2.bangbang93.com/maven/net/neoforged/forge/{mcVersion}-{loaderVersion}/forge-{mcVersion}-{loaderVersion}-installer.jar";
                fileName = $"forge-{mcVersion}-{loaderVersion}-installer.jar";
            }
            else
            {
                url = $"https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/{loaderVersion}/neoforge-{loaderVersion}-installer.jar";
                fileName = $"neoforge-{loaderVersion}-installer.jar";
            }

            var jar = Path.Combine(Path.GetTempPath(), fileName);
            var bytes = await Http.GetByteArrayAsync(url, ct);
            await File.WriteAllBytesAsync(jar, bytes, ct);

            var java = ResolveJava() ?? throw new InvalidOperationException("找不到可用的 Java 来运行加载器安装器，请先在设置里指定 Java 路径");

            var psi = new ProcessStartInfo
            {
                FileName = java,
                Arguments = $"-jar \"{jar}\" --installClient \"{mcDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var process = Process.Start(psi))
            {
                if (process == null) throw new InvalidOperationException("无法启动加载器安装器");
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"加载器安装器退出码 {process.ExitCode}，通常是 Java 版本不匹配");
            }

            try { File.Delete(jar); } catch { }
        }

        private static string? ResolveJava()
        {
            var configured = LauncherState.JavaPath;
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

            var home = Environment.GetEnvironmentVariable("JAVA_HOME");
            if (!string.IsNullOrWhiteSpace(home))
            {
                var exe = Path.Combine(home, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
                if (File.Exists(exe)) return exe;
            }

            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathVar.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var exe = Path.Combine(dir.Trim(), "java.exe");
                if (File.Exists(exe)) return exe;
            }

            return null;
        }

        /// <summary>交给多线程下载器：大文件分段并发，小文件单流，进度回调统一成百分比。</summary>
        private static async Task DownloadToFileAsync(
            string url, string dest, long knownSize, Action<double>? onPercent, CancellationToken ct)
        {
            await MultiThreadDownloader.DownloadAsync(url, dest, knownSize, (received, total) =>
            {
                if (total > 0) onPercent?.Invoke((double)received / total * 100);
            }, ct).ConfigureAwait(false);
        }

        private static async Task DownloadOneAsync(ModpackFileEntry file, string dest, CancellationToken ct)
        {
            if (file.Downloads.Count == 0)
                throw new IOException($"清单里的 {file.Path} 没有下载地址（可能是 CurseForge 托管文件）");

            Exception? last = null;

            foreach (var url in file.Downloads)
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        await DownloadToFileAsync(url, dest, file.FileSize, null, ct);

                        if (file.Sha1.Length > 0 && !string.Equals(Sha1Of(dest), file.Sha1, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("sha1 校验不通过");

                        return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { last = ex; }
                }
            }

            throw new IOException($"下载失败：{file.Path}（{last?.Message}）");
        }

        private static void ExtractOverrides(string mrpackPath, string targetDir)
        {
            using var zip = ZipFile.OpenRead(mrpackPath);

            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');

                string? relative = null;

                if (name.StartsWith("overrides/", StringComparison.OrdinalIgnoreCase))
                    relative = name.Substring("overrides/".Length);
                else if (name.StartsWith("client-overrides/", StringComparison.OrdinalIgnoreCase))
                    relative = name.Substring("client-overrides/".Length);

                if (string.IsNullOrEmpty(relative) || relative.EndsWith("/")) continue;

                var dest = Path.Combine(targetDir, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, true);
            }
        }

        private static string Sha1Of(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha1 = SHA1.Create();
            return Convert.ToHexString(sha1.ComputeHash(stream)).ToLowerInvariant();
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "modpack.mrpack";

            foreach (var bad in Path.GetInvalidFileNameChars())
                name = name.Replace(bad, '_');

            if (!name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                name += ".mrpack";

            return name;
        }

        private static string GetString(JsonElement element, string name)
            => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
    }
}
