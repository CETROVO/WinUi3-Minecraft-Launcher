using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 全局路径入口：把原来写死的 C: 换成系统盘盘符，目录结构保持 X:\WML\WML（配置）、X:\WML\Java（Java）不变。
    /// 系统盘盘符会记忆在 %LocalAppData%\WML\systemdrive.txt 里，下次直接复用。
    /// </summary>
    public static class AppPaths
    {
        private const string MemoryFileFolder = "WML";
        private const string MemoryFileName = "systemdrive.txt";

        // 老版本目录，仅用于「迁移配置」和「兼容扫描」
        internal const string LegacyConfigDir = @"C:\WML\WML";
        internal const string LegacyJavaDir = @"C:\WML\Java";

        private static readonly object Lock = new();
        private static string? _systemDrive;

        /// <summary>系统盘盘符，形如 "C:"（带冒号，不带反斜杠）。</summary>
        public static string SystemDrive
        {
            get
            {
                lock (Lock)
                {
                    if (string.IsNullOrEmpty(_systemDrive))
                        _systemDrive = ResolveSystemDrive();
                    return _systemDrive;
                }
            }
        }

        // 目录结构跟以前一模一样，只是把写死的 C: 换成系统盘盘符
        public static string Root => SystemDrive + @"\WML";                        // X:\WML
        public static string ConfigDir => Path.Combine(Root, "WML");               // X:\WML\WML
        public static string ConfigPath => Path.Combine(ConfigDir, "Config.ini");
        public static string StatePath => Path.Combine(ConfigDir, "Config.json");
        public static string JavaDir => Path.Combine(Root, "Java");                // X:\WML\Java
        public static string BackgroundPath => Path.Combine(ConfigDir, "background.jpg");
        public static string DefaultMinecraftDir => Path.Combine(Root, ".minecraft");   // X:\WML\.minecraft

        public static string LegacyConfigDirPath => LegacyConfigDir;
        public static string LegacyJavaDirPath => LegacyJavaDir;
        public static string LegacyBackgroundPath => Path.Combine(LegacyConfigDir, "background.jpg");

        /// <summary>
        /// 系统盘不是 C 盘时：把老位置 C:\WML\WML 下的配置/背景图复制到新盘符再读取。
        /// 系统盘本来就是 C 盘 —— 新老位置相同，直接返回，不做任何多余操作。
        /// 复制是幂等的：目标已存在就跳过，不会覆盖你在新位置里改过的内容。
        /// </summary>
        public static void MigrateLegacy()
        {
            try
            {
                // 系统盘就是 C：ConfigDir 与老目录完全相同，直接读，不搬
                if (string.Equals(Path.GetFullPath(ConfigDir), Path.GetFullPath(LegacyConfigDir), StringComparison.OrdinalIgnoreCase))
                    return;

                if (!Directory.Exists(LegacyConfigDir))
                    return;

                // 新位置已经有配置了，说明之前搬过/已经在用，不再动它
                if (File.Exists(ConfigPath))
                {
                    FixLegacyPathsInConfig();
                    return;
                }

                Directory.CreateDirectory(ConfigDir);

                foreach (var name in new[] { "Config.ini", "Config.json", "background.jpg" })
                {
                    var src = Path.Combine(LegacyConfigDir, name);
                    if (!File.Exists(src)) continue;

                    var dst = Path.Combine(ConfigDir, name);
                    if (!File.Exists(dst)) File.Copy(src, dst, false);
                }

                // 配置里记着的背景图还是老 C 盘路径，顺手改到新位置，否则换盘后背景会丢
                FixLegacyPathsInConfig();
            }
            catch { }
        }

        /// <summary>把 Config.ini 里残留的 C:\WML\WML 路径替换成当前新位置。</summary>
        private static void FixLegacyPathsInConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return;

                var lines = File.ReadAllLines(ConfigPath);
                bool changed = false;

                for (int i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].Contains(LegacyConfigDir, StringComparison.OrdinalIgnoreCase)) continue;

                    lines[i] = lines[i].Replace(LegacyConfigDir, ConfigDir, StringComparison.OrdinalIgnoreCase);
                    changed = true;
                }

                if (changed) File.WriteAllLines(ConfigPath, lines);
            }
            catch { }
        }

        private static string ResolveSystemDrive()
        {
            var saved = ReadSavedDrive();
            string? envDrive = null;
            string? winDrive = null;

            try { envDrive = Normalize(Environment.GetEnvironmentVariable("SystemDrive")); } catch { }
            try
            {
                var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(winDir)) winDrive = Normalize(Path.GetPathRoot(winDir));
            }
            catch { }

            // 记忆的盘符里确实装着 Windows（真的是系统盘），就继续用它，保证路径不飘
            if (IsValidDrive(saved) && HasWindowsFolder(saved!))
                return Remember(saved!);

            // 否则重新判定：环境变量 → Windows 目录 → 记忆 → C:
            foreach (var d in new[] { envDrive, winDrive, saved, "C:" })
            {
                if (IsValidDrive(d))
                    return Remember(d!);
            }

            return Remember("C:");
        }

        private static string Remember(string drive)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), MemoryFileFolder);
                Directory.CreateDirectory(dir);

                var file = Path.Combine(dir, MemoryFileName);
                var old = File.Exists(file) ? File.ReadAllText(file).Trim() : "";
                if (!string.Equals(old, drive, StringComparison.OrdinalIgnoreCase))
                    File.WriteAllText(file, drive);
            }
            catch { }
            return drive;
        }

        private static string? ReadSavedDrive()
        {
            try
            {
                var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), MemoryFileFolder, MemoryFileName);
                if (!File.Exists(file)) return null;

                var txt = File.ReadAllText(file).Trim();
                return txt.Length == 0 ? null : Normalize(txt);
            }
            catch { return null; }
        }

        /// <summary>把 "c:\" / "C:/" / "c:" 统一成 "C:"；不合法返回 null。</summary>
        private static string? Normalize(string? drive)
        {
            if (string.IsNullOrWhiteSpace(drive)) return null;

            var d = drive.Trim().Trim('"');
            if (d.Length >= 1 && d.Contains(':'))
            {
                var letter = d[0];
                if (char.IsLetter(letter)) return char.ToUpperInvariant(letter) + ":";
            }

            // "Windows" 这种相对路径不管，直接判废
            return null;
        }

        private static bool IsValidDrive(string? drive)
        {
            if (string.IsNullOrEmpty(drive) || drive.Length != 2 || drive[1] != ':' || !char.IsLetter(drive[0]))
                return false;

            try { return Directory.Exists(drive + @"\"); }
            catch { return false; }
        }

        private static bool HasWindowsFolder(string drive)
        {
            try { return Directory.Exists(drive + @"\Windows"); }
            catch { return false; }
        }
    }

    /// <summary>
    /// 藏在注册表里的功能开关：HKLM\SOFTWARE\WML，值类型 REG_DWORD。
    /// 统一语义（所有 Disable* 开关都一样）：0 = 禁用隐藏（功能正常出现），1 = 启用隐藏（该功能被藏掉）；不写 / 读不到按 0 处理。
    /// 这些开关只用于内测 / 开发，界面上不暴露任何入口。
    /// </summary>
    public static class FeatureFlags
    {
        public const string RegistryPath = @"SOFTWARE\WML";

        /// <summary>1 = 启用新版「更多」页：左侧导航 + 百宝箱（开发调试用）。</summary>
        public static bool DisableNewMorePage => Read("DisableNewMorePage");

        /// <summary>1 = 隐藏「离线皮肤」：设置里不出现这个分类，启动时也不套离线皮肤；0 = 正常出现。</summary>
        public static bool DisableOfflineSkin => Read("DisableOfflineSkin");

        /// <summary>读一个 DWORD 开关，只有明确等于 1 才算启用。</summary>
        public static bool Read(string valueName)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryPath);
                if (key == null) return false;

                var raw = key.GetValue(valueName);
                if (raw == null) return false;

                return raw switch
                {
                    int i => i == 1,
                    long l => l == 1,
                    string str => int.TryParse(str, out var n) && n == 1,
                    _ => false
                };
            }
            catch { return false; }
        }

        /// <summary>给百宝箱看的开关快照。</summary>
        public static string Snapshot()
        {
            return $"DisableNewMorePage = {Bool(DisableNewMorePage)}\n" +
                   $"DisableOfflineSkin = {Bool(DisableOfflineSkin)}";
        }

        private static string Bool(bool v) => v ? "1（启用）" : "0（禁用）";
    }

    public static class ConfigService
    {
        private static readonly string ConfigDir = AppPaths.ConfigDir;
        private static readonly string ConfigPath = AppPaths.ConfigPath;
        private static readonly string StatePath = AppPaths.StatePath;

        static ConfigService()
        {
            // 系统盘可能不是 C 盘：先把老位置的配置搬过来
            AppPaths.MigrateLegacy();
        }

        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        public static AppConfig Load()
        {
            var config = new AppConfig();
            if (!File.Exists(ConfigPath)) return config;

            try
            {
                var lines = File.ReadAllLines(ConfigPath);
                foreach (var line in lines)
                {
                    var l = line.Trim();
                    if (string.IsNullOrEmpty(l) || l.StartsWith("[") || !l.Contains('=')) continue;

                    var parts = l.Split('=', 2);
                    var key = parts[0].Trim();
                    var val = parts[1].Trim();

                    switch (key)
                    {
                        case "LauncherSystemUpdate": config.LauncherSystemUpdate = string.IsNullOrEmpty(val) ? 1 : (val == ":1" ? 1 : 2); break;
                        case "LauncherSystemPosts": config.LauncherSystemPosts = string.IsNullOrEmpty(val) ? 2 : (val == ":1" ? 1 : 2); break;
                        case "UpdateChannel": config.UpdateChannel = int.Parse(val); break;

                        case "Folders": config.Folders = JsonSerializer.Deserialize<List<FolderEntry>>(val) ?? new(); break;
                        case "ActiveFolderPath": config.ActiveFolderPath = val; break;
                        case "ActiveVersionName": config.ActiveVersionName = val; break;
                        case "IsolationMode": config.IsolationMode = int.Parse(val); break;
                        case "LauncherVisibility": config.LauncherVisibility = int.Parse(val); break;
                        case "ProcessPriority": config.ProcessPriority = int.Parse(val); break;
                        case "WindowSize": config.WindowSize = int.Parse(val); break;
                        case "AutoMemory": config.AutoMemory = bool.Parse(val); break;
                        case "MaxRamMb": config.MaxRamMb = int.Parse(val); break;
                        case "JvmArgs": config.JvmArgs = val; break;
                        case "GameArgs": config.GameArgs = val; break;
                        case "PreLaunchCommand": config.PreLaunchCommand = val; break;
                        case "JavaPath": config.JavaPath = string.IsNullOrEmpty(val) ? null : val; break;
                        case "MemoryAlgorithm": config.MemoryAlgorithm = int.Parse(val); break;
                        case "DisableJavaLaunchWrapper": config.DisableJavaLaunchWrapper = bool.Parse(val); break;
                        case "DisableLWJGLUnsafeAgent": config.DisableLWJGLUnsafeAgent = bool.Parse(val); break;
                        case "UseHighPerformanceGpu": config.UseHighPerformanceGpu = bool.Parse(val); break;
                        case "FileDownloadSource": config.FileDownloadSource = int.Parse(val); break;
                        case "VersionListSource": config.VersionListSource = int.Parse(val); break;
                        case "CommunitySource": config.CommunitySource = int.Parse(val); break;
                        case "FileNameFormat": config.FileNameFormat = int.Parse(val); break;
                        case "ModManageStyle": config.ModManageStyle = int.Parse(val); break;
                        case "ResourceFilterVersion": config.ResourceFilterVersion = string.IsNullOrEmpty(val) ? "全部版本" : val; break;
                        case "ResourceFilterLoader": config.ResourceFilterLoader = string.IsNullOrEmpty(val) ? "全部" : val; break;
                        case "ResourceFilterSort": config.ResourceFilterSort = int.TryParse(val, out var rfs) ? rfs : 0; break;
                        case "ShowReleaseUpdate": config.ShowReleaseUpdate = bool.Parse(val); break;
                        case "ShowSnapshotUpdate": config.ShowSnapshotUpdate = bool.Parse(val); break;
                        case "AutoSetChinese": config.AutoSetChinese = bool.Parse(val); break;
                        case "CacheFolder": config.CacheFolder = val; break;
                        case "AllowAnonData": config.AllowAnonData = bool.Parse(val); break;
                        case "EulaAccepted": config.EulaAccepted = bool.Parse(val); break;
                        case "ExperimentalMsAuth": config.ExperimentalMsAuth = bool.Parse(val); break;
                        case "OfflineSkinPath": config.OfflineSkinPath = val; break;
                        case "OfflineSkinSlim": config.OfflineSkinSlim = bool.Parse(val); break;
                        case "AppTheme": config.AppTheme = int.TryParse(val, out var appTheme) ? Math.Clamp(appTheme, 0, 2) : 0; break;
                        case "ThemeColorIndex": config.ThemeColorIndex = int.Parse(val); break;
                        case "UiMode": config.UiMode = int.TryParse(val, out var uiMode) ? Math.Clamp(uiMode, 0, 1) : 0; break;
                        case "BackgroundImagePath": config.BackgroundImagePath = val; break;
                        case "BackgroundImageOpacity": config.BackgroundImageOpacity = double.Parse(val); break;
                        case "AccountType": config.AccountType = Enum.Parse<AccountType>(val); break;
                        case "AccountUsername": config.AccountUsername = val; break;
                        case "AccountUuid": config.AccountUuid = val; break;
                        case "AccountAccessToken": config.AccountAccessToken = val; break;
                        case "AccountAuthServerUrl": config.AccountAuthServerUrl = val; break;
                        case "AccountRefreshToken": config.AccountRefreshToken = val; break;

                        // 多账户：整份列表压成一行 JSON（值里允许出现 = 和逗号，Split('=',2) 不会破）
                        case "Accounts":
                            try { config.Accounts = JsonSerializer.Deserialize<List<AccountEntry>>(val) ?? new(); }
                            catch { config.Accounts = new(); }
                            break;
                        case "ActiveAccountId": config.ActiveAccountId = val; break;
                    }
                }
            }
            catch { }

            EnsureDefaultMinecraft(config);
            return config;
        }

        /// <summary>
        /// 一个 .minecraft 都没有的时候，自己在 系统盘\WML\.minecraft 建一个并登记进去，
        /// 免得第一次打开启动器满屏红字让人无从下手。
        /// </summary>
        public static void EnsureDefaultMinecraft(AppConfig config)
        {
            try
            {
                if (config.Folders != null && config.Folders.Count > 0) return;

                Directory.CreateDirectory(AppPaths.DefaultMinecraftDir);
                Directory.CreateDirectory(Path.Combine(AppPaths.DefaultMinecraftDir, "versions"));

                config.Folders ??= new();
                config.Folders.Add(new FolderEntry
                {
                    Path = AppPaths.DefaultMinecraftDir,
                    DisplayName = ".minecraft"
                });

                if (string.IsNullOrEmpty(config.ActiveFolderPath))
                    config.ActiveFolderPath = AppPaths.DefaultMinecraftDir;

                Save(config);
            }
            catch
            {
                // 建不了就算了，界面那边会提示手动添加
            }
        }

        /// <summary>配置写盘的互斥锁：定时自动保存和各页面保存可能同时触发。</summary>
        private static readonly object SaveGate = new();

        public static void Save(AppConfig config)
        {
          lock (SaveGate)
          {
            try
            {
                Directory.CreateDirectory(ConfigDir);

                var lines = new List<string>
                {
                    "[Launcher]",
                    $"LauncherSystemUpdate={(config.LauncherSystemUpdate == 1 ? ":1" : ":2")}",
                    $"LauncherSystemPosts={(config.LauncherSystemPosts == 1 ? ":1" : ":2")}",
                    $"UpdateChannel={config.UpdateChannel}",
                    "",
                    "[Settings]",
                    $"Folders={JsonSerializer.Serialize(config.Folders)}",
                    $"ActiveFolderPath={config.ActiveFolderPath}",
                    $"ActiveVersionName={config.ActiveVersionName}",
                    $"IsolationMode={config.IsolationMode}",
                    $"LauncherVisibility={config.LauncherVisibility}",
                    $"ProcessPriority={config.ProcessPriority}",
                    $"WindowSize={config.WindowSize}",
                    $"AutoMemory={config.AutoMemory}",
                    $"MaxRamMb={config.MaxRamMb}",
                    $"JvmArgs={config.JvmArgs}",
                    $"GameArgs={config.GameArgs}",
                    $"PreLaunchCommand={config.PreLaunchCommand}",
                    $"JavaPath={config.JavaPath}",
                    $"MemoryAlgorithm={config.MemoryAlgorithm}",
                    $"DisableJavaLaunchWrapper={config.DisableJavaLaunchWrapper}",
                    $"DisableLWJGLUnsafeAgent={config.DisableLWJGLUnsafeAgent}",
                    $"UseHighPerformanceGpu={config.UseHighPerformanceGpu}",
                    $"FileDownloadSource={config.FileDownloadSource}",
                    $"VersionListSource={config.VersionListSource}",
                    $"CommunitySource={config.CommunitySource}",
                    $"FileNameFormat={config.FileNameFormat}",
                    $"ModManageStyle={config.ModManageStyle}",
                    $"ResourceFilterVersion={config.ResourceFilterVersion}",
                    $"ResourceFilterLoader={config.ResourceFilterLoader}",
                    $"ResourceFilterSort={config.ResourceFilterSort}",
                    $"ShowReleaseUpdate={config.ShowReleaseUpdate}",
                    $"ShowSnapshotUpdate={config.ShowSnapshotUpdate}",
                    $"AutoSetChinese={config.AutoSetChinese}",
                    $"CacheFolder={config.CacheFolder}",
                    $"AllowAnonData={config.AllowAnonData}",
                    $"EulaAccepted={config.EulaAccepted}",
                    $"ExperimentalMsAuth={config.ExperimentalMsAuth}",
                    $"OfflineSkinPath={config.OfflineSkinPath}",
                    $"OfflineSkinSlim={config.OfflineSkinSlim}",
                    $"AppTheme={config.AppTheme}",
                    $"ThemeColorIndex={config.ThemeColorIndex}",
                    $"UiMode={config.UiMode}",
                    $"BackgroundImagePath={config.BackgroundImagePath}",
                    $"BackgroundImageOpacity={config.BackgroundImageOpacity}",
                    "",
                    "[Account]",
                    $"AccountType={config.AccountType}",
                    $"AccountUsername={config.AccountUsername}",
                    $"AccountUuid={config.AccountUuid}",
                    $"AccountAccessToken={config.AccountAccessToken}",
                    $"AccountAuthServerUrl={config.AccountAuthServerUrl}",
                    $"AccountRefreshToken={config.AccountRefreshToken}",
                    $"Accounts={JsonSerializer.Serialize(config.Accounts)}",
                    $"ActiveAccountId={config.ActiveAccountId}"
                };

                // 原子写：先落临时文件再整体替换，写到一半崩溃也不会留下半截配置
                var tmp = ConfigPath + ".tmp";
                File.WriteAllLines(tmp, lines);
                File.Move(tmp, ConfigPath, true);
            }
            catch { }
          }
        }

        public static AppState LoadState()
        {
            try
            {
                if (!File.Exists(StatePath)) return new AppState();
                var json = File.ReadAllText(StatePath);
                var state = JsonSerializer.Deserialize<AppState>(json, JsonOpts) ?? new AppState();

                // 🚨 窗口位置不再恢复，强制归零
                state.WindowX = 0;
                state.WindowY = 0;

                return state;
            }
            catch
            {
                return new AppState();
            }
        }

        public static void SaveState(AppState state)
        {
          lock (SaveGate)
          {
            try
            {
                Directory.CreateDirectory(ConfigDir);

                // 🚨 窗口位置不再持久化
                state.WindowX = 0;
                state.WindowY = 0;

                var json = JsonSerializer.Serialize(state, JsonOpts);

                var tmp = StatePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, StatePath, true);
            }
            catch { }
          }
        }
    }
}