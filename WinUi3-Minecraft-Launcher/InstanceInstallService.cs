using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>从版本选择页跳进安装页时带的参数：这次是「修改已有实例」，不是新建。</summary>
    public class ModifyInstallArgs
    {
        public string MinecraftPath { get; set; } = "";
        public string InstanceName { get; set; } = "";
    }

    /// <summary>一个本地实例的体检报告：它是谁、跑在哪个原版核心上、身上挂着什么加载器。</summary>
    public class InstanceInfo
    {
        public string Name { get; set; } = "";
        public string Dir { get; set; } = "";
        public string JsonPath { get; set; } = "";

        /// <summary>底下的原版核心版本，如 1.20.1。</summary>
        public string BaseVersion { get; set; } = "";

        /// <summary>原版 / Fabric / Quilt / Forge / NeoForge / OptiFine。</summary>
        public string Loader { get; set; } = "原版";

        /// <summary>加载器版本号，原版时为空。</summary>
        public string LoaderVersion { get; set; } = "";

        /// <summary>JSON 里声明的 Java 主版本，没写就是 0（交给启动器自己猜）。</summary>
        public int JavaMajor { get; set; }

        public bool Exists { get; set; }
        public bool IsLoader => Loader != "原版";
    }

    /// <summary>
    /// 「修改实例安装」的地基：识别、备份、回滚、写新 JSON。
    /// 换加载器时旧的 libraries 留在共享目录不动（别的实例可能还在用），只换实例自己的 JSON。
    /// </summary>
    public static class InstanceInstallService
    {
        private static readonly string[] LoaderMarkers =
        {
            "net.fabricmc:fabric-loader",
            "org.quiltmc:quilt-loader",
            "net.minecraftforge:forge",
            "net.neoforged:neoforge",
            "net.neoforged:forge",
            "optifine:OptiFine"
        };

        public static InstanceInfo Inspect(string mcDir, string name)
        {
            var info = new InstanceInfo
            {
                Name = name,
                Dir = Path.Combine(mcDir, "versions", name)
            };

            if (!Directory.Exists(info.Dir)) return info;

            info.Exists = true;

            var jsonPath = Path.Combine(info.Dir, name + ".json");
            if (!File.Exists(jsonPath))
            {
                // 目录里可能只有一个别的名字的 json（比如手动塞进去的），退一步认它
                var any = Directory.GetFiles(info.Dir, "*.json").FirstOrDefault();
                if (any == null) return info;
                jsonPath = any;
            }

            info.JsonPath = jsonPath;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                var root = doc.RootElement;

                var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var inherits = root.TryGetProperty("inheritsFrom", out var inhEl) ? inhEl.GetString() ?? "" : "";

                info.BaseVersion = !string.IsNullOrEmpty(inherits) ? inherits : GuessBase(id);

                if (root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array)
                {
                    var found = false;

                    foreach (var lib in libs.EnumerateArray())
                    {
                        if (found) break;

                        var libName = lib.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        if (string.IsNullOrEmpty(libName)) continue;

                        foreach (var marker in LoaderMarkers)
                        {
                            if (!libName.StartsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;

                            info.Loader = marker switch
                            {
                                "net.fabricmc:fabric-loader" => "Fabric",
                                "org.quiltmc:quilt-loader" => "Quilt",
                                "net.minecraftforge:forge" => "Forge",
                                "net.neoforged:neoforge" => "NeoForge",
                                "net.neoforged:forge" => "NeoForge",
                                _ => "OptiFine"
                            };

                            var parts = libName.Split(':');
                            if (parts.Length >= 3) info.LoaderVersion = parts[2];

                            found = true;
                            break;
                        }
                    }
                }

                if (root.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var mv))
                {
                    info.JavaMajor = mv.GetInt32();
                }

                // 兜底：JSON 里没写 libraries 的老版本，靠 id 猜
                if (info.Loader == "原版")
                {
                    var lower = id.ToLowerInvariant();
                    if (lower.Contains("fabric")) info.Loader = "Fabric";
                    else if (lower.Contains("quilt")) info.Loader = "Quilt";
                    else if (lower.Contains("neoforge")) info.Loader = "NeoForge";
                    else if (lower.Contains("forge")) info.Loader = "Forge";
                    else if (lower.Contains("optifine")) info.Loader = "OptiFine";
                }
            }
            catch
            {
                // JSON 坏了就当它是原版，至少别让页面崩
            }

            if (string.IsNullOrEmpty(info.BaseVersion)) info.BaseVersion = GuessBase(name);
            return info;
        }

        /// <summary>1.20.1-forge-47.2.0 / 1.20.1-Fabric_0.15 之类，从名字里刮出版本号。</summary>
        private static string GuessBase(string id)
        {
            var match = System.Text.RegularExpressions.Regex.Match(id, @"^\d+\.\d+(\.\d+)?");
            return match.Success ? match.Value : id;
        }

        /// <summary>把整个实例目录压进 X:\WML\Backup，返回 zip 路径。</summary>
        public static string BackupInstance(string mcDir, string name)
        {
            var dir = Path.Combine(mcDir, "versions", name);
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"实例目录不存在：{dir}");

            var backupDir = Path.Combine(AppPaths.Root, "Backup");
            Directory.CreateDirectory(backupDir);

            var zip = Path.Combine(backupDir, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
            if (File.Exists(zip)) File.Delete(zip);

            ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, false);
            return zip;
        }

        /// <summary>回滚：删掉被改坏的实例目录，把备份解回去。</summary>
        public static void RestoreInstance(string mcDir, string name, string zipPath)
        {
            if (!File.Exists(zipPath)) throw new FileNotFoundException("备份文件不见了", zipPath);

            var dir = Path.Combine(mcDir, "versions", name);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);

            Directory.CreateDirectory(dir);
            ZipFile.ExtractToDirectory(zipPath, dir, true);
        }

        /// <summary>把实例恢复成纯原版：只留一个继承 base 的最小 JSON。</summary>
        public static void WriteVanillaJson(string mcDir, string name, string baseVersion)
        {
            var dir = Path.Combine(mcDir, "versions", name);
            Directory.CreateDirectory(dir);

            var json = new JsonObject
            {
                ["id"] = name,
                ["inheritsFrom"] = baseVersion,
                ["type"] = "release"
            };

            File.WriteAllText(Path.Combine(dir, name + ".json"), json.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true
            }));
        }

        /// <summary>把加载器给的 JSON 改成「属于这个实例」的：id 必须是实例名，方便 CmlLib 认。</summary>
        public static void WriteLoaderJson(string mcDir, string name, string rawJson)
        {
            var dir = Path.Combine(mcDir, "versions", name);
            Directory.CreateDirectory(dir);

            var node = JsonNode.Parse(rawJson) as JsonObject
                         ?? throw new InvalidDataException("加载器返回的 JSON 解析失败");

            node["id"] = name;

            File.WriteAllText(Path.Combine(dir, name + ".json"), node.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true
            }));
        }

        /// <summary>Forge / NeoForge / OptiFine 安装器会自己建一个 &lt;mc&gt;-xxx 目录，这里把它的 JSON 捞出来。</summary>
        public static string? TakeInstallerJson(string mcDir, string expectedDirName)
        {
            var dir = Path.Combine(mcDir, "versions", expectedDirName);
            if (!Directory.Exists(dir)) return null;

            var json = Directory.GetFiles(dir, "*.json").FirstOrDefault();
            if (json == null) return null;

            var text = File.ReadAllText(json);
            try { Directory.Delete(dir, true); } catch { }
            return text;
        }

        /// <summary>安装器目录名猜不准时的兜底：扫 versions 里带这个版本号、且是刚生成的新目录。</summary>
        public static string? TakeInstallerJsonByHint(string mcDir, string hint, DateTime sinceUtc, string excludeName)
        {
            var versionsDir = Path.Combine(mcDir, "versions");
            if (!Directory.Exists(versionsDir) || string.IsNullOrEmpty(hint)) return null;

            var dir = Directory.GetDirectories(versionsDir)
                .Where(d =>
                {
                    var n = Path.GetFileName(d);
                    return !string.Equals(n, excludeName, StringComparison.OrdinalIgnoreCase)
                        && n.Contains(hint, StringComparison.OrdinalIgnoreCase)
                        && Directory.GetLastWriteTimeUtc(d) >= sinceUtc.AddMinutes(-1);
                })
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (dir == null) return null;

            var json = Directory.GetFiles(dir, "*.json").FirstOrDefault();
            if (json == null) return null;

            var text = File.ReadAllText(json);
            try { Directory.Delete(dir, true); } catch { }
            return text;
        }

        /// <summary>实例里还留着的旧加载器 JSON 先删掉，反正有备份。</summary>
        public static void RemoveInstanceJson(string mcDir, string name)
        {
            var json = Path.Combine(mcDir, "versions", name, name + ".json");
            try { if (File.Exists(json)) File.Delete(json); } catch { }
        }

        /// <summary>备份目录里离现在最近的一份，用来给用户「手动回滚」兜底。</summary>
        public static string? LatestBackup(string name)
        {
            try
            {
                var dir = Path.Combine(AppPaths.Root, "Backup");
                if (!Directory.Exists(dir)) return null;

                return Directory.GetFiles(dir, name + "_*.zip")
                    .OrderByDescending(File.GetLastWriteTime)
                    .FirstOrDefault();
            }
            catch { return null; }
        }
    }
}
