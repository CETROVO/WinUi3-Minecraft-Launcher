using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>崩溃对话框上的主动作类型，MainWindow 据此决定点按钮干什么。</summary>
    public enum CrashActionKind
    {
        None,
        OpenReport,       // 打开最新 crash-report
        OpenLog,          // 打开 latest.log
        OpenJavaDownload, // 打开 JDK 下载页
        OpenModsFolder,   // 打开 mods 目录
        OpenGameFolder    // 打开 .minecraft 实例目录
    }

    /// <summary>一次崩溃分析的结论。全部是可直接显示的人话，不含裸堆栈。</summary>
    public sealed class CrashDiagnosis
    {
        /// <summary>一句话结论，例如“内存不够，Java 被系统杀掉了”。</summary>
        public string Title { get; set; } = "游戏异常退出";

        /// <summary>为什么这么判断（引用日志里的关键行）。</summary>
        public string Evidence { get; set; } = "";

        /// <summary>建议用户怎么做。</summary>
        public string Suggestion { get; set; } = "";

        public string? ReportPath { get; set; }
        public string? LogPath { get; set; }
        public string? GameDir { get; set; }

        public CrashActionKind PrimaryAction { get; set; } = CrashActionKind.OpenReport;

        /// <summary>主动作按钮文案。</summary>
        public string PrimaryButtonText { get; set; } = "打开崩溃报告";

        /// <summary>命中的规则 id，便于写日志统计；没命中为 unknown。</summary>
        public string RuleId { get; set; } = "unknown";
    }

    /// <summary>
    /// 读最新 crash-report + latest.log 尾部，按常见崩溃规则给出结论。
    /// 纯静态、不弹 UI、不抛异常（读不到文件就当没有），方便 MainWindow 直接 await Task.Run 调用。
    /// </summary>
    public static class CrashAnalyzer
    {
        // 单个文件最多扫描的字符数。crash-report 一般几百 KB，超大整合包日志可能几十 MB，
        // 只取“开头描述 + 尾部堆栈”，避免把整个文件读进内存。
        private const int MaxHeadChars = 60_000;
        private const int MaxTailChars = 120_000;
        private const int MaxEvidenceLines = 3;
        private const int EvidenceLineMaxLength = 260;

        private static readonly Regex ExitCodeRegex =
            new(@"退出码\s*(-?\d+)|exit code\s*(-?\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 判断这次异常值不值得做崩溃分析。
        /// “请先选择版本”“AccessToken 为空”这类业务校验异常不该弹崩溃窗。
        /// </summary>
        public static bool ShouldAnalyze(string? mcDir, string? exceptionMessage, int? exitCode)
        {
            // 非 0 退出码才算异常；正常关闭（0）继续看异常文本/崩溃报告时间
            if (exitCode.HasValue && exitCode.Value != 0) return true;

            if (!string.IsNullOrWhiteSpace(exceptionMessage))
            {
                var m = exceptionMessage;
                if (m.Contains("游戏进程已退出") || m.Contains("退出码") ||
                    m.Contains("Java", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("Exception", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 最近 10 分钟内产生过崩溃报告，基本可以认定是刚崩的
            try
            {
                var latest = FindLatestReport(mcDir);
                if (latest != null &&
                    DateTime.Now - File.GetLastWriteTime(latest) < TimeSpan.FromMinutes(10))
                    return true;
            }
            catch { }

            return false;
        }

        /// <summary>从“游戏进程已退出（退出码 1）”这类异常文本里抠退出码。</summary>
        public static int? TryParseExitCode(string? text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var match = ExitCodeRegex.Match(text);
            if (!match.Success) return null;

            var raw = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            return int.TryParse(raw, out var code) ? code : null;
        }

        public static CrashDiagnosis? Analyze(string? mcDir, string? versionName, int? exitCode, string? exceptionMessage)
        {
            try
            {
                var reportPath = FindLatestReport(mcDir);
                var logPath = FindLatestLog(mcDir);

                var reportText = ReadHeadAndTail(reportPath);
                var logText = ReadTail(logPath);
                var all = string.Join('\n', exceptionMessage ?? "", reportText, logText);

                // 连报告、日志、退出码都没有，说明不是游戏崩溃（多半是启动器自身校验），不弹分析窗。
                if (reportPath == null && logPath == null && !exitCode.HasValue &&
                    string.IsNullOrWhiteSpace(exceptionMessage))
                    return null;

                var diag = MatchRules(all, versionName, exitCode);
                diag.ReportPath = reportPath;
                diag.LogPath = logPath;
                diag.GameDir = mcDir;

                // 证据行：优先从 crash-report 抓，抓不到再从日志抓
                diag.Evidence = ExtractEvidence(reportText, logText, diag.RuleId);

                // 主动作兜底：规则没指定时，有报告开报告，否则开日志，再不行开目录
                if (diag.PrimaryAction == CrashActionKind.None)
                {
                    if (reportPath != null)
                    {
                        diag.PrimaryAction = CrashActionKind.OpenReport;
                        diag.PrimaryButtonText = "打开崩溃报告";
                    }
                    else if (logPath != null)
                    {
                        diag.PrimaryAction = CrashActionKind.OpenLog;
                        diag.PrimaryButtonText = "打开游戏日志";
                    }
                    else if (!string.IsNullOrWhiteSpace(mcDir) && Directory.Exists(mcDir))
                    {
                        diag.PrimaryAction = CrashActionKind.OpenGameFolder;
                        diag.PrimaryButtonText = "打开游戏目录";
                    }
                }

                return diag;
            }
            catch
            {
                // 分析器自己绝不能把启动流程再搞崩
                return null;
            }
        }

        // ---------------------------------------------------------------------
        // 规则表。顺序即优先级：越具体、越常见的越靠前。
        // 每条 = (id, 结论, 建议, 动作, 按钮文案, 命中正则)
        // ---------------------------------------------------------------------
        private sealed class Rule
        {
            public string Id { get; }
            public string Title { get; }
            public string Suggestion { get; }
            public CrashActionKind Action { get; }
            public string ButtonText { get; }
            public string[] Patterns { get; }

            public Rule(string id, string title, string suggestion,
                CrashActionKind action, string buttonText, params string[] patterns)
            {
                Id = id;
                Title = title;
                Suggestion = suggestion;
                Action = action;
                ButtonText = buttonText;
                Patterns = patterns;
            }
        }

        private static readonly Rule[] Rules =
        {
            new("manual-debug-crash",
                "很抱歉，你的 MC 出了点问题，但这是你自己触发的！",
                "难道你真的没有什么事想做吗...",
                CrashActionKind.OpenReport, "打开崩溃报告",
                @"Manually triggered debug crash",
                @"F3\+C",
                @"manual debug crash",
                @"手动触发"),

            new("java-version",
                "Java 版本不对，游戏没能启动",
                "这个 Minecraft 版本需要更高版本的 Java。请安装对应 JDK 后，在版本设置里重新选择 java.exe；" +
                "启动器后续会支持自动下载 Java，当前请先手动安装。",
                CrashActionKind.OpenJavaDownload, "去下载 JDK",
                @"UnsupportedClassVersionError",
                @"class file version \d+",
                @"requires Java \d+",
                @"Java \d+ (or later|version) is required",
                @"unsupported java version",
                @"Java Runtime Environment \(JRE\) version",
                @"has been compiled by a more recent version"),

            new("oom-heap",
                "内存不够，Java 堆溢出了",
                "游戏申请的内存超过了分配上限（OutOfMemoryError）。请到版本设置里把最大内存（-Xmx）调大：" +
                "物理内存 16GB 建议 4096MB，32GB 以上可给 8192MB；整合包模组多时再适当增加，但不要超过物理内存的一半。",
                CrashActionKind.OpenReport, "查看崩溃报告",
                @"OutOfMemoryError",
                @"Java heap space",
                @"GC overhead limit exceeded",
                @"Could not reserve enough space for",
                @"内存不足",
                @"Insufficient memory"),

            new("duplicate-mod",
                "有重复的 Mod，加载器拒绝启动",
                "同一个 Mod 被装了两份（常见于同时放进了不同版本，或 mods 文件夹和整合包自带 mod 重复）。" +
                "请删掉其中一个版本后再启动。",
                CrashActionKind.OpenModsFolder, "打开 mods 文件夹",
                @"DuplicateModsFoundException",
                @"Found a duplicate mod",
                @"duplicate mod",
                @"Duplicate mods",
                @"already exists in the mod list"),

            new("missing-dependency",
                "缺少前置 Mod（依赖没装全）",
                "有 Mod 依赖的前置/库没有安装，或版本不对。请按崩溃报告里列出的 missing 列表补齐对应 Mod；" +
                "如果是整合包，建议用启动器的整合包安装功能重装，避免漏文件。",
                CrashActionKind.OpenModsFolder, "打开 mods 文件夹",
                @"MissingDependenciesException",
                @"Missing or unsupported mandatory dependencies",
                @"requires .* which is missing",
                @"net\.minecraftforge\.fml\.LoadingFailedException",
                @"ModLoadingException",
                @"missing required dependency"),

            new("mod-version-mismatch",
                "Mod 与游戏/加载器版本不匹配",
                "某个 Mod 和当前 Minecraft 或模组加载器（Forge/Fabric/NeoForge）版本对不上，" +
                "常见于升级了游戏版本但 Mod 没换。请把报错里点名的 Mod 换成对应版本。",
                CrashActionKind.OpenModsFolder, "打开 mods 文件夹",
                @"NoSuchMethodError",
                @"NoClassDefFoundError",
                @"IncompatibleClassChangeError",
                @"AbstractMethodError",
                @"requires minecraft \[",
                @"requires fabricloader",
                @"requires forge",
                @"was built for"),

            new("gpu-opengl",
                "显卡驱动或 OpenGL 有问题",
                "游戏没能创建 OpenGL 画面。请先更新显卡驱动（N 卡 / A 卡 / Intel 核显都要更）；" +
                "双显卡笔记本请在系统图形设置里给 javaw.exe 指定独立显卡；仍不行可尝试在版本设置里关闭光影。",
                CrashActionKind.OpenReport, "查看崩溃报告",
                @"Pixel format not accelerated",
                @"Failed to create display",
                @"GLFW error",
                @"OpenGL.*not supported",
                @"No OpenGL context found",
                @"Could not initialize GLX",
                @"org\.lwjgl\.LWJGLException"),

            new("port-in-use",
                "端口被占用了（可能已经开了一个实例）",
                "需要的端口（常见 25565）已被占用，通常是同一个服务端/游戏还在后台运行，或别的程序占了端口。" +
                "请关闭已有实例后重试，或修改 server.properties 里的 server-port。",
                CrashActionKind.OpenReport, "查看日志",
                @"Address already in use",
                @"BindException",
                @"端口被占用"),

            new("file-locked-permission",
                "文件被占用或没有读写权限",
                "游戏文件无法写入：可能是另一个启动器/游戏进程还开着、杀毒软件拦截，或目录在受保护位置。" +
                "请关闭重复的启动器，检查杀软隔离区，并确认游戏目录可写（不要放在 Program Files 里）。",
                CrashActionKind.OpenGameFolder, "打开游戏目录",
                @"AccessDeniedException",
                @"拒绝访问",
                @"另一个程序正在使用此文件",
                @"being used by another process",
                @"Unable to save",
                @"FileSystemException"),

            new("corrupted-file",
                "存档或游戏文件损坏",
                "读取文件时校验失败，可能是上次强退导致存档损坏，或下载的 jar/Mod 不完整。" +
                "若是存档问题，请从备份恢复 level.dat；若是模组/核心文件，建议在版本设置里重新下载对应版本。",
                CrashActionKind.OpenGameFolder, "打开游戏目录",
                @"Failed to read level\.dat",
                @"level\.dat",
                @"Corrupted",
                @"RegionFile",
                @"invalid code lengths set",
                @"invalid LOC header",
                @"ZipException",
                @"EOFException.*zip",
                @"invalid CEN header"),

            new("disk-full",
                "磁盘空间不足",
                "磁盘写满了，游戏无法继续。请清理磁盘空间（至少留出几个 GB）后重试。",
                CrashActionKind.OpenGameFolder, "打开游戏目录",
                @"No space left on device",
                @"磁盘空间不足",
                @"磁盘已满",
                @"not enough space"),

            new("network-download",
                "下载资源时网络中断或连不上源",
                "游戏在下载资源/库文件时网络超时或被重置。请检查网络与代理后重试；" +
                "启动器后续会支持下载源自动回退，当前可尝试切换网络或稍后再试。",
                CrashActionKind.OpenLog, "打开日志看重试地址",
                @"UnknownHostException",
                @"SocketTimeoutException",
                @"Connection reset",
                @"Connection timed out",
                @"failed to download",
                @"下载失败",
                @"SSLHandshakeException"),

            new("native-access-violation",
                "Java 原生层崩溃（多为驱动或内存）",
                "JVM 之外的本地代码崩溃了（退出码 0xC0000005）。如果堆栈里出现 nvoglv64/atio*/igfx 等字样，" +
                "基本是显卡驱动问题，请更新驱动；否则可能是内存不稳或某个原生 Mod/加载器版本有问题。",
                CrashActionKind.OpenReport, "查看崩溃报告",
                @"EXCEPTION_ACCESS_VIOLATION",
                @"0xc0000005",
                @"SIGSEGV",
                @"Problematic frame",
                @"hs_err_pid"),
        };

        private static CrashDiagnosis MatchRules(string text, string? versionName, int? exitCode)
        {
            foreach (var rule in Rules)
            {
                foreach (var pattern in rule.Patterns)
                {
                    if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
                    {
                        var suggestion = rule.Suggestion;

                        // Java 规则：按版本名给出更具体的 JDK 大版本
                        if (rule.Id == "java-version")
                        {
                            var need = GuessRequiredJava(versionName, text);
                            if (need.HasValue)
                                suggestion =
                                    $"这个版本（{versionName ?? "未知版本"}）需要 Java {need} 或更高版本。" +
                                    (need >= 21
                                        ? "请安装 JDK 21（Temurin 21），并在版本设置里选中它的 javaw.exe。"
                                        : "请安装 JDK 17（Temurin 17），并在版本设置里选中它的 javaw.exe。");
                        }

                        return new CrashDiagnosis
                        {
                            Title = rule.Title,
                            Suggestion = suggestion,
                            PrimaryAction = rule.Action,
                            PrimaryButtonText = rule.ButtonText,
                            RuleId = rule.Id
                        };
                    }
                }
            }

            // 退出码兜底：进程确实是非 0 退出，但没匹配到具体规则
            if (exitCode.HasValue && exitCode.Value != 0)
            {
                var code = exitCode.Value;
                var hint = code switch
                {
                    -1073740791 or -1073741819 => "属于 Windows 内存访问违规（0xC0000005），常见于显卡驱动、内存不稳或原生 Mod。",
                    -1073740940 => "属于堆损坏（0xC0000374），常见于原生 Mod 或显卡驱动。",
                    1 => "Java 以退出码 1 结束，通常是 Mod 冲突、缺依赖或参数错误，崩溃报告里有具体原因。",
                    _ => $"Java 进程以退出码 {code} 结束。"
                };

                return new CrashDiagnosis
                {
                    Title = "游戏异常退出，但没匹配到常见原因",
                    Suggestion = hint + "请打开崩溃报告或日志，把最后几十行发给开发者/整合包作者。",
                    PrimaryAction = CrashActionKind.OpenReport,
                    PrimaryButtonText = "打开崩溃报告",
                    RuleId = "exit-" + code
                };
            }

            return new CrashDiagnosis
            {
                Title = "启动失败",
                Suggestion = "没有匹配到常见崩溃类型。请打开日志查看具体错误，或把启动器日志发给开发者。",
                PrimaryAction = CrashActionKind.OpenLog,
                PrimaryButtonText = "打开游戏日志",
                RuleId = "unknown"
            };
        }

        /// <summary>根据 MC 版本名 / class 文件版本号猜需要的 Java 大版本。</summary>
        private static int? GuessRequiredJava(string? versionName, string text)
        {
            // class file major version：52=Java8, 55=11, 61=17, 65=21
            var classMatch = Regex.Match(text, @"class file version\s*(\d+)", RegexOptions.IgnoreCase);
            if (classMatch.Success && int.TryParse(classMatch.Groups[1].Value, out var major))
            {
                return major switch
                {
                    >= 65 => 21,
                    >= 61 => 17,
                    >= 55 => 11,
                    >= 52 => 8,
                    _ => null
                };
            }

            if (!string.IsNullOrWhiteSpace(versionName))
            {
                // 提取类似 1.20.5 / 1.21.1 的版本号
                var vm = Regex.Match(versionName, @"1\.(\d+)(?:\.(\d+))?");
                if (vm.Success && int.TryParse(vm.Groups[1].Value, out var minor))
                {
                    var patch = 0;
                    if (vm.Groups[2].Success)
                        int.TryParse(vm.Groups[2].Value, out patch);

                    if (minor >= 21) return 21;                       // 1.21+
                    if (minor == 20 && patch >= 5) return 21;         // 1.20.5 / 1.20.6
                    if (minor >= 17) return 17;                      // 1.17 ~ 1.20.4
                    return 8;                                        // 更老的版本
                }
            }

            return null;
        }

        /// <summary>从报告/日志里抠出命中关键词的若干行作为“证据”，让结论可信而不是黑盒。</summary>
        private static string ExtractEvidence(string? reportText, string? logText, string ruleId)
        {
            var keywords = ruleId switch
            {
                "java-version" => new[] { "UnsupportedClassVersionError", "class file version", "requires Java", "compiled by a more recent" },
                "oom-heap" => new[] { "OutOfMemoryError", "Java heap space", "GC overhead", "Could not reserve" },
                "duplicate-mod" => new[] { "duplicate mod", "DuplicateMods", "already exists" },
                "missing-dependency" => new[] { "missing", "requires", "Mandatory dependencies", "MissingDependencies" },
                "mod-version-mismatch" => new[] { "NoSuchMethodError", "NoClassDefFoundError", "IncompatibleClassChange", "requires" },
                "gpu-opengl" => new[] { "Pixel format", "GLFW", "OpenGL", "display", "LWJGL" },
                "port-in-use" => new[] { "Address already in use", "BindException" },
                "file-locked-permission" => new[] { "AccessDenied", "拒绝访问", "being used by another process", "Unable to save" },
                "corrupted-file" => new[] { "Corrupted", "ZipException", "invalid", "level.dat", "EOFException" },
                "disk-full" => new[] { "No space left", "磁盘" },
                "network-download" => new[] { "UnknownHost", "SocketTimeout", "Connection reset", "timed out", "failed to download" },
                "native-access-violation" => new[] { "EXCEPTION_ACCESS_VIOLATION", "SIGSEGV", "Problematic frame", "0xc0000005" },
                _ => new[] { "Exception", "Error", "Caused by", "exit code", "退出码" }
            };

            var source = !string.IsNullOrEmpty(reportText) ? reportText : logText;
            if (string.IsNullOrEmpty(source)) return "";

            var lines = source.Replace("\r\n", "\n").Split('\n');
            var picked = new List<string>();

            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.Length > EvidenceLineMaxLength * 3) continue;

                if (keywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase)))
                {
                    // 去掉行首的 at xxx(...) 堆栈缩进噪声，保留异常消息行
                    if (line.StartsWith("at ", StringComparison.Ordinal) &&
                        !keywords.Any(k => k.Contains("at ")))
                        continue;

                    if (line.Length > EvidenceLineMaxLength)
                        line = line[..EvidenceLineMaxLength] + "…";

                    if (!picked.Contains(line))
                        picked.Add(line);

                    if (picked.Count >= MaxEvidenceLines) break;
                }
            }

            return string.Join('\n', picked);
        }

        /// <summary>
        /// 可能的游戏工作目录。开启版本隔离时 gameDir 被改到 versions\&lt;版本名&gt;，
        /// 崩溃报告和日志都在那下面；这里把根目录和常见隔离子目录都列出来。
        /// 只展开一层 versions/* 与 instances/*，不递归存档目录，避免扫盘。
        /// </summary>
        private static IEnumerable<string> EnumerateCandidateDirs(string? mcDir)
        {
            if (string.IsNullOrWhiteSpace(mcDir) || !Directory.Exists(mcDir))
                yield break;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (seen.Add(mcDir))
                yield return mcDir;

            // 版本隔离：gameDir = <mcDir>\versions\<版本名>；第三方启动器常见 instances\<实例名>
            foreach (var sub in new[] { "versions", "instances" })
            {
                var root = Path.Combine(mcDir, sub);
                if (!Directory.Exists(root)) continue;

                string[] children;
                try { children = Directory.GetDirectories(root); }
                catch { continue; }

                foreach (var child in children)
                {
                    if (Directory.Exists(child) && seen.Add(child))
                        yield return child;
                }
            }
        }

        private static string? FindLatestReport(string? mcDir)
        {
            string? best = null;
            DateTime bestTime = DateTime.MinValue;

            foreach (var dir in EnumerateCandidateDirs(mcDir))
            {
                var reportDir = Path.Combine(dir, "crash-reports");
                if (!Directory.Exists(reportDir)) continue;

                string[] files;
                try { files = Directory.GetFiles(reportDir, "*.txt"); }
                catch { continue; }

                foreach (var f in files)
                {
                    DateTime t;
                    try { t = File.GetLastWriteTimeUtc(f); } catch { continue; }
                    if (t > bestTime) { bestTime = t; best = f; }
                }
            }

            return best;
        }

        private static string? FindLatestLog(string? mcDir)
        {
            string? best = null;
            DateTime bestTime = DateTime.MinValue;

            foreach (var dir in EnumerateCandidateDirs(mcDir))
            {
                // 优先当前会话的 latest.log
                var latest = Path.Combine(dir, "logs", "latest.log");
                if (File.Exists(latest))
                {
                    try
                    {
                        var t = File.GetLastWriteTimeUtc(latest);
                        if (t > bestTime) { bestTime = t; best = latest; }
                    }
                    catch { }
                    continue;
                }

                var logsDir = Path.Combine(dir, "logs");
                if (!Directory.Exists(logsDir)) continue;

                string[] files;
                try { files = Directory.GetFiles(logsDir, "*.log"); }
                catch { continue; }

                foreach (var f in files)
                {
                    DateTime t;
                    try { t = File.GetLastWriteTimeUtc(f); } catch { continue; }
                    if (t > bestTime) { bestTime = t; best = f; }
                }
            }

            return best;
        }

        /// <summary>读文件开头 + 结尾两段，中间巨大的堆栈帧不要。</summary>
        private static string ReadHeadAndTail(string? path)
        {
            if (path == null || !File.Exists(path)) return "";
            try
            {
                var fi = new FileInfo(path);
                using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                if (fs.Length <= MaxHeadChars + MaxTailChars)
                {
                    using var sr = new StreamReader(fs, true);
                    return sr.ReadToEnd();
                }

                var head = ReadRange(fs, 0, MaxHeadChars);
                var tailStart = Math.Max(0, fs.Length - MaxTailChars);
                var tail = ReadRange(fs, tailStart, MaxTailChars);
                return head + "\n……（中间内容已省略）……\n" + tail;
            }
            catch
            {
                return "";
            }
        }

        private static string ReadTail(string? path)
        {
            if (path == null || !File.Exists(path)) return "";
            try
            {
                using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var start = Math.Max(0, fs.Length - MaxTailChars);
                return ReadRange(fs, start, MaxTailChars);
            }
            catch
            {
                return "";
            }
        }

        private static string ReadRange(FileStream fs, long offset, int count)
        {
            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[count];
            var read = fs.Read(buffer, 0, count);
            // 跳过可能被截断的多字节字符：UTF8 解码器会用替换字符兜底，不影响关键词匹配
            return Encoding.UTF8.GetString(buffer, 0, read);
        }

        /// <summary>用系统默认关联程序打开文件 / 目录 / URL，全部不抛异常。</summary>
        public static void PerformAction(CrashActionKind action, CrashDiagnosis diag)
        {
            try
            {
                string? target = action switch
                {
                    CrashActionKind.OpenReport => diag.ReportPath,
                    CrashActionKind.OpenLog => diag.LogPath,
                    CrashActionKind.OpenModsFolder =>
                        string.IsNullOrWhiteSpace(diag.GameDir) ? null : Path.Combine(diag.GameDir, "mods"),
                    CrashActionKind.OpenGameFolder => diag.GameDir,
                    CrashActionKind.OpenJavaDownload => "https://adoptium.net/zh-CN/temurin/releases/",
                    _ => null
                };

                if (string.IsNullOrWhiteSpace(target)) return;

                if (action is CrashActionKind.OpenModsFolder or CrashActionKind.OpenGameFolder)
                {
                    if (!Directory.Exists(target)) Directory.CreateDirectory(target);
                }
                else if (action != CrashActionKind.OpenJavaDownload && !File.Exists(target))
                {
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
            }
            catch
            {
                // 打不开就算了，对话框本身已经把结论给用户了
            }
        }
    }
}
