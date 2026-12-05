using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 一次登录请求。字段按 provider 类型各取所需：
    /// Microsoft 用 Log / OnDeviceCode；Offline 用 Username；Yggdrasil 用 ApiRoot + Email + Password。
    /// </summary>
    public sealed class AuthLoginRequest
    {
        public AccountType Type { get; set; } = AccountType.Offline;
        public string Username { get; set; } = "";
        public string ApiRoot { get; set; } = "";
        public string Email { get; set; } = "";
        public string Password { get; set; } = "";
        public Action<string>? Log { get; set; }
        public Action<string, string>? OnDeviceCode { get; set; }
    }

    /// <summary>认证内核里流转的唯一会话对象。UI 那边仍然写到 AccountService，保持旧代码可用。</summary>
    public sealed class AuthSession
    {
        public AccountType Type { get; set; } = AccountType.Offline;
        public string Username { get; set; } = "";
        public string Uuid { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string ClientToken { get; set; } = "";
        public string AuthServerUrl { get; set; } = "";
        public string SkinUrl { get; set; } = "";
        public DateTime ExpiresAtUtc { get; set; } = DateTime.MinValue;

        public bool IsExpired => ExpiresAtUtc != DateTime.MinValue && DateTime.UtcNow >= ExpiresAtUtc.AddMinutes(-2);
        public bool CanRefresh => !string.IsNullOrWhiteSpace(RefreshToken);
    }

    /// <summary>
    /// 认证模块契约。想加新的认证方式（统一通行证、自建鉴权站…）就实现它再 Register，
    /// 内核本身不认识任何具体协议。
    /// </summary>
    public interface IAuthProvider
    {
        string Id { get; }
        AccountType AccountType { get; }
        Task<AuthSession> LoginAsync(AuthLoginRequest request, CancellationToken ct);
        Task<AuthSession> RefreshAsync(AuthSession session, CancellationToken ct);
    }

    /// <summary>
    /// 微内核：只做四件事 —— 注册 provider、选 provider、管会话生命周期、把结果落盘。
    ///
    /// 边界（很重要）：
    ///   ✅ 能做的：MSA→XBL→XSTS→Minecraft 令牌链、令牌续期、会话注入给游戏进程。
    ///   ❌ 不能做的：替代 Mojang 的 sessionserver。进正版服时的会话校验是客户端拿 token
    ///      去 sessionserver.joinServer，由 Mojang 服务器判定的，本地无从伪造，也不需要伪造。
    /// </summary>
    public sealed class AuthKernel
    {
        public static AuthKernel Instance { get; } = new AuthKernel();

        private readonly Dictionary<AccountType, IAuthProvider> _providers = new();
        private readonly SemaphoreSlim _gate = new(1, 1);

        public AuthSession? Current { get; private set; }

        /// <summary>会话变化（登录/续期/登出）。注意可能在后台线程触发，订阅方自己切 UI 线程。</summary>
        public event EventHandler<AuthSession?>? SessionChanged;

        private AuthKernel() { }

        // ======================= 模块注册 =======================

        public AuthKernel Register(IAuthProvider provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            _providers[provider.AccountType] = provider;
            return this;
        }

        /// <summary>把内置三件套注册进来。用默认 provider 就调这一句。</summary>
        public AuthKernel UseDefaults()
        {
            Register(new MicrosoftAuthProvider());
            Register(new YggdrasilAuthProvider());
            Register(new OfflineAuthProvider());
            return this;
        }

        public bool Supports(AccountType type) => _providers.ContainsKey(type);

        private IAuthProvider GetProvider(AccountType type)
        {
            if (_providers.TryGetValue(type, out var p)) return p;
            throw new NotSupportedException($"没有注册 {type} 的认证模块。");
        }

        // ======================= 会话 =======================

        /// <summary>从配置文件恢复上次的会话（不联网）。返回是否恢复成功。</summary>
        public bool RestoreFromConfig()
        {
            try
            {
                var cfg = ConfigService.Load();

                if (cfg.AccountType == AccountType.Offline && string.IsNullOrWhiteSpace(cfg.AccountUsername))
                    return false;

                Current = new AuthSession
                {
                    Type = cfg.AccountType,
                    Username = string.IsNullOrWhiteSpace(cfg.AccountUsername) ? "Steve" : cfg.AccountUsername,
                    Uuid = cfg.AccountUuid,
                    AccessToken = cfg.AccountAccessToken,
                    AuthServerUrl = cfg.AccountAuthServerUrl,
                    RefreshToken = cfg.AccountRefreshToken,
                    // 配置里不存过期时间，恢复时当作“可能已过期”，由 EnsureFreshAsync 去换
                    ExpiresAtUtc = DateTime.MinValue
                };

                return true;
            }
            catch { return false; }
        }

        /// <summary>交互式登录。成功后会写 Current、同步 AccountService、落盘。</summary>
        public async Task<AuthSession> LoginAsync(AuthLoginRequest request, CancellationToken ct = default)
        {
            var provider = GetProvider(request.Type);

            await _gate.WaitAsync(ct);
            try
            {
                var session = await provider.LoginAsync(request, ct);
                Apply(session);
                return session;
            }
            finally { _gate.Release(); }
        }

        /// <summary>
        /// 保证令牌新鲜：
        ///   force = true  → 启动游戏前，强制换一次（哪怕还没过期）
        ///   force = false → 启动启动器时，只有过期/未知才换
        /// 刷新失败时保留旧会话，不抛异常（真正失效会在启动游戏时暴露）。
        /// </summary>
        public async Task<bool> EnsureFreshAsync(bool force, Action<string>? log = null, CancellationToken ct = default)
        {
            if (Current == null) RestoreFromConfig();
            if (Current == null) return false;
            if (Current.Type != AccountType.Microsoft) return true;
            if (!Current.CanRefresh) return !string.IsNullOrEmpty(Current.AccessToken);

            if (!force && !Current.IsExpired && !string.IsNullOrEmpty(Current.AccessToken))
                return true;

            await _gate.WaitAsync(ct);
            try
            {
                // 双重检查：等锁期间可能已经有人刷过了
                if (!force && !Current.IsExpired && !string.IsNullOrEmpty(Current.AccessToken)) return true;

                var provider = GetProvider(AccountType.Microsoft);
                var fresh = await provider.RefreshAsync(Current, ct);

                // 微软会轮换 refresh_token，新的优先；旧的留着兜底
                if (string.IsNullOrWhiteSpace(fresh.RefreshToken)) fresh.RefreshToken = Current.RefreshToken;

                Apply(fresh);
                log?.Invoke($"[Auth] 令牌已续期：{fresh.Username}");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Auth] 令牌续期失败：{ex.Message}");
                return false;
            }
            finally { _gate.Release(); }
        }

        /// <summary>登出：清空会话与配置，并切回离线。</summary>
        public void SignOut(string offlineName = "Steve")
        {
            Current = new AuthSession
            {
                Type = AccountType.Offline,
                Username = string.IsNullOrWhiteSpace(offlineName) ? "Steve" : offlineName,
                Uuid = ""
            };
            Apply(Current);
        }

        /// <summary>把会话同步到 AccountService（UI 靠它刷新头像/名称）并写配置。</summary>
        private void Apply(AuthSession session)
        {
            Current = session;

            AccountService.Current.Type = session.Type;
            AccountService.Current.Username = string.IsNullOrWhiteSpace(session.Username) ? "Steve" : session.Username;
            AccountService.Current.Uuid = session.Uuid;
            AccountService.Current.AccessToken = session.AccessToken;
            AccountService.Current.AuthServerUrl = session.AuthServerUrl;

            try
            {
                var cfg = ConfigService.Load();
                cfg.AccountType = session.Type;
                cfg.AccountUsername = AccountService.Current.Username;
                cfg.AccountUuid = session.Uuid;
                cfg.AccountAccessToken = session.AccessToken;
                cfg.AccountAuthServerUrl = session.AuthServerUrl;
                cfg.AccountRefreshToken = session.RefreshToken;
                ConfigService.Save(cfg);
            }
            catch { }

            SessionChanged?.Invoke(this, session);
        }
    }

    // ======================= 内置模块 =======================

    /// <summary>微软正版。真正的协议细节都在 MicrosoftAuthService 里，这里只做适配。</summary>
    public sealed class MicrosoftAuthProvider : IAuthProvider
    {
        public string Id => "microsoft";
        public AccountType AccountType => AccountType.Microsoft;

        public async Task<AuthSession> LoginAsync(AuthLoginRequest request, CancellationToken ct)
        {
            var result = await MicrosoftAuthService.LoginAsync(
                log => request.Log?.Invoke(log),
                request.OnDeviceCode,
                ct);

            return new AuthSession
            {
                Type = AccountType.Microsoft,
                Username = result.Username,
                Uuid = result.Uuid.Replace("-", "").ToLowerInvariant(),
                AccessToken = result.AccessToken,
                RefreshToken = result.RefreshToken,
                SkinUrl = result.SkinUrl,
                ExpiresAtUtc = result.ExpiresAtUtc
            };
        }

        public async Task<AuthSession> RefreshAsync(AuthSession session, CancellationToken ct)
        {
            if (!session.CanRefresh) throw new InvalidOperationException("没有 refresh_token，需要重新登录。");

            var result = await MicrosoftAuthService.RefreshAsync(session.RefreshToken, _ => { }, ct);

            return new AuthSession
            {
                Type = AccountType.Microsoft,
                Username = result.Username,
                Uuid = result.Uuid.Replace("-", "").ToLowerInvariant(),
                AccessToken = result.AccessToken,
                RefreshToken = string.IsNullOrWhiteSpace(result.RefreshToken) ? session.RefreshToken : result.RefreshToken,
                SkinUrl = result.SkinUrl,
                ExpiresAtUtc = result.ExpiresAtUtc
            };
        }
    }

    /// <summary>第三方皮肤站（authlib-injector / Yggdrasil）。refresh 用的就是 accessToken + clientToken。</summary>
    public sealed class YggdrasilAuthProvider : IAuthProvider
    {
        public string Id => "yggdrasil";
        public AccountType AccountType => AccountType.ThirdParty;

        public async Task<AuthSession> LoginAsync(AuthLoginRequest request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.ApiRoot) ||
                string.IsNullOrWhiteSpace(request.Email) ||
                string.IsNullOrWhiteSpace(request.Password))
                throw new ArgumentException("认证服务器、账号、密码都不能为空。");

            var (result, profiles) = await ThirdPartyAuthService.LoginAsync(
                request.ApiRoot, request.Email, request.Password,
                log => request.Log?.Invoke(log));

            if (result == null) throw new Exception("认证服务器没有返回结果。");

            if (string.IsNullOrWhiteSpace(result.Username))
            {
                var names = profiles.Count > 0 ? string.Join("、", profiles.ConvertAll(p => p.Name)) : "（无）";
                throw new Exception($"该账号下有多个角色（{names}），请在账户弹窗里手动选择角色。");
            }

            return new AuthSession
            {
                Type = AccountType.ThirdParty,
                Username = result.Username,
                Uuid = result.Uuid,
                AccessToken = result.AccessToken,
                ClientToken = result.ClientToken,
                AuthServerUrl = request.ApiRoot
            };
        }

        public async Task<AuthSession> RefreshAsync(AuthSession session, CancellationToken ct)
        {
            var result = await ThirdPartyAuthService.RefreshAsync(
                session.AuthServerUrl, session.AccessToken, session.ClientToken, _ => { });

            return new AuthSession
            {
                Type = AccountType.ThirdParty,
                Username = string.IsNullOrWhiteSpace(result.Username) ? session.Username : result.Username,
                Uuid = string.IsNullOrWhiteSpace(result.Uuid) ? session.Uuid : result.Uuid,
                AccessToken = result.AccessToken,
                ClientToken = string.IsNullOrWhiteSpace(result.ClientToken) ? session.ClientToken : result.ClientToken,
                AuthServerUrl = session.AuthServerUrl
            };
        }
    }

    /// <summary>离线账户。没有令牌，只算一个稳定的 UUID。</summary>
    public sealed class OfflineAuthProvider : IAuthProvider
    {
        public string Id => "offline";
        public AccountType AccountType => AccountType.Offline;

        public Task<AuthSession> LoginAsync(AuthLoginRequest request, CancellationToken ct)
        {
            var name = string.IsNullOrWhiteSpace(request.Username) ? "Steve" : request.Username.Trim();
            if (name.Length > 16) name = name.Substring(0, 16);

            return Task.FromResult(new AuthSession
            {
                Type = AccountType.Offline,
                Username = name,
                Uuid = AccountService.GetOfflineUuid(name),
                AccessToken = ""
            });
        }

        public Task<AuthSession> RefreshAsync(AuthSession session, CancellationToken ct) => Task.FromResult(session);
    }
}
