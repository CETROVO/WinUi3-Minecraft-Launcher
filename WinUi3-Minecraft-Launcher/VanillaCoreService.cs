using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 原版核心的「最小准备」。
    ///
    /// 以前装一个 Fabric / Forge 实例，要先 InstallAsync(原版) 把整个原版完整装一遍，等于多下一份。
    /// 现在的做法对齐 PCL / PCL CE：
    /// - 只保证 versions\&lt;版本&gt; 下的版本 JSON 存在（加载器的 inheritsFrom 要有地方继承）；
    /// - 安装器需要读原版 jar 的（Forge / NeoForge / OptiFine / LiteLoader）才额外下 client.jar；
    /// - 库、资源、原版 jar 的补齐交给 CmlLib 顺着 inheritsFrom 自动完成。
    ///
    /// 纯原版实例仍然走完整安装，这里不插手。
    /// </summary>
    public static class VanillaCoreService
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

        public static string GetVersionDir(string mcDir, string mcVersion)
            => Path.Combine(mcDir, "versions", mcVersion);

        public static string GetVersionJsonPath(string mcDir, string mcVersion)
            => Path.Combine(GetVersionDir(mcDir, mcVersion), mcVersion + ".json");

        public static string GetClientJarPath(string mcDir, string mcVersion)
            => Path.Combine(GetVersionDir(mcDir, mcVersion), mcVersion + ".jar");

        public static bool HasVersionJson(string mcDir, string mcVersion)
        {
            try
            {
                var path = GetVersionJsonPath(mcDir, mcVersion);
                return File.Exists(path) && new FileInfo(path).Length > 0;
            }
            catch { return false; }
        }

        /// <summary>client.jar 正常都是 10MB 起步；太小的多半是下载中断留下的残file。</summary>
        public static bool HasClientJar(string mcDir, string mcVersion)
        {
            try
            {
                var path = GetClientJarPath(mcDir, mcVersion);
                return File.Exists(path) && new FileInfo(path).Length > 1024 * 1024;
            }
            catch { return false; }
        }

        /// <summary>
        /// 确保原版 JSON 存在；需要 jar 的加载器再确保 client.jar 存在。
        /// 已经有的部分直接跳过，不会重复下载。
        /// </summary>
        public static async Task EnsureCoreAsync(
            string mcDir, string mcVersion, bool needClientJar,
            IProgress<string>? progress = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(mcDir))
                throw new ArgumentException("游戏目录不能为空", nameof(mcDir));
            if (string.IsNullOrWhiteSpace(mcVersion))
                throw new ArgumentException("原版版本号不能为空", nameof(mcVersion));

            Directory.CreateDirectory(GetVersionDir(mcDir, mcVersion));

            if (!HasVersionJson(mcDir, mcVersion))
            {
                progress?.Report($"正在获取 Minecraft {mcVersion} 版本信息…");
                var json = await GetVersionJsonTextAsync(mcVersion, ct);
                await File.WriteAllTextAsync(GetVersionJsonPath(mcDir, mcVersion), json, ct);
            }

            if (needClientJar && !HasClientJar(mcDir, mcVersion))
            {
                progress?.Report($"正在下载 Minecraft {mcVersion} 核心…");
                await DownloadClientJarAsync(mcDir, mcVersion, ct);
            }
        }

        private static async Task<string> GetVersionJsonTextAsync(string mcVersion, CancellationToken ct)
        {
            var encoded = Uri.EscapeDataString(mcVersion);

            // 优先 BMCLAPI：一个请求直接拿 JSON，不用先过 manifest
            try
            {
                return await Http.GetStringAsync($"https://bmclapi2.bangbang93.com/version/{encoded}/json", ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            // 镜像挂了再回退官方 manifest
            var manifest = await Http.GetStringAsync("https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", ct);

            using var doc = JsonDocument.Parse(manifest);
            foreach (var item in doc.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (item.GetProperty("id").GetString() != mcVersion) continue;

                var url = item.GetProperty("url").GetString();
                if (string.IsNullOrWhiteSpace(url)) break;

                return await Http.GetStringAsync(url, ct);
            }

            throw new InvalidOperationException($"找不到 Minecraft {mcVersion} 的版本信息");
        }

        private static async Task DownloadClientJarAsync(string mcDir, string mcVersion, CancellationToken ct)
        {
            var dest = GetClientJarPath(mcDir, mcVersion);
            var encoded = Uri.EscapeDataString(mcVersion);

            try
            {
                await DownloadToFileAsync($"https://bmclapi2.bangbang93.com/version/{encoded}/client", dest, ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            // 镜像失败：从刚存下的版本 JSON 里取官方 downloads.client.url
            var json = await File.ReadAllTextAsync(GetVersionJsonPath(mcDir, mcVersion), ct);

            using var doc = JsonDocument.Parse(json);
            var url = doc.RootElement.GetProperty("downloads").GetProperty("client").GetProperty("url").GetString();

            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidDataException("版本 JSON 里没有 client 下载地址");

            await DownloadToFileAsync(url, dest, ct);
        }

        /// <summary>先写 .downloading 再改名，避免下到一半被杀进程留下半截 jar。</summary>
        private static async Task DownloadToFileAsync(string url, string dest, CancellationToken ct)
        {
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var tmp = dest + ".downloading";

            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await resp.Content.CopyToAsync(fs, ct);
            }

            File.Move(tmp, dest, true);
        }
    }
}
