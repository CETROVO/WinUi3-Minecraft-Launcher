﻿using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
        public static string GetVersionDir(string mcDir, string mcVersion)
            => Path.Combine(mcDir, "versions", mcVersion);

        public static string GetVersionJsonPath(string mcDir, string mcVersion)
            => Path.Combine(GetVersionDir(mcDir, mcVersion), mcVersion + ".json");

        public static string GetClientJarPath(string mcDir, string mcVersion)
            => Path.Combine(GetVersionDir(mcDir, mcVersion), mcVersion + ".jar");

        /// <summary>
        /// 依赖标记文件名。
        /// 🚨 装 Fabric / Forge 时我们会把原版 JSON（和需要的 jar）准备到 versions\&lt;原版&gt;，
        /// 那是「父版本依赖」，不是玩家要玩的实例。以前它和真实实例混在一个列表里，
        /// 用户装完 Fabric 就多出一个莫名其妙的原版。用这个标记把两者分开。
        /// </summary>
        public const string DependencyMarkerFileName = ".wml-dependency";

        public static bool IsDependencyDir(string versionDir)
        {
            try { return File.Exists(Path.Combine(versionDir, DependencyMarkerFileName)); }
            catch { return false; }
        }

        public static bool IsDependencyOnly(string mcDir, string mcVersion)
            => IsDependencyDir(GetVersionDir(mcDir, mcVersion));

        /// <summary>标记成「只作为父版本依赖」，版本列表里不再显示。</summary>
        public static void MarkAsDependency(string mcDir, string mcVersion)
        {
            try
            {
                var dir = GetVersionDir(mcDir, mcVersion);
                Directory.CreateDirectory(dir);

                File.WriteAllText(Path.Combine(dir, DependencyMarkerFileName),
                    "这个原版仅作为加载器实例的父版本依赖（inheritsFrom），不是玩家单独安装的实例。\n" +
                    "启动器不会把它列进版本/实例列表。\n" +
                    "删掉它会导致依赖它的 Fabric / Forge 等实例无法启动。\n");
            }
            catch (Exception ex)
            {
                LogService.Warn($"写依赖标记失败 {mcVersion}：{ex.Message}");
            }
        }

        /// <summary>用户主动安装了这个原版，它就不再是纯依赖了。</summary>
        public static void ClearDependencyMark(string mcDir, string mcVersion)
        {
            try
            {
                var marker = Path.Combine(GetVersionDir(mcDir, mcVersion), DependencyMarkerFileName);
                if (File.Exists(marker)) File.Delete(marker);
            }
            catch { }
        }

        public static bool HasVersionJson(string mcDir, string mcVersion)
        {
            try
            {
                var path = GetVersionJsonPath(mcDir, mcVersion);

                // 🚨 不能只看「文件存在且非空」：以前写坏的半截 JSON 会被当成"已就绪"，
                // 后面 CmlLib 读它直接崩，用户还得手动删目录。这里至少要能解析出 id。
                if (!File.Exists(path) || new FileInfo(path).Length < 2) return false;

                using var stream = File.OpenRead(path);
                using var doc = JsonDocument.Parse(stream);
                return doc.RootElement.TryGetProperty("id", out _);
            }
            catch { return false; }
        }

        /// <summary>
        /// 把 versions\&lt;原版&gt;\&lt;原版&gt;.jar 硬链接到实例目录，骗过 CmlLib 的 CheckFile：
        /// 它看到 &lt;实例&gt;.jar 已经存在，就不会再下一份 20MB。
        /// 同一个卷上硬链接不占额外空间；失败（FAT32 / 网络盘）才退回复制。
        /// </summary>
        public static bool TryLinkClientJar(string mcDir, string mcVersion, string instanceName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(instanceName)) return false;
                if (string.Equals(mcVersion, instanceName, StringComparison.OrdinalIgnoreCase)) return true;   // 本来就是同一个版本

                var src = GetClientJarPath(mcDir, mcVersion);

                // 只链接大小像样的 jar，别把下了一半的残file 链过去
                if (!File.Exists(src) || new FileInfo(src).Length < 1024 * 1024) return false;

                var dst = Path.Combine(GetVersionDir(mcDir, instanceName), instanceName + ".jar");
                if (File.Exists(dst)) return true;

                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

                if (CreateHardLink(dst, src, IntPtr.Zero)) return true;

                // 硬链接失败（比如目标目录在另一个分区），退回复制
                File.Copy(src, dst, false);
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn($"链接原版 jar 到 {instanceName} 失败：{ex.Message}");
                return false;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        /// <summary>
        /// 父版本统一放在启动器自己的 .minecraft（AppPaths.DefaultMinecraftDir），
        /// 再以「目录联接（junction）」挂到玩家实际使用的 .minecraft\versions 下。
        ///
        /// 这样不管玩家把 .minecraft 选在哪个盘，原版文件都只在 WML 目录里存一份：
        /// - 同一个目录直接用；
        /// - 不同目录优先建 junction（跨盘零拷贝，CmlLib 读取时透明跟随）；
        /// - junction 建不了（权限/文件系统不支持）再逐文件硬链接，同卷也不占空间；
        /// - 最后才退回复制。
        /// </summary>
        public static bool ExposeParentVersion(string targetMcDir, string parentVersion)
        {
            try
            {
                var realDir = GetVersionDir(AppPaths.DefaultMinecraftDir, parentVersion);
                if (!Directory.Exists(realDir)) return false;

                if (SameDir(targetMcDir, AppPaths.DefaultMinecraftDir)) return true;

                var linkPath = GetVersionDir(targetMcDir, parentVersion);
                Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);

                // 已经有了（旧数据或上次建的联接）就不再动
                if (Directory.Exists(linkPath)) return true;

                if (TryCreateJunction(linkPath, realDir))
                {
                    LogService.Info($"[依赖] {parentVersion} 以目录联接指向 {realDir}");
                    return true;
                }

                Directory.CreateDirectory(linkPath);

                foreach (var file in Directory.GetFiles(realDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(realDir, file);
                    var dst = Path.Combine(linkPath, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

                    if (File.Exists(dst)) continue;
                    if (!CreateHardLink(dst, file, IntPtr.Zero))
                        File.Copy(file, dst, false);
                }

                LogService.Info($"[依赖] {parentVersion} 以硬链接映射到 {linkPath}");
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn($"[依赖] 暴露父版本 {parentVersion} 失败：{ex.Message}");
                return false;
            }
        }

        /// <summary>安全删除：只删联接本身，绝不递归删到目标目录里去。</summary>
        public static void RemoveParentLink(string targetMcDir, string parentVersion)
        {
            try
            {
                if (SameDir(targetMcDir, AppPaths.DefaultMinecraftDir)) return;

                var linkPath = GetVersionDir(targetMcDir, parentVersion);
                if (!Directory.Exists(linkPath)) return;

                var attrs = File.GetAttributes(linkPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(linkPath, false);   // 只删联接
                    LogService.Info($"[依赖] 已移除目录联接 {linkPath}");
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"[依赖] 移除目录联接 {parentVersion} 失败：{ex.Message}");
            }
        }

        private static bool TryCreateJunction(string linkPath, string targetDir)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var p = Process.Start(psi);
                if (p == null) return false;

                if (!p.WaitForExit(8000))
                {
                    try { p.Kill(); } catch { }
                    return false;
                }

                return p.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch { return false; }
        }

        private static bool SameDir(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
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

        /// <summary>
        /// 版本 JSON 只请求这一次，所以失败就重试 + 换源，别让用户对着「正在获取版本信息」发呆。
        /// 请求统一交给 MultiThreadDownloader，那边的 host 闸门和 429 退避是全局共享的。
        /// </summary>
        /// <summary>
        /// 版本 JSON：两个源**同时**去拉，谁先回来用谁的。
        /// 🚨 以前是「bmclapi 先试 2 次，失败再去拉 200KB 的官方 manifest」，
        /// 而 bmclapi 一旦在冷却里（启动预热把它配额打爆了），就要一路干等 + 重试几十秒，
        /// 界面就卡在「正在获取 Minecraft xxx 版本信息」。
        /// </summary>
        private static async Task<string> GetVersionJsonTextAsync(string mcVersion, CancellationToken ct)
        {
            var encoded = Uri.EscapeDataString(mcVersion);

            var sources = new List<Func<CancellationToken, Task<string>>>
            {
                t => MultiThreadDownloader.GetStringAsync($"https://bmclapi2.bangbang93.com/version/{encoded}/json", t),
                t => FetchOfficialVersionJsonAsync(mcVersion, t)
            };

            using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var remaining = sources.Count;
            var errors = new List<string>();

            foreach (var fetch in sources)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var text = await fetch(race.Token).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(text) || !text.Contains("\"id\"", StringComparison.Ordinal))
                            throw new IOException("返回内容不像版本 JSON");

                        if (tcs.TrySetResult(text))
                        {
                            LogService.Info($"[版本JSON] 采用 {text.Length} 字节的响应");
                            try { race.Cancel(); } catch { }    // 另一条别白跑，省配额
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (errors) errors.Add(ex.Message);

                        if (Interlocked.Decrement(ref remaining) == 0)
                            tcs.TrySetException(new IOException($"拉版本 JSON 失败：{string.Join("；", errors)}"));
                    }
                });
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        /// <summary>
        /// 官方源：先读本地缓存的版本清单（24 小时有效），没有再拉 manifest。
        /// manifest 有 200KB，每次下载都重拉纯属浪费，而且国内拉它很慢。
        /// </summary>
        private static async Task<string> FetchOfficialVersionJsonAsync(string mcVersion, CancellationToken ct)
        {
            var cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WML");
            var cachePath = Path.Combine(cacheDir, "version-manifest.json");

            string? manifest = null;

            try
            {
                if (File.Exists(cachePath) && DateTime.Now - File.GetLastWriteTime(cachePath) < TimeSpan.FromHours(24))
                    manifest = await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false);
            }
            catch { }

            if (manifest == null)
            {
                manifest = await MultiThreadDownloader.GetStringAsync(
                    "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json", ct).ConfigureAwait(false);

                try
                {
                    Directory.CreateDirectory(cacheDir);
                    await File.WriteAllTextAsync(cachePath, manifest, ct).ConfigureAwait(false);
                }
                catch { }
            }

            using var doc = JsonDocument.Parse(manifest);
            foreach (var item in doc.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (item.GetProperty("id").GetString() != mcVersion) continue;

                var url = item.GetProperty("url").GetString();
                if (string.IsNullOrWhiteSpace(url)) break;

                return await MultiThreadDownloader.GetStringAsync(url, ct).ConfigureAwait(false);
            }

            throw new InvalidOperationException($"官方清单里找不到 Minecraft {mcVersion}");
        }

        /// <summary>
        /// client.jar：三条源（BMCLAPI 版本接口 / BMCLAPI 对象接口 / 官方直链）先测速再下。
        /// 单源在国内容易被卡到 60KB/s，多源才有机会跑起来。
        /// </summary>
        private static async Task DownloadClientJarAsync(string mcDir, string mcVersion, CancellationToken ct)
        {
            var dest = GetClientJarPath(mcDir, mcVersion);
            var encoded = Uri.EscapeDataString(mcVersion);

            // 🚨 不要再把 bmclapi 的 /version/../client 放第一位：
            // 实测它 302 到 piston-data，等于绕一圈还是走国外链路，还白白吃它的限流配额。
            // 这里直接列官方两套 CDN（piston-data / launcher.mojang，后者实测单流更快），
            // 再加上 bmclapi 的国内下载节点（178965）作为兜底。
            var candidates = new List<string>();

            long size = 0;

            try
            {
                var json = await File.ReadAllTextAsync(GetVersionJsonPath(mcDir, mcVersion), ct);

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("downloads", out var dl)
                    && dl.TryGetProperty("client", out var client))
                {
                    if (client.TryGetProperty("url", out var u) && u.GetString() is string officialUrl && officialUrl.Length > 0)
                        candidates.Add(officialUrl);

                    if (client.TryGetProperty("sha1", out var sh) && sh.GetString() is string sha1 && sha1.Length > 0)
                    {
                        candidates.Add($"https://launcher.mojang.com/v1/objects/{sha1}/client.jar");
                        candidates.Add($"https://bmclapi.178965.xyz/download/{sha1}?name=client.jar");
                    }

                    if (client.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var sv)) size = sv;
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"读取 client 下载信息失败：{ex.Message}");
            }

            if (candidates.Count == 0)
                throw new InvalidDataException("版本 JSON 里没有 client 下载地址");

            await MirrorDownloader.DownloadAsync(candidates, dest, size, null, true, ct);
        }
    }
}
