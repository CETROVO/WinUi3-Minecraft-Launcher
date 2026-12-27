using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 一条账户记录。字段按 authlib-injector 的启动器技术规范分两类：
    ///   · 不可变身份：Type + AuthServerUrl + Uuid（离线账户没有 uuid，退化用 Username）
    ///   · 可变凭据  ：AccessToken / RefreshToken / Username（角色可能改名）
    /// 判断"是不是同一个账户"只看前者，所以同一账号下切换角色不会在列表里堆出两条。
    /// </summary>
    public sealed class AccountEntry
    {
        /// <summary>本地唯一 ID，和身份无关 —— 改名、换角色都不变，用来做列表 key 和 ActiveAccountId。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public AccountType Type { get; set; } = AccountType.Offline;

        public string Username { get; set; } = "Steve";
        public string Uuid { get; set; } = "";

        /// <summary>Minecraft accessToken（微软/第三方都会过期，靠 RefreshToken 或重新登录续）</summary>
        public string AccessToken { get; set; } = "";

        /// <summary>第三方认证服务器 API 根地址，如 https://littleskin.cn/api/yggdrasil</summary>
        public string AuthServerUrl { get; set; } = "";

        /// <summary>皮肤站显示名（从 API 元数据里拿的 serverName），拿不到就留空、界面显示域名</summary>
        public string ServerName { get; set; } = "";

        /// <summary>微软账号的 refresh_token，90 天有效，存着就能免密续登</summary>
        public string RefreshToken { get; set; } = "";

        /// <summary>上次使用时间（UTC ticks），列表按它倒序，最近用的排最上面</summary>
        public long LastUsedUtcTicks { get; set; }

        [JsonIgnore]
        public bool IsOnline => Type != AccountType.Offline;

        [JsonIgnore]
        public string TypeName => Type switch
        {
            AccountType.Microsoft => "正版验证",
            AccountType.ThirdParty => "第三方认证",
            _ => "离线账户"
        };

        /// <summary>列表第二行：正版/离线显示类型，第三方显示服务器名或域名。</summary>
        [JsonIgnore]
        public string Subtitle => Type switch
        {
            AccountType.Microsoft => "正版验证",
            AccountType.ThirdParty => string.IsNullOrWhiteSpace(ServerName)
                ? ShortServer(AuthServerUrl)
                : ServerName,
            _ => "离线账户"
        };

        /// <summary>头像用哪个 key 去取（uuid 优先，离线没 uuid 就用名字）。</summary>
        [JsonIgnore]
        public string AvatarKey => string.IsNullOrWhiteSpace(Uuid) ? Username : Uuid;

        public static string ShortServer(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "第三方";
            try
            {
                var host = new Uri(url).Host;
                return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host.Substring(4) : host;
            }
            catch { return url; }
        }

        /// <summary>身份指纹：三项都对上才算同一个账户。</summary>
        [JsonIgnore]
        public string IdentityKey
        {
            get
            {
                var server = (AuthServerUrl ?? "").Trim().TrimEnd('/').ToLowerInvariant();
                var uuid = (Uuid ?? "").Trim().Replace("-", "").ToLowerInvariant();
                // 离线账户没有可信 uuid，只能用名字做身份
                if (Type == AccountType.Offline || string.IsNullOrWhiteSpace(uuid))
                    return $"{(int)Type}|{server}|n:{Username?.Trim().ToLowerInvariant()}";
                return $"{(int)Type}|{server}|u:{uuid}";
            }
        }
    }

    /// <summary>
    /// 多账户仓库。它只负责"列表 + 当前账户 + 落盘"，
    /// 真正的运行时状态仍然在 AccountService.Current 里 —— 这样 GameLauncher、
    /// Page1、Page2 那些直接读 Current 的地方一行都不用改。
    /// </summary>
    public static class AccountStore
    {
        /// <summary>所有账户，按最近使用倒序。界面直接拿它当 ItemsSource。</summary>
        public static ObservableCollection<AccountEntry> Accounts { get; } = new();

        public static string ActiveId { get; private set; } = "";

        public static AccountEntry? Active
        {
            get
            {
                if (!string.IsNullOrEmpty(ActiveId))
                {
                    var hit = Accounts.FirstOrDefault(a => a.Id == ActiveId);
                    if (hit != null) return hit;
                }
                return Accounts.FirstOrDefault();
            }
        }

        /// <summary>列表/当前账户变化后通知界面（MainWindow 挂它刷头像和名字）。</summary>
        public static event Action? Changed;

        private static void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }

        // ---------------- 加载 / 迁移 ----------------

        /// <summary>
        /// 从配置装载。兼容老版本：老版本只有一组 AccountType/AccountUsername/... 平铺字段，
        /// 新版本第一次启动时把它们变成列表里的第一条，老的令牌不会丢。
        /// </summary>
        public static void Load(AppConfig cfg)
        {
            Accounts.Clear();

            if (cfg.Accounts != null)
            {
                foreach (var a in cfg.Accounts)
                {
                    if (a == null) continue;
                    if (string.IsNullOrWhiteSpace(a.Id)) a.Id = Guid.NewGuid().ToString("N");
                    Accounts.Add(a);
                }
            }

            // 去重：同一个身份只留最后一条（早期手工改配置可能造出重复）
            Deduplicate();

            // 老配置迁移
            if (Accounts.Count == 0)
            {
                var legacy = new AccountEntry
                {
                    Type = cfg.AccountType,
                    Username = string.IsNullOrWhiteSpace(cfg.AccountUsername) ? "Steve" : cfg.AccountUsername,
                    Uuid = cfg.AccountUuid ?? "",
                    AccessToken = cfg.AccountAccessToken ?? "",
                    AuthServerUrl = cfg.AccountAuthServerUrl ?? "",
                    RefreshToken = cfg.AccountRefreshToken ?? "",
                    LastUsedUtcTicks = DateTime.UtcNow.Ticks
                };
                Accounts.Add(legacy);
                ActiveId = legacy.Id;
            }
            else
            {
                ActiveId = !string.IsNullOrWhiteSpace(cfg.ActiveAccountId) && Accounts.Any(a => a.Id == cfg.ActiveAccountId)
                    ? cfg.ActiveAccountId
                    : Accounts.OrderByDescending(a => a.LastUsedUtcTicks).First().Id;
            }

            Sort();
            SyncToCurrent();
            RaiseChanged();
        }

        private static void Deduplicate()
        {
            var seen = new Dictionary<string, AccountEntry>(StringComparer.Ordinal);
            for (int i = Accounts.Count - 1; i >= 0; i--)
            {
                var key = Accounts[i].IdentityKey;
                if (seen.ContainsKey(key)) Accounts.RemoveAt(i);
                else seen[key] = Accounts[i];
            }
        }

        private static void Sort()
        {
            var ordered = Accounts.OrderByDescending(a => a.LastUsedUtcTicks).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                var idx = Accounts.IndexOf(ordered[i]);
                if (idx != i) Accounts.Move(idx, i);
            }
        }

        // ---------------- 当前账户 ----------------

        /// <summary>把当前激活的账户灌进 AccountService.Current（运行时唯一真相）。</summary>
        public static void SyncToCurrent()
        {
            var a = Active;
            if (a == null) return;

            var cur = AccountService.Current;
            cur.Type = a.Type;
            cur.Username = string.IsNullOrWhiteSpace(a.Username) ? "Steve" : a.Username;
            cur.Uuid = a.Uuid ?? "";
            cur.AccessToken = a.AccessToken ?? "";
            cur.AuthServerUrl = a.AuthServerUrl ?? "";
        }

        /// <summary>
        /// 反向同步：把 AccountService.Current 的现状写回激活条目。
        /// 令牌被刷新、角色改名之后调它，保证列表里存的是最新凭据。
        /// </summary>
        public static void SyncFromCurrent(string? refreshToken = null)
        {
            var a = Active;
            if (a == null) return;

            var cur = AccountService.Current;
            a.Type = cur.Type;
            a.Username = string.IsNullOrWhiteSpace(cur.Username) ? "Steve" : cur.Username;
            a.Uuid = cur.Uuid ?? "";
            a.AccessToken = cur.AccessToken ?? "";
            a.AuthServerUrl = cur.AuthServerUrl ?? "";
            if (!string.IsNullOrEmpty(refreshToken)) a.RefreshToken = refreshToken;
        }

        /// <summary>切换当前账户：只切指针，不动令牌。</summary>
        public static bool SetActive(string id)
        {
            var hit = Accounts.FirstOrDefault(a => a.Id == id);
            if (hit == null) return false;

            ActiveId = hit.Id;
            hit.LastUsedUtcTicks = DateTime.UtcNow.Ticks;
            Sort();
            SyncToCurrent();
            RaiseChanged();
            return true;
        }

        /// <summary>
        /// 新增或合并一个账户。身份相同就更新凭据（比如同一微软账号重新登录），
        /// 不同才新增。返回最终落地的条目。
        /// </summary>
        public static AccountEntry AddOrUpdate(AccountEntry src, bool makeActive = true)
        {
            var key = src.IdentityKey;
            var exist = Accounts.FirstOrDefault(a => a.IdentityKey == key);

            if (exist != null)
            {
                exist.Username = src.Username;
                exist.Uuid = src.Uuid;
                exist.AccessToken = src.AccessToken;
                exist.AuthServerUrl = src.AuthServerUrl;
                if (!string.IsNullOrWhiteSpace(src.ServerName)) exist.ServerName = src.ServerName;
                if (!string.IsNullOrWhiteSpace(src.RefreshToken)) exist.RefreshToken = src.RefreshToken;
                exist.LastUsedUtcTicks = DateTime.UtcNow.Ticks;
                if (makeActive) ActiveId = exist.Id;
                Sort();
                SyncToCurrent();
                RaiseChanged();
                return exist;
            }

            if (string.IsNullOrWhiteSpace(src.Id) || Accounts.Any(a => a.Id == src.Id))
                src.Id = Guid.NewGuid().ToString("N");
            src.LastUsedUtcTicks = DateTime.UtcNow.Ticks;

            Accounts.Add(src);
            if (makeActive) ActiveId = src.Id;
            Sort();
            SyncToCurrent();
            RaiseChanged();
            return src;
        }

        public static bool Remove(string id)
        {
            var hit = Accounts.FirstOrDefault(a => a.Id == id);
            if (hit == null) return false;

            var wasActive = hit.Id == ActiveId;
            Accounts.Remove(hit);

            // 删的是当前账户：顺位到最近用过的那个，列表空了就退回离线 Steve
            if (wasActive)
            {
                if (Accounts.Count > 0) ActiveId = Accounts[0].Id;
                else
                {
                    var fallback = new AccountEntry { Type = AccountType.Offline, Username = "Steve" };
                    Accounts.Add(fallback);
                    ActiveId = fallback.Id;
                }
            }

            SyncToCurrent();
            RaiseChanged();
            return true;
        }

        /// <summary>换一个显示名（只影响界面，不改身份）。</summary>
        public static void Rename(string id, string newName)
        {
            var hit = Accounts.FirstOrDefault(a => a.Id == id);
            if (hit == null) return;
            hit.Username = string.IsNullOrWhiteSpace(newName) ? hit.Username : newName.Trim();
            if (hit.Id == ActiveId) AccountService.Current.Username = hit.Username;
            RaiseChanged();
        }

        // ---------------- 落盘 ----------------

        /// <summary>把列表和激活指针写回配置（会连带镜像一份到老字段，方便回滚）。</summary>
        public static void WriteBack(AppConfig cfg)
        {
            cfg.Accounts = Accounts.ToList();
            cfg.ActiveAccountId = ActiveId;

            var a = Active;
            if (a != null)
            {
                cfg.AccountType = a.Type;
                cfg.AccountUsername = a.Username;
                cfg.AccountUuid = a.Uuid;
                cfg.AccountAccessToken = a.AccessToken;
                cfg.AccountAuthServerUrl = a.AuthServerUrl;
                cfg.AccountRefreshToken = a.RefreshToken;
            }
        }

        /// <summary>读盘 → 改 → 写盘，跟项目里其他地方一样的模式。</summary>
        public static void Persist()
        {
            try
            {
                var cfg = ConfigService.Load();
                WriteBack(cfg);
                ConfigService.Save(cfg);
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Account] 账户保存失败：{ex.Message}");
            }
        }
    }
}
