using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 登录结果。第三方（Yggdrasil）认证只会填 Username / Uuid / AccessToken / ClientToken，
    /// 微软正版会额外填 RefreshToken / SkinUrl。
    /// </summary>
    public class MicrosoftAuthResult
    {
        public string Username { get; set; } = "";
        public string Uuid { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string ClientToken { get; set; } = "";

        /// <summary>MSA 的 refresh_token。存起来下次就能免密续登，有效期通常 90 天。</summary>
        public string RefreshToken { get; set; } = "";

        /// <summary>Minecraft access_token 的过期时间（UTC）。官方给 24 小时。</summary>
        public DateTime ExpiresAtUtc { get; set; } = DateTime.MinValue;

        /// <summary>皮肤地址（profile.skins[0].url），没有就是空。</summary>
        public string SkinUrl { get; set; } = "";
    }

    /// <summary>
    /// 微软正版登录。走 OAuth 2.0 设备代码流程（device code），不需要内嵌浏览器、不需要回调端口。
    ///
    /// 令牌链：
    ///   MSA access_token
    ///     → XBL Token + uhs（user.auth.xboxlive.com）
    ///       → XSTS Token（xsts.auth.xboxlive.com）
    ///         → Minecraft access_token（api.minecraftservices.com/authentication/login_with_xbox）
    ///           → 玩家档案 uuid / name（api.minecraftservices.com/minecraft/profile）
    /// </summary>
    public static class MicrosoftAuthService
    {
        /// <summary>
        /// 公共客户端 ID。这里用的是 Prism Launcher 公开的 ID，开源启动器通用做法；
        /// 想换自己的就去 Azure Portal 注册一个「移动和桌面应用」，打开「允许公共客户端流」，
        /// 把 ID 填到这里即可（scope 不变）。
        /// </summary>
        /// <summary>换 token 用的应用 ID。领域服要求启动参数里的 clientId 跟它一致。</summary>
        public const string ClientId = "c36a9fb6-4f2a-41ff-90bd-ae7cc92031eb";

        private const string Scope = "XboxLive.signin offline_access";

        private const string DeviceCodeEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
        private const string TokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
        private const string XblEndpoint = "https://user.auth.xboxlive.com/user/authenticate";
        private const string XstsEndpoint = "https://xsts.auth.xboxlive.com/xsts/authorize";
        private const string McLoginEndpoint = "https://api.minecraftservices.com/authentication/login_with_xbox";
        private const string McProfileEndpoint = "https://api.minecraftservices.com/minecraft/profile";

        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "WML-Launcher/1.0 (WML)");
            return http;
        }

        // ======================= 对外入口 =======================

        /// <summary>
        /// 交互式登录：弹出设备代码，让用户在浏览器里输码授权。
        /// onDeviceCode(userCode, verificationUri) 用来把码显示到界面上。
        /// </summary>
        public static async Task<MicrosoftAuthResult> LoginAsync(
            Action<string> log,
            Action<string, string>? onDeviceCode = null,
            CancellationToken cancellationToken = default)
        {
            log?.Invoke("[MSAuth] 开始微软登录（设备代码流程）");

            var info = await RequestDeviceCodeAsync(log, cancellationToken);

            onDeviceCode?.Invoke(info.UserCode, info.VerificationUri);
            log?.Invoke($"[MSAuth] 请在浏览器打开 {info.VerificationUri}，输入代码 {info.UserCode}");

            // 浏览器由 UI 层负责打开（延迟 1 秒、并保证只开一个标签页）。
            // 服务层再开一次就会变成两个标签页。

            var (msaToken, refreshToken) = await PollForTokenAsync(info, log, cancellationToken);
            log?.Invoke("[MSAuth] MSA access_token 到手");

            return await ExchangeAsync(msaToken, refreshToken, log, cancellationToken);
        }

        /// <summary>
        /// 内嵌窗口登录用：窗口从 http://localhost:端口 回调里拿到了授权码，
        /// 这里用授权码换 MSA 令牌（同时拿到 refresh_token），再走 XBL → XSTS → Minecraft。
        /// </summary>
        public static async Task<MicrosoftAuthResult> LoginWithAuthCodeAsync(
            string code,
            string redirectUri,
            Action<string> log,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("授权码为空。", nameof(code));

            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["scope"] = "openid profile offline_access XboxLive.signin"
            });

            using var resp = await Http.PostAsync(TokenEndpoint, form, cancellationToken);
            var json = await resp.Content.ReadAsStringAsync(cancellationToken);

            if (!resp.IsSuccessStatusCode)
            {
                var err = TryGetString(json, "error") ?? "unknown_error";
                var desc = TryGetString(json, "error_description") ?? json;
                log?.Invoke($"[MSAuth] 授权码换令牌失败：{err}");
                throw new Exception($"授权码换令牌失败（{err}）：{desc}");
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var msaToken = TryGetString(root, "access_token") ?? throw new Exception("access_token 缺失");
            var refresh = TryGetString(root, "refresh_token") ?? "";

            log?.Invoke("[MSAuth] 已取得 MSA access_token，开始换取 Xbox / Minecraft 令牌");
            return await ExchangeAsync(msaToken, refresh, log, cancellationToken);
        }

        /// <summary>
        /// 免密续登：手上存着 refresh_token 就直接换新的一套令牌，用户什么都不用点。
        /// refresh_token 失效（invalid_grant）会抛异常，让上层回退到 LoginAsync。
        /// </summary>
        public static async Task<MicrosoftAuthResult> RefreshAsync(
            string refreshToken,
            Action<string> log,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(refreshToken))
                throw new ArgumentException("refresh_token 为空，需要重新登录。", nameof(refreshToken));

            log?.Invoke("[MSAuth] 使用 refresh_token 续登");

            var form = new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["scope"] = Scope
            };

            using var resp = await Http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), cancellationToken);
            var json = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
            {
                var error = TryGetString(json, "error");
                if (error == "invalid_grant")
                    throw new InvalidOperationException("登录已过期（refresh_token 失效），请重新登录。");
                throw new Exception($"续登失败：{error}\n{json}");
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var msaToken = TryGetString(root, "access_token") ?? "";
            if (string.IsNullOrEmpty(msaToken)) throw new Exception("续登返回的 access_token 为空。");

            // 微软可能轮换 refresh_token，新的优先
            var newRefresh = TryGetString(root, "refresh_token");
            if (string.IsNullOrWhiteSpace(newRefresh)) newRefresh = refreshToken;

            return await ExchangeAsync(msaToken, newRefresh!, log, cancellationToken);
        }

        /// <summary>
        /// 有 refresh_token 就自动续登，没有或过期就退回交互式登录。
        /// </summary>
        public static async Task<MicrosoftAuthResult> EnsureLoginAsync(
            string? refreshToken,
            Action<string> log,
            Action<string, string>? onDeviceCode = null,
            CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                try
                {
                    return await RefreshAsync(refreshToken!, log, cancellationToken);
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[MSAuth] 续登失败，转交互式登录：{ex.Message}");
                }
            }

            return await LoginAsync(log, onDeviceCode, cancellationToken);
        }

        // ======================= 设备代码 =======================

        private class DeviceCodeInfo
        {
            public string DeviceCode { get; set; } = "";
            public string UserCode { get; set; } = "";
            public string VerificationUri { get; set; } = "";
            public int Interval { get; set; } = 5;
            public int ExpiresIn { get; set; } = 900;
        }

        private static async Task<DeviceCodeInfo> RequestDeviceCodeAsync(Action<string> log, CancellationToken ct)
        {
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["scope"] = Scope
            });

            using var resp = await Http.PostAsync(DeviceCodeEndpoint, form, ct);
            var json = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception($"申请设备代码失败（HTTP {(int)resp.StatusCode}）：{json}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            return new DeviceCodeInfo
            {
                DeviceCode = TryGetString(root, "device_code") ?? throw new Exception("device_code 缺失"),
                UserCode = TryGetString(root, "user_code") ?? throw new Exception("user_code 缺失"),
                VerificationUri = TryGetString(root, "verification_uri") ?? "https://microsoft.com/link",
                Interval = TryGetInt(root, "interval") ?? 5,
                ExpiresIn = TryGetInt(root, "expires_in") ?? 900
            };
        }

        private static async Task<(string accessToken, string refreshToken)> PollForTokenAsync(
            DeviceCodeInfo info, Action<string> log, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(info.ExpiresIn);
            int interval = Math.Max(info.Interval, 5);
            int rounds = 0;

            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(interval * 1000, ct);

                var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = ClientId,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["device_code"] = info.DeviceCode
                });

                using var resp = await Http.PostAsync(TokenEndpoint, form, ct);
                var json = await resp.Content.ReadAsStringAsync();

                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    var access = TryGetString(root, "access_token") ?? throw new Exception("access_token 缺失");
                    var refresh = TryGetString(root, "refresh_token") ?? "";
                    return (access, refresh);
                }

                var error = TryGetString(json, "error") ?? "";

                switch (error)
                {
                    case "authorization_pending":
                        break;

                    case "slow_down":
                        interval += 5;
                        log?.Invoke("[MSAuth] 轮询过快，放慢到 " + interval + " 秒");
                        break;

                    case "expired_token":
                        throw new Exception("设备代码已过期，请重新登录。");

                    case "authorization_declined":
                        throw new Exception("你在浏览器里拒绝了授权。");

                    case "bad_verification_code":
                        throw new Exception("设备代码无效，请重新登录。");

                    default:
                        throw new Exception($"登录轮询失败（{error}）：{json}");
                }

                rounds++;
                if (rounds % 6 == 0) log?.Invoke("[MSAuth] 仍在等待浏览器授权…");
            }

            throw new Exception("等待授权超时，请重新登录。");
        }

        // ======================= XBL / XSTS / Minecraft =======================

        private static async Task<MicrosoftAuthResult> ExchangeAsync(
            string msaAccessToken, string refreshToken, Action<string> log, CancellationToken ct)
        {
            var (xblToken, userHash) = await AuthenticateXboxLiveAsync(msaAccessToken, log, ct);
            var xstsToken = await AuthorizeXstsAsync(xblToken, log, ct);
            var (mcToken, expiresAt) = await LoginMinecraftAsync(xstsToken, userHash, log, ct);
            var (uuid, name, skinUrl) = await GetProfileAsync(mcToken, log, ct);

            log?.Invoke($"[MSAuth] 登录成功：{name} ({uuid})");

            return new MicrosoftAuthResult
            {
                Username = name,
                Uuid = uuid,
                AccessToken = mcToken,
                RefreshToken = refreshToken,
                ExpiresAtUtc = expiresAt,
                SkinUrl = skinUrl
            };
        }

        private static async Task<(string token, string userHash)> AuthenticateXboxLiveAsync(
            string msaAccessToken, Action<string> log, CancellationToken ct)
        {
            var payload = new
            {
                Properties = new
                {
                    AuthMethod = "RPS",
                    SiteName = "user.auth.xboxlive.com",
                    // 2022 年后 d= 前缀不再需要，但带上也不报错；这里按旧写法，兼容性最好
                    RpsTicket = "d=" + msaAccessToken
                },
                RelyingParty = "http://auth.xboxlive.com",
                TokenType = "JWT"
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, XblEndpoint)
            {
                Content = JsonContent(payload)
            };
            req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");

            using var resp = await Http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception($"XBL 认证失败（HTTP {(int)resp.StatusCode}）：{json}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var token = TryGetString(root, "Token") ?? throw new Exception("XBL Token 为空");

            string userHash = "";
            if (root.TryGetProperty("DisplayClaims", out var dc) &&
                dc.TryGetProperty("xui", out var xui) && xui.GetArrayLength() > 0)
                userHash = TryGetString(xui[0], "uhs") ?? "";

            if (string.IsNullOrEmpty(userHash)) throw new Exception("XBL uhs 为空");

            log?.Invoke("[MSAuth] XBL Token 到手");
            return (token, userHash);
        }

        private static async Task<string> AuthorizeXstsAsync(string xblToken, Action<string> log, CancellationToken ct)
        {
            var payload = new
            {
                Properties = new
                {
                    SandboxId = "RETAIL",
                    UserTokens = new[] { xblToken }
                },
                RelyingParty = "rp://api.minecraftservices.com/",
                TokenType = "JWT"
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, XstsEndpoint)
            {
                Content = JsonContent(payload)
            };
            req.Headers.TryAddWithoutValidation("x-xbl-contract-version", "1");

            using var resp = await Http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception(DescribeXstsError(json, (int)resp.StatusCode));

            using var doc = JsonDocument.Parse(json);
            var token = TryGetString(doc.RootElement, "Token") ?? throw new Exception("XSTS Token 为空");

            log?.Invoke("[MSAuth] XSTS Token 到手");
            return token;
        }

        private static string DescribeXstsError(string json, int status)
        {
            if (status == 401)
            {
                long code = 0;
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("XErr", out var xerr)) code = xerr.GetInt64();
                }
                catch { }

                return code switch
                {
                    2148916233 => "这个微软账号还没注册 Xbox 账户，先去 xbox.com 建一个（免费）。",
                    2148916235 => "该账号所在地区被 Xbox Live 限制，需要换地区或换号。",
                    2148916236 => "该账号需要完成成人验证。",
                    2148916237 => "该账号被限制登录 Xbox Live。",
                    2148916238 => "该账号未满 18 岁，需要家长账号同意（加进家庭组）。",
                    _ => $"XSTS 认证被拒绝（XErr={code}）：{json}"
                };
            }

            return $"XSTS 认证失败（HTTP {status}）：{json}";
        }

        private static async Task<(string token, DateTime expiresAt)> LoginMinecraftAsync(
            string xstsToken, string userHash, Action<string> log, CancellationToken ct)
        {
            var payload = new { identityToken = $"XBL3.0 x={userHash};{xstsToken}" };

            using var resp = await Http.PostAsync(McLoginEndpoint, JsonContent(payload), ct);
            var json = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                throw new Exception($"Minecraft 登录失败（HTTP {(int)resp.StatusCode}）：{json}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var token = TryGetString(root, "access_token") ?? throw new Exception("Minecraft access_token 为空");
            int expiresIn = TryGetInt(root, "expires_in") ?? 86400;

            log?.Invoke("[MSAuth] Minecraft access_token 到手（" + expiresIn + " 秒有效）");
            return (token, DateTime.UtcNow.AddSeconds(expiresIn));
        }

        private static async Task<(string uuid, string name, string skinUrl)> GetProfileAsync(
            string mcToken, Action<string> log, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, McProfileEndpoint);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", mcToken);

            using var resp = await Http.SendAsync(req, ct);
            var json = await resp.Content.ReadAsStringAsync();

            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new Exception("这个微软账号没有 Minecraft Java 版（或没买过正版）。");

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new Exception("Minecraft 令牌被拒绝，可能已过期，请重新登录。");

            if (!resp.IsSuccessStatusCode)
                throw new Exception($"取玩家档案失败（HTTP {(int)resp.StatusCode}）：{json}");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var uuid = TryGetString(root, "id") ?? throw new Exception("档案里没有 UUID");
            var name = TryGetString(root, "name") ?? throw new Exception("档案里没有玩家名");

            string skinUrl = "";
            if (root.TryGetProperty("skins", out var skins) && skins.GetArrayLength() > 0)
                skinUrl = TryGetString(skins[0], "url") ?? "";

            log?.Invoke("[MSAuth] 玩家档案到手");
            return (uuid, name, skinUrl);
        }

        // ======================= 小工具 =======================

        private static StringContent JsonContent(object payload)
            => new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        private static string? TryGetString(JsonElement el, string name)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            if (!el.TryGetProperty(name, out var p)) return null;
            return p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }

        private static int? TryGetInt(JsonElement el, string name)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            if (!el.TryGetProperty(name, out var p)) return null;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)) return v;
            if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out var sv)) return sv;
            return null;
        }

        private static string? TryGetString(string json, string name)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return TryGetString(doc.RootElement, name);
            }
            catch { return null; }
        }

        private static void OpenBrowser(string url)
        {
            try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); }
            catch { }
        }
    }
}
