using System;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    public enum OnlineRoomState
    {
        Idle,       // 没联机
        Hosting,    // 正在建房
        Joining,    // 正在进房
        InRoom,     // 已在房里
        Error       // 出错了，看 LastError
    }

    /// <summary>一个联机房间。注意：这只是启动器侧的信息，不是局域网服务器本身。</summary>
    public class OnlineRoomInfo
    {
        public string RoomCode { get; set; } = "";      // 给玩家分享的房号
        public string HostName { get; set; } = "";      // 房主昵称
        public string Address { get; set; } = "";       // 实际连接地址，如 127.0.0.1
        public int Port { get; set; }                   // 实际端口
        public bool IsHost { get; set; }
        public string? InviteLink { get; set; }         // 陶瓦可能给一条分享链接，先留着

        public bool IsReady => !string.IsNullOrWhiteSpace(Address) && Port > 0;
    }

    public class OnlinePlayerInfo
    {
        public string Name { get; set; } = "";
        public bool IsHost { get; set; }
    }

    /// <summary>
    /// 联机服务抽象。以后接别的联机方案（不只陶瓦）时，再写一个实现替换即可，UI 和启动侧不用动。
    /// </summary>
    public interface IOnlineService : IDisposable
    {
        OnlineRoomState State { get; }
        OnlineRoomInfo? CurrentRoom { get; }
        string LastError { get; }

        event EventHandler<OnlineRoomState>? StateChanged;
        event EventHandler<OnlinePlayerInfo>? PlayerJoined;
        event EventHandler? RoomClosed;

        Task<OnlineRoomInfo> CreateRoomAsync(string playerName, int maxPlayers = 8, CancellationToken ct = default);
        Task<OnlineRoomInfo> JoinRoomAsync(string codeOrLink, string playerName, CancellationToken ct = default);
        Task LeaveAsync();

        /// <summary>把房间信息拼成游戏启动参数，GameLauncher 直接追加到 extra args 里。</summary>
        string BuildLaunchArguments(OnlineRoomInfo room);
    }

    /// <summary>
    /// 陶瓦联机（Terracotta）的预留实现。
    ///
    /// 现在只把骨架立起来：状态机、事件、参数注入都通，网络请求一律不真发。
    /// 等陶瓦的接口/协议确认后，只需要动 ApiBase + Create/Join/Leave 三个方法，
    /// 上层（房间页、GameLauncher）不用改。
    ///
    /// 已知待确认（不要凭猜写字段名）：
    /// - 创建房间的 HTTP 端点和鉴权方式
    /// - 房号 / 邀请链接的格式
    /// - 玩家进出房间是靠轮询还是 WebSocket
    /// - 房主断开后房间的存活时间
    /// </summary>
    public sealed class TerracottaOnlineService : IOnlineService
    {
        // 陶瓦服务端地址，确认后填这里；留空时所有操作直接返回「未接入」
        private const string ApiBase = "";

        private OnlineRoomState _state = OnlineRoomState.Idle;

        public OnlineRoomState State => _state;
        public OnlineRoomInfo? CurrentRoom { get; private set; }
        public string LastError { get; private set; } = "";

        public event EventHandler<OnlineRoomState>? StateChanged;
        public event EventHandler<OnlinePlayerInfo>? PlayerJoined;
        public event EventHandler? RoomClosed;

        private void SetState(OnlineRoomState state)
        {
            _state = state;
            StateChanged?.Invoke(this, state);
        }

        public async Task<OnlineRoomInfo> CreateRoomAsync(string playerName, int maxPlayers = 8, CancellationToken ct = default)
        {
            LastError = "";
            SetState(OnlineRoomState.Hosting);

            try
            {
                EnsureConfigured();

                // TODO: 调陶瓦建房接口，拿到房号与实际端口后填进 room
                await Task.CompletedTask;

                var room = new OnlineRoomInfo
                {
                    RoomCode = "",
                    HostName = playerName,
                    Address = "127.0.0.1",
                    Port = 0,
                    IsHost = true
                };

                CurrentRoom = room;
                SetState(OnlineRoomState.InRoom);
                return room;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                SetState(OnlineRoomState.Error);
                throw;
            }
        }

        public async Task<OnlineRoomInfo> JoinRoomAsync(string codeOrLink, string playerName, CancellationToken ct = default)
        {
            LastError = "";
            SetState(OnlineRoomState.Joining);

            try
            {
                EnsureConfigured();

                if (string.IsNullOrWhiteSpace(codeOrLink))
                    throw new ArgumentException("房号/邀请链接不能为空", nameof(codeOrLink));

                // TODO: 调陶瓦进房接口，本地会拿到一个 127.0.0.1:端口 的代理地址
                await Task.CompletedTask;

                var room = new OnlineRoomInfo
                {
                    RoomCode = codeOrLink.Trim(),
                    HostName = "",
                    Address = "127.0.0.1",
                    Port = 0,
                    IsHost = false
                };

                CurrentRoom = room;
                SetState(OnlineRoomState.InRoom);
                return room;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                SetState(OnlineRoomState.Error);
                throw;
            }
        }

        public Task LeaveAsync()
        {
            try
            {
                // TODO: 通知陶瓦释放房间/断开连接
                CurrentRoom = null;
                RoomClosed?.Invoke(this, EventArgs.Empty);
                SetState(OnlineRoomState.Idle);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                SetState(OnlineRoomState.Error);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 陶瓦进房后，游戏要连的是本机那个代理端口，所以直接给 --server/--port。
        /// 房间没准备好就返回空串，别给游戏塞半截参数。
        /// </summary>
        public string BuildLaunchArguments(OnlineRoomInfo room)
        {
            if (room == null || !room.IsReady) return "";
            return $"--server {room.Address} --port {room.Port}";
        }

        private static void EnsureConfigured()
        {
            if (string.IsNullOrWhiteSpace(ApiBase))
                throw new NotSupportedException("陶瓦联机还没接入：接口地址待确认（见 TerracottaOnlineService.ApiBase）");
        }

        // 预留给将来的推送：轮询或 WebSocket 收到玩家加入时调这个
        private void RaisePlayerJoined(string name, bool isHost)
            => PlayerJoined?.Invoke(this, new OnlinePlayerInfo { Name = name, IsHost = isHost });

        public void Dispose()
        {
            // 不阻塞等待：LeaveAsync 将来可能是真网络请求，UI 线程上 GetResult() 会死锁
            try { _ = LeaveAsync(); } catch { }
        }
    }

    /// <summary>
    /// 全局唯一的联机服务入口。UI 侧拿 OnlineServices.Current，别自己 new。
    /// </summary>
    public static class OnlineServices
    {
        private static IOnlineService? _current;

        public static IOnlineService Current => _current ??= new TerracottaOnlineService();

        /// <summary>换实现用（测试/以后接别的联机方案），旧实例会被释放。</summary>
        public static void Use(IOnlineService service)
        {
            if (ReferenceEquals(_current, service)) return;

            try { _current?.Dispose(); } catch { }
            _current = service;
        }

        public static bool HasRoom => Current.CurrentRoom != null;
    }
}
