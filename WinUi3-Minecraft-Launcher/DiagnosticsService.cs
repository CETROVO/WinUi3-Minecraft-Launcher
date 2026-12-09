using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 导出诊断包：一个 zip，里面是日志 + 配置（已脱敏）+ 实例清单 + 环境信息。
    /// 目的：让用户发一句「帮我看看」，我们就能拿到判断所需的一切，不用来回问。
    /// 🚨 配置里的 accessToken / refreshToken / clientSecret 必须打码，绝不能原样塞进包里。
    /// </summary>
    public static class DiagnosticsService
    {
        private static readonly Regex SecretPattern = new Regex(
            @"(?im)^(\s*(?:access_?token|refresh_?token|token|client_?secret|password|secret)\s*=\s*)(.+)$",
            RegexOptions.Compiled);

        public static string ExportDirectory => Path.Combine(AppPaths.Root, "Diagnostics");

        /// <summary>导出一个诊断包，返回 zip 的完整路径。失败抛异常，调用方负责提示。</summary>
        public static string Export(string? mcDir)
        {
            Directory.CreateDirectory(ExportDirectory);

            var zipPath = Path.Combine(ExportDirectory, $"WML-诊断-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

            // ① 最近 5 份启动器日志
            try
            {
                if (Directory.Exists(LogService.LogDirectory))
                {
                    var logs = Directory.GetFiles(LogService.LogDirectory, "*.log")
                        .OrderByDescending(File.GetLastWriteTime)
                        .Take(5);

                    foreach (var log in logs)
                    {
                        try { zip.CreateEntryFromFile(log, "Logs/" + Path.GetFileName(log)); }
                        catch { }
                    }
                }
            }
            catch { }

            // ② 配置（脱敏）
            try
            {
                if (File.Exists(AppPaths.ConfigPath))
                {
                    var text = File.ReadAllText(AppPaths.ConfigPath);
                    text = SecretPattern.Replace(text, "$1***已隐藏***");

                    var entry = zip.CreateEntry("Config.ini");
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    writer.Write(text);
                }
            }
            catch { }

            // ③ 实例清单
            try
            {
                var entry = zip.CreateEntry("versions.txt");
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(BuildVersionInventory(mcDir));
            }
            catch { }

            // ④ 环境信息
            try
            {
                var entry = zip.CreateEntry("environment.txt");
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(BuildEnvironment(mcDir));
            }
            catch { }

            return zipPath;
        }

        private static string BuildVersionInventory(string? mcDir)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Minecraft 目录：{mcDir ?? "(未选)"}");
            sb.AppendLine();

            if (string.IsNullOrWhiteSpace(mcDir)) return sb.ToString();

            var versionsDir = Path.Combine(mcDir, "versions");
            if (!Directory.Exists(versionsDir))
            {
                sb.AppendLine("(versions 目录不存在)");
                return sb.ToString();
            }

            foreach (var dir in Directory.GetDirectories(versionsDir).OrderBy(d => d))
            {
                var name = Path.GetFileName(dir);
                var json = Path.Combine(dir, name + ".json");
                var jar = Path.Combine(dir, name + ".jar");

                sb.Append($"{name} | json:{(File.Exists(json) ? "有" : "无")}");

                if (File.Exists(jar))
                    sb.Append($" | jar:{new FileInfo(jar).Length / 1024 / 1024}MB");
                else
                    sb.Append(" | jar:无（可能走父版本或硬链接）");

                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static string BuildEnvironment(string? mcDir)
        {
            var sb = new StringBuilder();
            sb.AppendLine("======== WML 环境信息 ========");
            sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"系统：{Environment.OSVersion}");
            sb.AppendLine($"进程：{(Environment.Is64BitProcess ? "x64" : "x86")}");
            sb.AppendLine($"CPU 逻辑核心：{Environment.ProcessorCount}");
            sb.AppendLine($"物理内存：{PreflightService.TotalPhysicalMemoryMb()} MB");
            sb.AppendLine($"启动器根目录：{AppPaths.Root}");
            sb.AppendLine($"配置目录：{AppPaths.ConfigDir}");
            sb.AppendLine($"日志目录：{LogService.LogDirectory}");
            sb.AppendLine($"当前日志：{LogService.CurrentLogFile ?? "(未初始化)"}");
            sb.AppendLine($"Minecraft 目录：{mcDir ?? "(未选)"}");
            sb.AppendLine($"Java 路径：{LauncherState.JavaPath ?? "(自动检测)"}");
            sb.AppendLine($"内存分配：{LauncherState.MaxRamMb} MB（自动：{LauncherState.AutoMemory}）");
            sb.AppendLine($"当前版本：{LauncherState.CurrentVersionName ?? "(未选)"}");
            sb.AppendLine($"版本隔离：{LauncherState.VersionIsolation}（自动：{LauncherState.AutoIsolation}）");

            // 磁盘
            try
            {
                foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
                {
                    sb.AppendLine($"磁盘 {drive.Name} 剩余 {drive.AvailableFreeSpace / 1024 / 1024 / 1024} GB / 共 {drive.TotalSize / 1024 / 1024 / 1024} GB");
                }
            }
            catch { }

            return sb.ToString();
        }
    }
}
