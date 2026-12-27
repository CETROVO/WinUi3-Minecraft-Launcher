using CmlLib.Core.Auth;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace WinUi3_Minecraft_Launcher
{
    // ======================= AccountService =======================
    /// <summary>
    /// 当前账户信息。任何字段变化都会触发 PropertyChanged，
    /// MainWindow 靠它刷新左下角头像和名字。
    /// </summary>
    public class AccountInfo : INotifyPropertyChanged
    {
        private AccountType _type = AccountType.Offline;
        private string _username = "Steve";
        private string _uuid = "";
        private string _accessToken = "";
        private string _authServerUrl = "";

        public AccountType Type
        {
            get => _type;
            set { if (_type != value) { _type = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsOnline)); } }
        }

        public string Username
        {
            get => _username;
            set { if (_username != value) { _username = value ?? ""; OnPropertyChanged(); } }
        }

        public string Uuid
        {
            get => _uuid;
            set { if (_uuid != value) { _uuid = value ?? ""; OnPropertyChanged(); } }
        }

        public string AccessToken
        {
            get => _accessToken;
            set { if (_accessToken != value) { _accessToken = value ?? ""; OnPropertyChanged(); } }
        }

        public string AuthServerUrl
        {
            get => _authServerUrl;
            set { if (_authServerUrl != value) { _authServerUrl = value ?? ""; OnPropertyChanged(); } }
        }

        public bool IsOnline => Type != AccountType.Offline;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public static class AccountService
    {
        public static AccountInfo Current { get; } = new AccountInfo();

        // ===== 多账户入口（0.2.3-alpha.3 起）=====
        // Current 仍然是运行时唯一真相，所有老代码照旧读它；
        // 这些方法只是让它和 AccountStore 里的列表保持同步。

        /// <summary>账户列表（按最近使用倒序），界面直接绑它。</summary>
        public static System.Collections.ObjectModel.ObservableCollection<AccountEntry> Accounts => AccountStore.Accounts;

        /// <summary>当前激活的账户条目，可能为 null（列表还没装载时）。</summary>
        public static AccountEntry? ActiveEntry => AccountStore.Active;

        /// <summary>切到指定账户：更新指针、把凭据灌进 Current、落盘。</summary>
        public static bool SwitchTo(string id)
        {
            if (!AccountStore.SetActive(id)) return false;
            AccountStore.Persist();
            return true;
        }

        /// <summary>把 Current 的现状（含刷新后的令牌）写回条目并落盘。</summary>
        public static void CommitCurrent(string? refreshToken = null)
        {
            AccountStore.SyncFromCurrent(refreshToken);
            AccountStore.Persist();
        }

        public static string GetTypeDisplayName()
        {
            return Current.Type switch
            {
                AccountType.Microsoft => "正版验证",
                AccountType.ThirdParty => "第三方认证",
                _ => "离线账户"
            };
        }

        /// <summary>换成离线账户，并把在线凭据清干净（避免下次启动拿旧 token 去请求）。</summary>
        public static void SwitchToOffline(string username)
        {
            Current.Type = AccountType.Offline;
            Current.Username = string.IsNullOrWhiteSpace(username) ? "Steve" : username.Trim();
            Current.Uuid = "";
            Current.AccessToken = "";
            Current.AuthServerUrl = "";
        }

        /// <summary>离线 UUID（Java 的 UUID.nameUUIDFromBytes("OfflinePlayer:xxx")，MD5 + 版本位）。</summary>
        public static string GetOfflineUuid(string username)
        {
            using var md5 = System.Security.Cryptography.MD5.Create();
            var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
            hash[6] = (byte)((hash[6] & 0x0F) | 0x30); // version 3
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // IETF variant
            var sb = new System.Text.StringBuilder(36);
            for (int i = 0; i < 16; i++)
            {
                if (i == 4 || i == 6 || i == 8 || i == 10) sb.Append('-');
                sb.Append(hash[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }

    // ======================= ThirdPartyAuthService =======================
    public class ThirdPartyProfile
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }

    /// <summary>
    /// authlib-injector（Blessing Skin / LittleSkin 等皮肤站）的 Yggdrasil 认证。
    /// 流程：authenticate ->（角色多于一个时）refresh 选定角色 -> 拿 accessToken。
    /// </summary>
    public static class ThirdPartyAuthService
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        private static string BaseUrl(string apiRoot)
        {
            var root = (apiRoot ?? "").Trim().TrimEnd('/');
            if (root.EndsWith("/authserver", StringComparison.OrdinalIgnoreCase))
                root = root.Substring(0, root.Length - "/authserver".Length).TrimEnd('/');
            return root + "/authserver";
        }

        /// <summary>
        /// 登录。若该账号下只有一个角色，result 里就带着完整信息；
        /// 若多个角色，result 只带 accessToken/clientToken，profiles 交给界面选择。
        /// </summary>
        public static async Task<(MicrosoftAuthResult? result, List<ThirdPartyProfile> profiles)> LoginAsync(
            string apiRoot, string email, string password, Action<string> log)
        {
            log?.Invoke($"[ThirdParty] 登录 {email} @ {BaseUrl(apiRoot)}");

            var payload = new Dictionary<string, object>
            {
                ["agent"] = new Dictionary<string, object> { ["name"] = "Minecraft", ["version"] = 1 },
                ["username"] = email,
                ["password"] = password,
                ["requestUser"] = true
            };

            var json = await PostJsonAsync($"{BaseUrl(apiRoot)}/authenticate", payload);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var accessToken = root.TryGetProperty("accessToken", out var at) ? at.GetString() ?? "" : "";
            var clientToken = root.TryGetProperty("clientToken", out var ct) ? ct.GetString() ?? "" : "";

            if (string.IsNullOrEmpty(accessToken))
                throw new Exception("认证服务器没有返回 accessToken。");

            var profiles = new List<ThirdPartyProfile>();
            if (root.TryGetProperty("availableProfiles", out var ap) && ap.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in ap.EnumerateArray())
                {
                    profiles.Add(new ThirdPartyProfile
                    {
                        Id = p.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                        Name = p.TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""
                    });
                }
            }

            if (root.TryGetProperty("selectedProfile", out var sp) && sp.ValueKind == JsonValueKind.Object)
            {
                return (new MicrosoftAuthResult
                {
                    Username = sp.TryGetProperty("name", out var n) ? n.GetString() ?? "" : email,
                    Uuid = sp.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "",
                    AccessToken = accessToken,
                    ClientToken = clientToken
                }, profiles);
            }

            return (new MicrosoftAuthResult
            {
                Username = "",
                Uuid = "",
                AccessToken = accessToken,
                ClientToken = clientToken
            }, profiles);
        }

        /// <summary>选定角色：Yggdrasil 的 refresh 带上 selectedProfile。</summary>
        public static async Task<MicrosoftAuthResult> SelectProfileAsync(
            string apiRoot, string accessToken, string clientToken, string profileId, string profileName, Action<string> log)
        {
            log?.Invoke($"[ThirdParty] 选择角色 {profileName}");

            var payload = new Dictionary<string, object>
            {
                ["accessToken"] = accessToken,
                ["clientToken"] = clientToken,
                ["selectedProfile"] = new Dictionary<string, object> { ["id"] = profileId, ["name"] = profileName },
                ["requestUser"] = true
            };

            var json = await PostJsonAsync($"{BaseUrl(apiRoot)}/refresh", payload);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var newToken = root.TryGetProperty("accessToken", out var at) ? at.GetString() ?? accessToken : accessToken;
            var newClient = root.TryGetProperty("clientToken", out var ct) ? ct.GetString() ?? clientToken : clientToken;

            return new MicrosoftAuthResult
            {
                Username = profileName,
                Uuid = profileId,
                AccessToken = newToken,
                ClientToken = newClient
            };
        }

        /// <summary>accessToken 过期后刷新（启动失败提示 Invalid session 时可以先试这个）。</summary>
        public static async Task<MicrosoftAuthResult> RefreshAsync(
            string apiRoot, string accessToken, string clientToken, Action<string> log)
        {
            var payload = new Dictionary<string, object>
            {
                ["accessToken"] = accessToken,
                ["clientToken"] = clientToken,
                ["requestUser"] = true
            };

            var json = await PostJsonAsync($"{BaseUrl(apiRoot)}/refresh", payload);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var newToken = root.TryGetProperty("accessToken", out var at) ? at.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(newToken)) throw new Exception("刷新后 accessToken 为空。");

            return new MicrosoftAuthResult
            {
                Username = GetSelectedProfileName(root, ""),
                Uuid = "",
                AccessToken = newToken,
                ClientToken = root.TryGetProperty("clientToken", out var ct) ? ct.GetString() ?? clientToken : clientToken
            };
        }

        private static string GetSelectedProfileName(JsonElement root, string fallback)
        {
            if (root.TryGetProperty("selectedProfile", out var sp) && sp.ValueKind == JsonValueKind.Object &&
                sp.TryGetProperty("name", out var n))
                return n.GetString() ?? fallback;
            return fallback;
        }

        public static async Task<bool> ValidateAsync(string apiRoot, string accessToken, string clientToken)
        {
            try
            {
                var payload = new Dictionary<string, object>
                {
                    ["accessToken"] = accessToken,
                    ["clientToken"] = clientToken
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl(apiRoot)}/validate")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                using var resp = await Http.SendAsync(req);
                return resp.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        private static async Task<string> PostJsonAsync(string url, object payload)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var resp = await Http.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception(DescribeError(body, (int)resp.StatusCode));

            return body;
        }

        private static string DescribeError(string body, int statusCode)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var error = root.TryGetProperty("error", out var e) ? e.GetString() : null;
                var message = root.TryGetProperty("errorMessage", out var m) ? m.GetString() : null;

                return error switch
                {
                    "ForbiddenOperationException" when message?.Contains("Invalid credentials") == true
                        => "账号或密码错误（皮肤站要求用邮箱登录）。",
                    "ForbiddenOperationException" => $"登录被拒绝：{message}",
                    "IllegalArgumentException" => "请求参数不合法，请检查认证服务器地址。",
                    _ => $"认证失败（HTTP {statusCode}）：{message ?? body}"
                };
            }
            catch { }

            return $"认证失败（HTTP {statusCode}）：{body}";
        }
    }

    // ======================= LauncherState =======================
    /// <summary>
    /// 运行期全局状态。只在内存里活着，落盘一律走 ConfigService。
    /// 之前 MainWindow / Page1 / Page3 都在用这些字段，但一直没有定义。
    /// </summary>
    public static class LauncherState
    {
        public static string? JavaPath { get; set; }

        public static int MaxRamMb { get; set; } = 4096;

        public static bool AutoMemory { get; set; } = true;

        public static bool VersionIsolation { get; set; } = true;

        public static bool AutoIsolation { get; set; } = true;

        public static string? CurrentVersionName { get; set; }

        public static string? CurrentMinecraftPath { get; set; }

        /// <summary>文件下载源（0 官方优先 / 1 镜像优先 / 2 仅官方 / 3 仅镜像）</summary>
        public static int FileDownloadSource { get; set; }

        /// <summary>版本清单源（同上四档）</summary>
        public static int VersionListSource { get; set; }

        /// <summary>已下载待安装的更新包，关闭启动器时拉起</summary>
        public static string? PendingUpdatePath { get; set; }

        /// <summary>
        /// 真正传给 JVM 的内存。开启自动内存时按当前物理内存实时算，
        /// 否则用设置里滑块的数值。这是 Page3「自动」能生效的关键。
        /// </summary>
        public static int GetEffectiveRamMb()
        {
            if (!AutoMemory)
                return Math.Max(1024, MaxRamMb);

            return MemoryAllocator.GetRecommendedRamMb();
        }

        public static void Reset()
        {
            JavaPath = null;
            MaxRamMb = 4096;
            AutoMemory = true;
            VersionIsolation = true;
            AutoIsolation = true;
            CurrentVersionName = null;
            CurrentMinecraftPath = null;
            PendingUpdatePath = null;
        }
    }

    // ======================= JavaFinder =======================
    /// <summary>
    /// 找 Java、读 Java 大版本号。
    /// 优先读 JDK 目录下的 release 文件（不启动进程，秒出结果），失败才去跑 java -version。
    /// </summary>
    public static class JavaFinder
    {
        private static readonly Dictionary<string, int> VersionCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new();

        private static List<string>? _cachedList;
        private static DateTime _cachedAt = DateTime.MinValue;
        private static string _cachedStamp = "";

        /// <summary>
        /// 手动作废缓存。刚装完 Java / 改过 Java 目录后必须调用一次，
        /// 否则 5 分钟缓存期内会一直报「找不到 Java」。
        /// </summary>
        public static void InvalidateCache()
        {
            lock (Sync)
            {
                _cachedList = null;
                _cachedAt = DateTime.MinValue;
                _cachedStamp = "";
            }
        }

        /// <summary>
        /// JavaDir 的「指纹」：目录本身 + 最近写入时间 + 一级子项数量。
        /// 新解压一个 JDK 进去，父目录的 LastWriteTime 会变，指纹一变就自动作废缓存。
        /// </summary>
        private static string JavaDirStamp()
        {
            try
            {
                var dir = AppPaths.JavaDir;
                if (!Directory.Exists(dir)) return "missing:" + dir;
                var info = new DirectoryInfo(dir);
                int n = info.GetDirectories().Length + info.GetFiles().Length;
                return $"{dir}|{info.LastWriteTimeUtc.Ticks}|{n}";
            }
            catch { return "error"; }
        }

        // ===== 扫描根目录：各家 JDK 的默认安装位置 + 其他盘上的常见目录 =====
        private static IEnumerable<string> CandidateRoots()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

            // 启动器自己下载的 Java（跟着系统盘走）
            yield return AppPaths.JavaDir;

            // 老版本固定放在 C:\WML\Java，系统盘不是 C 盘时也要能认出来
            if (!string.Equals(AppPaths.LegacyJavaDirPath, AppPaths.JavaDir, StringComparison.OrdinalIgnoreCase))
                yield return AppPaths.LegacyJavaDirPath;

            foreach (var pf in new[] { AppPaths.SystemDrive + @"\Program Files", AppPaths.SystemDrive + @"\Program Files (x86)" })
            {
                yield return Path.Combine(pf, "Java");
                yield return Path.Combine(pf, "Eclipse Adoptium");
                yield return Path.Combine(pf, "Eclipse Foundation");
                yield return Path.Combine(pf, "Microsoft");
                yield return Path.Combine(pf, "Microsoft", "jdk");
                yield return Path.Combine(pf, "Zulu");
                yield return Path.Combine(pf, "BellSoft");
                yield return Path.Combine(pf, "Amazon Corretto");
                yield return Path.Combine(pf, "Semeru");
                yield return Path.Combine(pf, "RedHat");
                yield return Path.Combine(pf, "JetBrains");
                yield return Path.Combine(pf, "Common Files", "Oracle", "Java");
            }

            yield return Path.Combine(programData, "Oracle", "Java");
            yield return Path.Combine(localApp, "Programs");
            yield return Path.Combine(localApp, "Programs", "Eclipse Adoptium");
            yield return Path.Combine(home, ".jdks");
            yield return Path.Combine(home, ".gradle", "jdks");
            yield return Path.Combine(home, "scoop", "apps");
            yield return Path.Combine(programData, "chocolatey", "lib");

            // 其他盘（D/E/F…）上最常见的 Java 目录
            foreach (var drive in FixedDrives())
            {
                if (drive.StartsWith("C:", StringComparison.OrdinalIgnoreCase)) continue;

                yield return drive + "Java";
                yield return drive + "jdk";
                yield return drive + @"Program Files\Java";
                yield return drive + @"Program Files\Eclipse Adoptium";
                yield return drive + @"Program Files (x86)\Java";
                yield return drive + @"Program Files\Microsoft";
                yield return drive + "Dev";
                yield return drive + "Development";
                yield return drive + "Tools";
            }
        }

        private static IEnumerable<string> FixedDrives()
        {
            string[] names;
            try
            {
                names = DriveInfo.GetDrives()
                    .Where(d => d.DriveType == DriveType.Fixed)
                    .Select(d => d.Name)
                    .ToArray();
            }
            catch
            {
                names = Array.Empty<string>();
            }

            foreach (var n in names)
                yield return n;
        }

        /// <summary>.minecraft\runtime：官方运行库、PCL2/HMCL 自带的 JRE 都在这里</summary>
        private static IEnumerable<string> MinecraftRuntimeRoots()
        {
            var list = new List<string>();

            try
            {
                var cfg = ConfigService.Load();
                if (!string.IsNullOrWhiteSpace(cfg.ActiveFolderPath))
                    list.Add(Path.Combine(cfg.ActiveFolderPath!, "runtime"));

                foreach (var f in cfg.Folders)
                    if (!string.IsNullOrWhiteSpace(f.Path))
                        list.Add(Path.Combine(f.Path, "runtime"));
            }
            catch { }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            list.Add(Path.Combine(home, ".minecraft", "runtime"));
            list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "runtime"));

            foreach (var c in list)
                if (Directory.Exists(c)) yield return c;
        }

        /// <summary>从注册表捞 JavaHome：Oracle / Adoptium / Microsoft / Azul / Corretto 都会写进去</summary>
        private static IEnumerable<string> RegistryJavaHomes()
        {
            var roots = new[]
            {
                @"SOFTWARE\JavaSoft",
                @"SOFTWARE\Eclipse Adoptium",
                @"SOFTWARE\Eclipse Foundation",
                @"SOFTWARE\Microsoft\JDK",
                @"SOFTWARE\Azul Systems\Zulu",
                @"SOFTWARE\Amazon Corretto",
                @"SOFTWARE\Semeru",
                @"SOFTWARE\RedHat",
                @"SOFTWARE\WOW6432Node\JavaSoft",
                @"SOFTWARE\WOW6432Node\Eclipse Adoptium"
            };

            var bases = new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser };

            foreach (var baseKey in bases)
            {
                foreach (var root in roots)
                {
                    Microsoft.Win32.RegistryKey? key = null;
                    try { key = baseKey.OpenSubKey(root); } catch { }
                    if (key == null) continue;

                    foreach (var p in WalkRegistry(key, 3))
                        yield return p;

                    key.Dispose();
                }
            }
        }

        private static IEnumerable<string> WalkRegistry(Microsoft.Win32.RegistryKey key, int depth)
        {
            if (depth <= 0) yield break;

            foreach (var name in new[] { "JavaHome", "InstallationPath", "Path", "Home" })
            {
                string? v = null;
                try { v = key.GetValue(name) as string; } catch { }

                if (!string.IsNullOrWhiteSpace(v))
                    yield return v;
            }

            string[] subs = Array.Empty<string>();
            try { subs = key.GetSubKeyNames(); } catch { }

            foreach (var sub in subs)
            {
                Microsoft.Win32.RegistryKey? child = null;
                try { child = key.OpenSubKey(sub); } catch { }
                if (child == null) continue;

                foreach (var p in WalkRegistry(child, depth - 1))
                    yield return p;

                child.Dispose();
            }
        }

        // ---------- 识别 Java 大版本 ----------
        private static readonly Dictionary<string, int> _javaVerCache = new();
        private static readonly object _javaVerLock = new();

        /// <summary>返回该 java(w).exe 对应的大版本号（8 / 17 / 21 / 25…），识别不出来返回 0。</summary>
        public static int GetJavaMajorVersion(string? javaExePath)
        {
            if (string.IsNullOrWhiteSpace(javaExePath) || !File.Exists(javaExePath)) return 0;

            lock (_javaVerLock)
            {
                if (_javaVerCache.TryGetValue(javaExePath, out var cached)) return cached;
            }

            // 1) JDK 根目录下的 release 文件最准（9 以上都有）
            int major = MajorFromReleaseFile(javaExePath);

            // 2) 路径里的线索：jdk-17.0.9 / jre1.8.0_361 / zulu-21 / jdk-21+35
            if (major <= 0) major = MajorFromPath(javaExePath);

            // 3) 兜底：真跑一次 java -version（javapath 这种软链接也能问出来）
            //    逼问版本号这事，比给丝柯克刷圣遗物还费劲——但总比识别成 0 强
            if (major <= 0) major = MajorFromProcess(javaExePath);

            lock (_javaVerLock)
            {
                _javaVerCache[javaExePath] = major;
            }
            return major;
        }

        private static int MajorFromReleaseFile(string javaExe)
        {
            try
            {
                var home = Path.GetDirectoryName(Path.GetDirectoryName(javaExe)); // ...\bin\java.exe -> ...
                if (home == null) return 0;

                var release = Path.Combine(home, "release");
                if (!File.Exists(release)) return 0;

                foreach (var line in File.ReadAllLines(release))
                {
                    if (!line.StartsWith("JAVA_VERSION", StringComparison.OrdinalIgnoreCase)) continue;

                    var idx = line.IndexOf('=');
                    if (idx < 0) continue;

                    return ParseJavaVersionText(line.Substring(idx + 1).Trim().Trim('"'));
                }
            }
            catch { }
            return 0;
        }

        private static int MajorFromPath(string javaExe)
        {
            try
            {
                var m = Regex.Match(javaExe,
                    @"(?i)(?:jdk|jre|java|zulu|corretto|temurin|graalvm|openjdk)[-_ ]?(?:se[-_ ]?)?(\d+)(?:\.(\d+))?");

                if (!m.Success) return 0;

                int first = int.Parse(m.Groups[1].Value);

                // jre1.8.0_361 → 8
                if (first == 1 && m.Groups[2].Success)
                    return int.Parse(m.Groups[2].Value);

                return first >= 8 ? first : 0;
            }
            catch { }
            return 0;
        }

        private static int MajorFromProcess(string javaExe)
        {
            try
            {
                var psi = new ProcessStartInfo(javaExe, "-version")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var p = Process.Start(psi);
                if (p == null) return 0;

                var text = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(3000))
                {
                    try { p.Kill(); } catch { }
                }

                // java version "1.8.0_361" / openjdk version "21.0.2" 2024-01-16
                var m = Regex.Match(text, "version\\s+\"(\\d+)(?:\\.(\\d+))?");
                if (!m.Success) return 0;

                int first = int.Parse(m.Groups[1].Value);
                if (first == 1 && m.Groups[2].Success) return int.Parse(m.Groups[2].Value);

                return first >= 8 ? first : 0;
            }
            catch { }
            return 0;
        }

        private static int ParseJavaVersionText(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return 0;

            // 1.8.0_361 / 1.8
            if (v.StartsWith("1."))
            {
                var parts = v.Split('.', '_', '-');
                if (parts.Length >= 2 && int.TryParse(parts[1], out var m8)) return m8;
                return 0;
            }

            // 9 / 17.0.9 / 21-ea / 25
            var head = v.Split('.', '-', '_', '+')[0];
            return int.TryParse(head, out var n) ? n : 0;
        }

        private static string? ToJavaw(string? javaExe)
        {
            if (string.IsNullOrWhiteSpace(javaExe)) return null;

            var exe = javaExe.Trim().Trim('"');
            var dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrEmpty(dir)) return null;

            var javaw = Path.Combine(dir, "javaw.exe");
            if (File.Exists(javaw)) return javaw;
            return File.Exists(exe) ? exe : null;
        }

        /// <summary>扫描本机所有可用的 Java（返回 javaw.exe 优先，避免启动游戏时弹黑框）。</summary>
        public static List<string> FindAllJavas()
        {
            var stamp = JavaDirStamp();

            lock (Sync)
            {
                // 目录变了（比如刚解压完 Java）→ 立刻作废，不看 5 分钟
                if (!string.Equals(stamp, _cachedStamp, StringComparison.Ordinal))
                {
                    _cachedList = null;
                    _cachedAt = DateTime.MinValue;
                }

                if (_cachedList != null && (DateTime.Now - _cachedAt).TotalMinutes < 5)
                    return new List<string>(_cachedList);
            }

            var found = new List<string>();

            void Add(string? exe)
            {
                var normalized = ToJavaw(exe);
                if (normalized == null) return;
                if (!found.Any(f => string.Equals(f, normalized, StringComparison.OrdinalIgnoreCase)))
                    found.Add(normalized);
            }

            // 1. JAVA_HOME
            try
            {
                var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
                if (!string.IsNullOrWhiteSpace(javaHome))
                {
                    Add(Path.Combine(javaHome.Trim().Trim('"'), "bin", "javaw.exe"));
                    Add(Path.Combine(javaHome.Trim().Trim('"'), "bin", "java.exe"));
                }
            }
            catch { }

            // 2. 注册表里的 JavaHome
            foreach (var home in RegistryJavaHomes())
            {
                Add(Path.Combine(home, "bin", "javaw.exe"));
                Add(Path.Combine(home, "bin", "java.exe"));
            }

            // 3. PATH 里的（Oracle 的 javapath 快捷方式也在这）
            try
            {
                foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    var d = dir.Trim().Trim('"');
                    Add(Path.Combine(d, "javaw.exe"));
                    Add(Path.Combine(d, "java.exe"));
                }
            }
            catch { }

            // 4. 常见安装目录（含其他盘）
            foreach (var root in CandidateRoots())
                foreach (var exe in SafeEnumerateExe(root, 4))
                    Add(exe);

            // 5. .minecraft\runtime 里的运行库
            foreach (var rt in MinecraftRuntimeRoots())
                foreach (var exe in SafeEnumerateExe(rt, 3))
                    Add(exe);

            // 按大版本从高到低排，界面看着顺眼（跟抽卡池一样，新的排前面）
            var ordered = found
                .Select(p => (path: p, ver: GetJavaMajorVersion(p)))
                .OrderByDescending(t => t.ver)
                .Select(t => t.path)
                .ToList();

            lock (Sync)
            {
                _cachedList = ordered;
                _cachedAt = DateTime.Now;
                _cachedStamp = stamp;
            }

            return new List<string>(ordered);
        }

        // 修复：旧实现会跳过 bin 子目录，导致 JDK 一个都扫不到（只剩 PATH 里的 javapath）
        private static IEnumerable<string> SafeEnumerateExe(string root, int maxDepth)
        {
            if (maxDepth <= 0 || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) yield break;

            var skip = new[] { "bin", "node_modules", "$recycle.bin", "windows", "winsxs", "system32", "temp", "cache", "logs", "obj", "packages" };

            var stack = new Stack<(string dir, int depth)>();
            stack.Push((root, maxDepth));

            while (stack.Count > 0)
            {
                var item = stack.Pop();
                var dir = item.dir;
                var depth = item.depth;

                var bin = Path.Combine(dir, "bin");
                if (Directory.Exists(bin))
                {
                    var javaw = Path.Combine(bin, "javaw.exe");
                    if (File.Exists(javaw)) yield return javaw;

                    var java = Path.Combine(bin, "java.exe");
                    if (File.Exists(java)) yield return java;
                }

                if (depth <= 1) continue;

                string[] subs;
                try { subs = Directory.GetDirectories(dir); } catch { continue; }

                foreach (var sub in subs)
                {
                    var n = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(n) || n.StartsWith(".")) continue;
                    if (skip.Any(t => n.Equals(t, StringComparison.OrdinalIgnoreCase))) continue;
                    stack.Push((sub, depth - 1));
                }
            }
        }

        /// <summary>兼容旧代码：取任意一个可用 Java（等价于旧项目的 JavaFinder.FindJava）。</summary>
        public static string? FindJava() => FindAllJavas().FirstOrDefault();

        /// <summary>兼容旧签名（旧项目是 (minecraftPath, versionName) 的顺序）。</summary>
        public static int GetRequiredJavaMajorVersion(string minecraftPath, string versionName)
            => GameLauncher.GetRequiredJavaMajor(versionName, minecraftPath);

        /// <summary>
        /// 按版本需求挑 Java：先精确命中，再取最小的「大于等于需求」的版本；都不满足返回 null。
        /// </summary>
        public static string? FindJavaByMajorVersion(int requiredMajor)
        {
            var all = FindAllJavas();
            if (all.Count == 0) return null;

            var exact = all.FirstOrDefault(p => GetJavaMajorVersion(p) == requiredMajor);
            if (exact != null) return exact;

            return all
                .Select(p => (path: p, ver: GetJavaMajorVersion(p)))
                .Where(t => t.ver >= requiredMajor)
                .OrderBy(t => t.ver)
                .Select(t => t.path)
                .FirstOrDefault();
        }
    }

    // ======================= MemoryAllocator =======================
    /// <summary>
    /// 物理内存查询 + 自动内存建议值。Page3 的内存条和启动时的 -Xmx 都从这里取数。
    /// </summary>
    public static class MemoryAllocator
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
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

            public MEMORYSTATUSEX()
            {
                dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        private static bool TryRead(out ulong totalBytes, out ulong availBytes)
        {
            totalBytes = 0;
            availBytes = 0;
            try
            {
                var status = new MEMORYSTATUSEX();
                if (!GlobalMemoryStatusEx(status)) return false;
                totalBytes = status.ullTotalPhys;
                availBytes = status.ullAvailPhys;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static double GetTotalPhysicalMemoryGB()
        {
            if (!TryRead(out var total, out _) || total == 0) return 0;
            return total / 1024.0 / 1024.0 / 1024.0;
        }

        public static double GetAvailablePhysicalMemoryGB()
        {
            if (!TryRead(out _, out var avail)) return 0;
            return avail / 1024.0 / 1024.0 / 1024.0;
        }

        /// <summary>
        /// 自动内存：总内存 - 1G（留给系统）- 已占用，夹在 1G ~ 8G 之间，按 512MB 取整。
        /// 算法和 Page3 内存条的显示保持一致，避免「显示 5.5G、实际给 4G」。
        /// </summary>
        public static int GetRecommendedRamMb()
        {
            double total = GetTotalPhysicalMemoryGB();
            double avail = GetAvailablePhysicalMemoryGB();
            if (total <= 0) return 4096;

            double used = Math.Max(0, total - avail);
            double allocated = total - 1.0 - used;
            if (allocated < 1.0) allocated = 1.0;
            if (allocated > 8.0) allocated = 8.0;

            int mb = (int)Math.Round(allocated * 1024 / 512.0) * 512;
            if (mb < 1024) mb = 1024;
            if (mb > 8192) mb = 8192;
            return mb;
        }
    }

    // ======================= GameLauncher =======================
    public static class GameLauncher
    {
        /// <summary>
        /// 校验文件 -> 预启动命令 -> 选 Java -> 拼参数 -> 启动 -> 设置优先级。
        /// 版本隔离靠改写 --gameDir 实现，失败只记日志不阻断启动。
        /// </summary>
        public static async Task<Process?> LaunchAsync(
            string minecraftPath,
            string versionName,
            int maxRamMb,
            AppConfig config,
            Action<string> log,
            IProgress<LaunchProgress>? progress,
            CancellationToken token)
        {
            void Report(string title, string detail, double pct, bool indeterminate = false)
                => progress?.Report(new LaunchProgress { Title = title, Detail = detail, Percentage = pct, IsIndeterminate = indeterminate });

            if (string.IsNullOrWhiteSpace(minecraftPath) || !Directory.Exists(minecraftPath))
                throw new Exception($"游戏目录不存在：{minecraftPath}");

            token.ThrowIfCancellationRequested();

            // 1. 预启动命令（放在最前面，和 PCL 行为一致：命令失败就别启动游戏了）
            Report("准备启动", "执行预启动命令...", 5);
            await RunPreLaunchAsync(config.PreLaunchCommand, minecraftPath, log, token);

            // 2. 选 Java
            Report("准备启动", "正在匹配 Java 运行环境...", 15);
            string? javaPath = ResolveJava(config.JavaPath, minecraftPath, versionName, log);
            if (string.IsNullOrWhiteSpace(javaPath) || !File.Exists(javaPath))
                throw new Exception($"找不到可用的 Java（该版本需要 Java {GetRequiredJavaMajor(versionName, minecraftPath)}）。");

            var ramMb = Math.Max(1024, maxRamMb);
            int requiredJava = GetRequiredJavaMajor(versionName, minecraftPath);
            log($"[Launch] 版本 {versionName} / Java {requiredJava} -> {javaPath} / 内存 {ramMb}MB");

            // 3. 检查 / 补全游戏文件
            var mPath = new MinecraftPath(minecraftPath);
            var launcher = new MinecraftLauncher(mPath);

            launcher.FileProgressChanged += (_, e) =>
            {
                try
                {
                    double pct = e.TotalTasks > 0 ? 20 + 45.0 * e.ProgressedTasks / e.TotalTasks : 20;
                    Report("正在校验游戏文件", $"{e.EventType}：{e.Name}", pct, e.TotalTasks <= 0);
                }
                catch { }
            };

            launcher.ByteProgressChanged += (_, e) =>
            {
                try
                {
                    double pct = e.TotalBytes > 0 ? 65 + 15.0 * e.ProgressedBytes / e.TotalBytes : 65;
                    string detail = e.TotalBytes > 0
                        ? $"{FormatBytes(e.ProgressedBytes)} / {FormatBytes(e.TotalBytes)}"
                        : "下载中...";
                    Report("正在下载资源文件", detail, pct);
                }
                catch { }
            };

            token.ThrowIfCancellationRequested();
            await launcher.InstallAsync(versionName);

            // 3.5 离线皮肤：生成资源包并写进 options.txt（只对离线账户生效）
            Report("准备启动", "正在应用离线皮肤...", 80);
            try
            {
                OfflineSkinInstaller.Apply(minecraftPath, versionName, config, log);
            }
            catch (Exception ex)
            {
                log("[Skin] 离线皮肤应用失败（不影响启动）：" + ex.Message);
            }

            // 4. 拼启动参数
            Report("正在构建启动参数", "解析版本 JSON...", 82);
            token.ThrowIfCancellationRequested();

            var option = new MLaunchOption
            {
                JavaPath = javaPath,
                MaximumRamMb = ramMb,
                MinimumRamMb = Math.Min(1024, ramMb),
                Session = BuildSession(),
                VersionType = "WML",
                GameLauncherName = "WML 启动器",
                GameLauncherVersion = "0.2",
                ScreenWidth = config.WindowSize == 1 ? 0 : 854,
                ScreenHeight = config.WindowSize == 1 ? 0 : 480,
                ExtraJvmArguments = BuildJvmArguments(config),
                ExtraGameArguments = BuildGameArguments(config)
            };

            var process = await launcher.BuildProcessAsync(versionName, option, token);
            if (process == null) throw new Exception("构建游戏进程失败。");

            // CmlLib 的 MSession 没有 clientId，${clientid} 会被替换成空字符串，
            // 结果就是服务器能进、领域服报「无效会话」。这里在进程参数上兜一次底。
            PatchAuthArguments(process.StartInfo);

            ApplyIsolation(process, minecraftPath, versionName, config, log);

            Report("正在启动游戏", "JVM 已就绪", 95);
            // 屏幕亮起来的那一秒，比等 7.2 版本 PV 还上头（哥伦比娅保佑别崩）
            process.Start();

            ApplyPriority(process, config.ProcessPriority);

            Report("游戏进程已创建", "正在等待 Minecraft 窗口…", 96);
            return process;
        }

        private static async Task RunPreLaunchAsync(string command, string workDir, Action<string> log, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(command)) return;

            log($"[PreLaunch] {command}");
            var psi = new ProcessStartInfo("cmd.exe", $"/c {command}")
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var p = Process.Start(psi) ?? throw new Exception("预启动命令无法执行。");

            var outputTask = p.StandardOutput.ReadToEndAsync();
            var errorTask = p.StandardError.ReadToEndAsync();

            try
            {
                await p.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                throw;
            }

            var output = (await outputTask + await errorTask).Trim();
            if (!string.IsNullOrEmpty(output)) log($"[PreLaunch] {output}");

            if (p.ExitCode != 0)
                throw new Exception($"预启动命令执行失败（退出码 {p.ExitCode}）。");
        }

        private static MSession BuildSession()
        {
            var acc = AccountService.Current;

            // 实验性设置里关掉正版验证 → 正版账户也按离线跑
            if (acc.Type == AccountType.Microsoft && !ConfigService.Load().ExperimentalMsAuth)
            {
                var offlineName = string.IsNullOrWhiteSpace(acc.Username) ? "Steve" : acc.Username;
                return MSession.GetOfflineSession(offlineName);
            }

            if (acc.Type == AccountType.Microsoft && string.IsNullOrEmpty(acc.AccessToken))
                throw new Exception("正版账户尚未登录或令牌为空，请先完成微软登录再启动。");

            if (acc.Type == AccountType.Offline || string.IsNullOrEmpty(acc.AccessToken))
            {
                var name = string.IsNullOrWhiteSpace(acc.Username) ? "Steve" : acc.Username;
                return MSession.GetOfflineSession(name);
            }

            // 正版 UUID 官方给的是无横线形式，--uuid 参数也必须无横线
            var uuid = string.IsNullOrEmpty(acc.Uuid)
                ? AccountService.GetOfflineUuid(acc.Username)
                : acc.Uuid.Replace("-", "").ToLowerInvariant();

            var session = new MSession(acc.Username, acc.AccessToken, uuid);

            // 这三样是 1.20.5+ 联机/领域服能认你会话的关键：
            // user_type 必须是 msa，clientId 必须和换 token 时用的一致，
            // xuid 从 MC 的 access_token（JWT）里读出来。
            // 缺 clientId/xuid 的典型症状就是服务器能进、一点领域服就「无效会话」。
            TrySetSessionMember(session, "UserType", "msa");

            var xuid = TryReadXuid(acc.AccessToken);
            if (!string.IsNullOrEmpty(xuid))
                TrySetSessionMember(session, "Xuid", xuid);

            return session;
        }

        /// <summary>换 token 用的微软应用 ID，必须和 MicrosoftAuthService 里的一致。</summary>
        private const string MsaClientId = "c36a9fb6-4f2a-41ff-90bd-ae7cc92031eb";

        /// <summary>
        /// 把 --clientId / --xuid / --userType 这三项强行写进启动参数。
        /// 已经有就改值，没有就补到末尾。领域服认不认你，就看这三个。
        /// </summary>
        private static void PatchAuthArguments(ProcessStartInfo psi)
        {
            try
            {
                var acc = AccountService.Current;
                if (acc.Type != AccountType.Microsoft) return;

                var pairs = new (string Name, string Value)[]
                {
                    ("--userType", "msa"),
                    ("--clientId", MsaClientId),
                    ("--xuid", TryReadXuid(acc.AccessToken))
                };

                // CmlLib 用的是 StartInfo.Arguments 这条字符串。
                // 只要碰一下 ArgumentList，Process.Start() 就会抛
                // "Only one of Arguments or ArgumentList may be used."
                if (psi.ArgumentList.Count > 0)
                {
                    for (var i = 0; i < psi.ArgumentList.Count - 1; i++)
                    {
                        foreach (var (name, value) in pairs)
                        {
                            if (string.IsNullOrEmpty(value)) continue;
                            if (!string.Equals(psi.ArgumentList[i], name, StringComparison.OrdinalIgnoreCase)) continue;

                            psi.ArgumentList[i + 1] = value;
                        }
                    }
                    return;
                }

                var args = psi.Arguments;
                if (string.IsNullOrEmpty(args)) return;

                foreach (var (name, value) in pairs)
                {
                    if (string.IsNullOrEmpty(value)) continue;

                    // 匹配 `--name 值` 或 `--name ""`，值可以带引号
                    var pattern = Regex.Escape(name) + @"(\s+)(?:""[^""]*""|\S+)";

                    if (Regex.IsMatch(args, pattern))
                        args = Regex.Replace(args, pattern, m => $"{name}{m.Groups[1].Value}\"{value}\"");
                    else
                        args += $" {name} \"{value}\"";
                }

                psi.Arguments = args;
            }
            catch
            {
                // 补不进去也不该拦住启动
            }
        }

        /// <summary>
        /// MSession 的部分属性在 CmlLib 4.x 里只有 getter，用反射怼进去，拿不到就算了，不影响离线启动。
        /// </summary>
        private static void TrySetSessionMember(MSession session, string name, string value)
        {
            try
            {
                var prop = typeof(MSession).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(session, value);
                    return;
                }

                var field = typeof(MSession).GetField($"<{name}>k__BackingField",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                field?.SetValue(session, value);
            }
            catch
            {
                // 属性名在版本之间改名了就静静放弃
            }
        }

        /// <summary>
        /// 从 Minecraft 的 access_token（JWT）里抠出 xuid。payload 是 base64url，补个 '=' 就能解。
        /// </summary>
        private static string TryReadXuid(string? accessToken)
        {
            try
            {
                if (string.IsNullOrEmpty(accessToken)) return "";

                var parts = accessToken.Split('.');
                if (parts.Length < 2) return "";

                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = (payload.Length % 4) switch
                {
                    2 => payload + "==",
                    3 => payload + "=",
                    _ => payload
                };

                var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("xuid", out var xuid) &&
                    xuid.ValueKind == JsonValueKind.String)
                    return xuid.GetString() ?? "";
            }
            catch
            {
                // 解析失败就当没有
            }

            return "";
        }

        private static IEnumerable<MArgument> BuildJvmArguments(AppConfig config)
        {
            var parts = new List<string>();

            if (!string.IsNullOrWhiteSpace(config.JvmArgs))
                parts.Add(config.JvmArgs.Trim());

            if (config.MemoryAlgorithm == 1)
            {
                parts.Add("-XX:+UseG1GC -XX:G1NewSizePercent=20 -XX:G1ReservePercent=20 -XX:MaxGCPauseMillis=50 -XX:G1HeapRegionSize=16M");
            }

            if (config.UseHighPerformanceGpu)
                parts.Add("-Dsun.java2d.d3d=true");

            return new[] { MArgument.FromCommandLine(string.Join(" ", parts)) };
        }

        private static IEnumerable<MArgument> BuildGameArguments(AppConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.GameArgs))
                return Array.Empty<MArgument>();

            return new[] { MArgument.FromCommandLine(config.GameArgs.Trim()) };
        }

        private static string? ResolveJava(string? configuredJava, string minecraftPath, string versionName, Action<string> log)
        {
            // 设置里手选的优先
            if (!string.IsNullOrWhiteSpace(configuredJava) && File.Exists(configuredJava))
                return configuredJava;

            var required = GetRequiredJavaMajor(versionName, minecraftPath);
            var found = JavaFinder.FindJavaByMajorVersion(required);
            if (!string.IsNullOrWhiteSpace(found)) return found;

            log($"[Java] 没有找到 Java {required}，尝试任意可用 Java");
            return JavaFinder.FindAllJavas().FirstOrDefault();
        }

        /// <summary>从版本 JSON 里读 javaVersion.majorVersion，读不到就按版本号猜。</summary>
        public static int GetRequiredJavaMajor(string versionName, string minecraftPath)
        {
            try
            {
                var jsonPath = Path.Combine(minecraftPath, "versions", versionName, versionName + ".json");
                if (File.Exists(jsonPath))
                {
                    var major = ReadJavaMajorFromJson(jsonPath);
                    if (major > 0) return major;
                }
            }
            catch { }

            var match = Regex.Match(versionName, @"1\.(\d+)");
            if (match.Success)
            {
                int minor = int.Parse(match.Groups[1].Value);
                if (minor >= 21) return 21;
                if (minor >= 18) return 17;
                if (minor >= 17) return 16;
            }
            return 8;
        }

        private static int ReadJavaMajorFromJson(string jsonPath)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var root = doc.RootElement;

            if (root.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var mv))
                return mv.GetInt32();

            // 加载器版本通常 inheritsFrom 原版，往上追一层
            if (root.TryGetProperty("inheritsFrom", out var parent) && parent.GetString() is string parentName)
            {
                var parentJson = Path.Combine(Path.GetDirectoryName(jsonPath)!, "..", parentName, parentName + ".json");
                if (File.Exists(parentJson)) return ReadJavaMajorFromJson(parentJson);
            }
            return 0;
        }

        /// <summary>
        /// 版本隔离：把 --gameDir 改到 versions\&lt;name&gt;，同时把工作目录切过去。
        /// CmlLib 没有直接暴露 gameDir 选项，所以这里对已生成的命令行做一次字符串替换；
        /// 替换不到就退化为不隔离（并写日志），不会阻断启动。
        /// </summary>
        private static void ApplyIsolation(Process process, string minecraftPath, string versionName, AppConfig config, Action<string> log)
        {
            if (!(config.VersionIsolation || config.AutoIsolation)) return;

            try
            {
                var gameDir = Path.Combine(minecraftPath, "versions", versionName);
                Directory.CreateDirectory(gameDir);

                var args = process.StartInfo.Arguments;
                if (string.IsNullOrEmpty(args))
                {
                    log("[Isolation] 无法读取启动参数，本次不启用版本隔离。");
                    return;
                }

                if (!args.Contains("--gameDir"))
                {
                    log("[Isolation] 启动参数里没有 --gameDir，本次不启用版本隔离。");
                    return;
                }

                var replaced = Regex.Replace(args, @"--gameDir[= ]((?:""[^""]*"")|(?:[^\s]+))", $"--gameDir \"{gameDir}\"");
                process.StartInfo.Arguments = replaced;
                process.StartInfo.WorkingDirectory = gameDir;
                log($"[Isolation] 版本隔离：{gameDir}");
            }
            catch (Exception ex)
            {
                log($"[Isolation] 版本隔离失败（{ex.Message}），按共享目录启动。");
            }
        }

        private static void ApplyPriority(Process process, int priority)
        {
            try
            {
                process.PriorityClass = priority switch
                {
                    0 => ProcessPriorityClass.BelowNormal,
                    2 => ProcessPriorityClass.High,
                    3 => ProcessPriorityClass.RealTime,
                    _ => ProcessPriorityClass.Normal
                };
            }
            catch { }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes > 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
            if (bytes > 1024L * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
            if (bytes > 1024) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }

    // ======================= 离线皮肤 =======================
    /// <summary>
    /// 离线账户没有官方皮肤。这里把用户选的 PNG 打成一个只装默认皮肤贴图的资源包，
    /// 丢进 resourcepacks 并写进 options.txt 自动启用。
    ///
    /// 原理：离线玩家拿不到 session 里的皮肤贴图，客户端就回落到 jar 里的 steve/alex，
    /// 而 jar 里的贴图是能被资源包覆盖的 —— 所以换个默认贴图就等于换了皮肤，
    /// 不需要装 mod，也不用联网。
    /// </summary>
    public static class OfflineSkinInstaller
    {
        public const string PackFileName = "WML离线皮肤.zip";

        public static void Apply(string minecraftPath, string versionName, AppConfig config, Action<string> log)
        {
            // 注册表藏了这块功能，就当它不存在
            if (FeatureFlags.DisableOfflineSkin) return;

            // 只有离线账户才套皮肤：正版/第三方有自己的皮肤来源，别覆盖人家
            if (AccountService.Current.Type != AccountType.Offline) return;

            var skinPath = config.OfflineSkinPath;
            if (string.IsNullOrWhiteSpace(skinPath) || !File.Exists(skinPath)) return;

            var resourcesDir = Path.Combine(minecraftPath, "resourcepacks");
            Directory.CreateDirectory(resourcesDir);

            var packPath = Path.Combine(resourcesDir, PackFileName);
            BuildPack(packPath, skinPath, config.OfflineSkinSlim, versionName, log);

            EnableInOptions(minecraftPath, "file/" + PackFileName, log);
        }

        private static void BuildPack(string packPath, string skinPath, bool slim, string versionName, Action<string> log)
        {
            var skinBytes = File.ReadAllBytes(skinPath);

            // 资源包格式：1.20.2 之后可以直接写 supported_formats 通吃，旧版本只能靠 pack_format
            var packFormat = GuessPackFormat(versionName);
            var mcmeta = "{\n" +
                         "  \"pack\": {\n" +
                         $"    \"pack_format\": {packFormat},\n" +
                         "    \"description\": \"WML 离线皮肤\",\n" +
                         "    \"supported_formats\": { \"min_inclusive\": 1, \"max_inclusive\": 999 }\n" +
                         "  }\n" +
                         "}";

            var tmp = packPath + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);

            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "pack.mcmeta", Encoding.UTF8.GetBytes(mcmeta));

                // 1.19.4+ 的路径
                var modern = slim
                    ? "assets/minecraft/textures/entity/player/slim/alex.png"
                    : "assets/minecraft/textures/entity/player/wide/steve.png";
                WriteEntry(zip, modern, skinBytes);

                // 老版本的路径，顺手一起塞进去
                var legacy = slim
                    ? "assets/minecraft/textures/entity/alex.png"
                    : "assets/minecraft/textures/entity/steve.png";
                WriteEntry(zip, legacy, skinBytes);
            }

            File.Move(tmp, packPath, true);
            log($"[Skin] 已生成资源包 {packPath}（model={(slim ? "slim" : "classic")}, pack_format={packFormat}）");
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(bytes, 0, bytes.Length);
        }

        /// <summary>把资源包塞进 options.txt 的 resourcePacks，已有的项目原样保留。</summary>
        private static void EnableInOptions(string minecraftPath, string packId, Action<string> log)
        {
            var optionsPath = Path.Combine(minecraftPath, "options.txt");
            if (!File.Exists(optionsPath)) return;   // 没进过游戏就别乱建文件

            var lines = new List<string>(File.ReadAllLines(optionsPath));
            var changed = false;

            var packIndex = lines.FindIndex(l => l.StartsWith("resourcePacks:", StringComparison.Ordinal));
            if (packIndex < 0)
            {
                lines.Add($"resourcePacks:[\"{packId}\"]");
                changed = true;
            }
            else
            {
                var value = lines[packIndex].Substring("resourcePacks:".Length).Trim();
                if (!value.Contains(packId, StringComparison.Ordinal))
                {
                    var updated = AddToJsonArray(value, packId);
                    lines[packIndex] = "resourcePacks:" + updated;
                    changed = true;
                }
            }

            // 别让它残留在「不兼容」列表里，否则资源包会被忽略
            var badIndex = lines.FindIndex(l => l.StartsWith("incompatibleResourcePacks:", StringComparison.Ordinal));
            if (badIndex >= 0 && lines[badIndex].Contains(packId, StringComparison.Ordinal))
            {
                var value = lines[badIndex].Substring("incompatibleResourcePacks:".Length).Trim();
                lines[badIndex] = "incompatibleResourcePacks:" + RemoveFromJsonArray(value, packId);
                changed = true;
            }

            if (!changed) return;

            var tmp = optionsPath + ".wmltmp";
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, optionsPath, true);
            log("[Skin] options.txt 已启用离线皮肤资源包");
        }

        private static string AddToJsonArray(string array, string item)
        {
            var quoted = "\"" + item + "\"";
            var trimmed = (array ?? "").Trim();

            if (string.IsNullOrEmpty(trimmed) || trimmed == "[]")
                return "[" + quoted + "]";

            if (trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                var head = trimmed.Substring(0, trimmed.Length - 1).TrimEnd();
                if (head.EndsWith("[", StringComparison.Ordinal))
                    return head + quoted + "]";
                return head + "," + quoted + "]";
            }

            return "[" + quoted + "]";
        }

        private static string RemoveFromJsonArray(string array, string item)
        {
            var quoted = "\"" + item + "\"";
            var parts = (array ?? "").Trim().TrimStart('[').TrimEnd(']')
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => !string.Equals(p, quoted, StringComparison.Ordinal))
                .ToList();

            return "[" + string.Join(",", parts) + "]";
        }

        /// <summary>
        /// 瞎猜资源包格式版本。1.20.2 之后 supported_formats 会兜底，猜错也不影响；
        /// 1.20.1 及以前按老规矩查表。
        /// </summary>
        private static int GuessPackFormat(string versionName)
        {
            try
            {
                var m = Regex.Match(versionName ?? "", @"^(\d+)\.(\d+)(?:\.(\d+))?");
                if (!m.Success) return 34;

                var major = int.Parse(m.Groups[1].Value);
                var minor = int.Parse(m.Groups[2].Value);
                var patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;

                if (major != 1) return 34;
                if (minor >= 21) return 34;     // 1.20.2 之后 supported_formats 兜底，写个大版本号即可

                return minor switch
                {
                    20 => patch >= 2 ? 34 : 15,
                    19 => patch >= 4 ? 13 : patch >= 3 ? 12 : 9,
                    18 => 8,
                    17 => 7,
                    16 => patch >= 2 ? 6 : 5,
                    15 => 5,
                    13 or 14 => 4,
                    11 or 12 => 3,
                    9 or 10 => 2,
                    _ => 1
                };
            }
            catch
            {
                return 34;
            }
        }
    }

}
