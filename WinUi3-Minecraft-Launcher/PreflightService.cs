using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 启动前自检。目的只有一个：缺什么当场说人话，别让 CmlLib 抛一串英文堆栈把用户吓走。
    /// 检查项都做过「不检查也能启动」的确认，能容忍的只给警告，不能容忍的才算阻塞。
    /// </summary>
    public static class PreflightService
    {
        public sealed class Problem
        {
            public string Title { get; init; } = "";
            public string Detail { get; init; } = "";

            /// <summary>true = 这个不修就起不来。</summary>
            public bool Blocking { get; init; }
        }

        public sealed class Result
        {
            public List<Problem> Problems { get; } = new();

            public bool HasBlocking => Problems.Any(p => p.Blocking);

            public bool Ok => Problems.Count == 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        /// <summary>物理内存总量（MB）。拿不到就返回 0，后续检查自动跳过。</summary>
        public static ulong TotalPhysicalMemoryMb()
        {
            try
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref status))
                    return status.ullTotalPhys / 1024 / 1024;
            }
            catch { }

            return 0;
        }

        /// <param name="maxRamMb">当前分配的最大内存（-Xmx）。</param>
        public static Result Check(string? mcDir, string? versionName, int maxRamMb, string? javaPath)
        {
            var result = new Result();

            if (string.IsNullOrWhiteSpace(mcDir) || string.IsNullOrWhiteSpace(versionName))
            {
                result.Problems.Add(new Problem
                {
                    Title = "还没选版本",
                    Detail = "先在「启动」页选一个版本和 .minecraft 目录。",
                    Blocking = true
                });
                return result;
            }

            // 1. 实例目录
            var versionDir = Path.Combine(mcDir, "versions", versionName);
            if (!Directory.Exists(versionDir))
            {
                result.Problems.Add(new Problem
                {
                    Title = "实例目录不存在",
                    Detail = $"找不到 versions\\{versionName}。\n可能被手动删了，或者目录被改到了别的位置。",
                    Blocking = true
                });
            }

            // 2. 版本 JSON：能解析、且有 id 才算数
            var jsonPath = Path.Combine(versionDir, versionName + ".json");
            if (!File.Exists(jsonPath))
            {
                result.Problems.Add(new Problem
                {
                    Title = "版本 JSON 缺失",
                    Detail = $"缺少 {versionName}.json。\n可以在「下载」页重新安装这个版本（会补 JSON，不会重下已完成的文件）。",
                    Blocking = true
                });
            }
            else
            {
                try
                {
                    using var stream = File.OpenRead(jsonPath);
                    using var doc = JsonDocument.Parse(stream);

                    if (!doc.RootElement.TryGetProperty("id", out _))
                        throw new JsonException("没有 id 字段");
                }
                catch (Exception ex)
                {
                    result.Problems.Add(new Problem
                    {
                        Title = "版本 JSON 已损坏",
                        Detail = $"{versionName}.json 解析失败：{ex.Message}\n重新下载这个版本即可修复，存档和 mods 不受影响。",
                        Blocking = true
                    });
                }
            }

            // 3. Java
            if (!string.IsNullOrWhiteSpace(javaPath) && !File.Exists(javaPath))
            {
                result.Problems.Add(new Problem
                {
                    Title = "Java 路径无效",
                    Detail = $"配置里的 Java 路径不存在：\n{javaPath}\n\n到「设置」里重新选一下，或者让启动器自动检测。",
                    Blocking = true
                });
            }

            // 4. 内存
            var totalMb = TotalPhysicalMemoryMb();
            if (totalMb > 0)
            {
                if ((ulong)Math.Max(0, maxRamMb) > totalMb)
                {
                    result.Problems.Add(new Problem
                    {
                        Title = "分配内存超过物理内存",
                        Detail = $"现在是 {maxRamMb} MB，这台机器只有 {totalMb} MB。\n开这么大游戏反而会疯狂换页，把内存调到 {totalMb / 2} MB 左右更稳。",
                        Blocking = true
                    });
                }
                else if ((ulong)Math.Max(0, maxRamMb) > totalMb * 8 / 10)
                {
                    result.Problems.Add(new Problem
                    {
                        Title = "分配内存偏大",
                        Detail = $"现在是 {maxRamMb} MB，接近这台机器的上限（{totalMb} MB）。\n带着浏览器一起玩可能会卡，建议留 1 GB 以上给系统。",
                        Blocking = false
                    });
                }
            }

            // 5. 磁盘
            if (!CheckDiskSpace(mcDir, 1024, out var freeMb))
            {
                result.Problems.Add(new Problem
                {
                    Title = "磁盘空间不足",
                    Detail = $"游戏目录所在盘只剩 {freeMb} MB。\n至少留 1 GB，不然资源文件和存档都写不进去。",
                    Blocking = false
                });
            }

            // 6. 资源索引（没有会变成紫黑方块，但不影响进游戏）
            if (!Directory.Exists(Path.Combine(mcDir, "assets")))
            {
                result.Problems.Add(new Problem
                {
                    Title = "资源文件缺失",
                    Detail = "assets 目录不在，进游戏后字体、音效、材质可能异常。\n在「下载」页重装该版本可以补齐。",
                    Blocking = false
                });
            }

            return result;
        }

        /// <summary>检查某个目录所在盘的剩余空间是否够 needMb。</summary>
        public static bool CheckDiskSpace(string path, long needMb, out long freeMb)
        {
            freeMb = 0;

            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return true;

                var drive = new DriveInfo(root);
                if (!drive.IsReady) return true;

                freeMb = drive.AvailableFreeSpace / 1024 / 1024;
                return freeMb >= needMb;
            }
            catch
            {
                // 查不出来就别拦着用户
                return true;
            }
        }

        /// <summary>把检查结果拼成一段能读的文字。</summary>
        public static string ToText(Result result)
        {
            return string.Join("\n\n", result.Problems.Select(p => $"• {p.Title}\n{p.Detail}"));
        }
    }
}
