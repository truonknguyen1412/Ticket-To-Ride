using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using TicketToRide.Shared;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed class GameServer
{
    readonly ServerOptions _options;
    readonly ServerLogger _log;
    readonly SessionManager _sessions;
    readonly SqlMatchPersistence _matchPersistence;
    readonly RoomManager _rooms;
    readonly MatchmakingService _matchmaking;
    readonly AccountStore _accounts;
    readonly AuthService _auth;
    readonly Dispatcher _dispatcher;
    readonly ConcurrentDictionary<Guid, Connection> _connections = new();

    TcpListener? _listener;
    CancellationTokenSource? _cts;
    Task? _acceptTask;
    Task? _watchdogTask;
    Task? _matchmakingTask;
    int _activeConnections;

    public GameServer(ServerOptions options, ServerLogger log)
    {
        _options = options;
        _log = log;
        _sessions = new SessionManager(log);
        _accounts = new AccountStore(options.SqlConnectionString);
        _matchPersistence = new SqlMatchPersistence(_accounts, options.SqlConnectionString, log);
        _rooms = new RoomManager(_sessions, _matchPersistence, log);
        _matchmaking = new MatchmakingService(_rooms, log, _accounts);

        IIdentityProvider? idp = options.FirebaseApiKey != null ? new FirebaseIdentityProvider(options.FirebaseApiKey) : null;
        _auth = new AuthService(_sessions, _rooms, _accounts, idp, log, _matchmaking);
        var friends = new FriendService(_sessions, _rooms, _accounts, log);
        _dispatcher = new Dispatcher(_sessions, _rooms, _auth, friends, _matchmaking, options, log);
    }

    public void Start()
    {
        if (_listener != null) throw new InvalidOperationException("Server đang chạy");

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, _options.Port);
        _listener.Start();

        _log.Ok("HE THONG", $"Server lắng nghe cổng {_options.Port} (trần {ServerSecurityGuard.MaxConnections} kết nối TCP)");
        try
        {
            _accounts.Initialize();
            _log.Ok("HE THONG", $"{_accounts.Description}: bảng Accounts đang có {_accounts.Count()} tài khoản");
        }
        catch (Exception ex)
        {
            _log.Error("HE THONG", $"Không kết nối được {_accounts.Description}: {ex.Message}");
            _log.Warn("HE THONG", "Đăng ký/đăng nhập sẽ bị từ chối (DB_UNAVAILABLE) cho tới khi SQL Server chạy được. " +
                                  "Kiểm tra chuỗi kết nối (--sql=... hoặc biến SQLSERVER_CONNECTION) hoặc chạy docs/sql/tao-bang-accounts.sql trong SSMS.");
        }
        _log.Info("HE THONG", $"Token phiên: sống {Protocol.TokenLifetimeHours} giờ, gia hạn khi nối lại hoặc nhận PING; sai xác thực {Protocol.MaxAuthFailures} lần thì đóng kết nối");
        if (_options.FirebaseApiKey != null)
            _log.Ok("HE THONG", $"Xác thực: Firebase (API key {ServerLogger.Mask(_options.FirebaseApiKey)})");
        else
            _log.Warn("HE THONG", "Chưa có FIREBASE_API_KEY -> đăng ký/đăng nhập/quên mật khẩu sẽ bị từ chối (AUTH_UNAVAILABLE)");
        if (_options.AllowAnonymous)
            _log.Warn("HE THONG", "Chế độ --dev: cho phép HELLO chỉ bằng tên, KHÔNG xác thực. Đừng dùng khi chạy thật.");

        var ct = _cts.Token;
        _acceptTask = AcceptLoopAsync(_listener, ct);
        _watchdogTask = WatchdogLoopAsync(ct);
        _matchmakingTask = MatchmakingLoopAsync(ct);
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        try { cts?.Cancel(); } catch { }

        _listener?.Stop();
        _listener = null;

        // SEC-07: Hủy timer và đóng sạch kênh Inbox của tất cả phòng đang quản lý
        _rooms.ShutdownAllRooms();

        foreach (var c in _connections.Values)
            c.Close();

        var pending = new[] { _acceptTask, _watchdogTask, _matchmakingTask }
            .Where(t => t != null)
            .Cast<Task>()
            .ToArray();

        if (pending.Length > 0)
        {
            try
            {
                if (Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(2)))
                    cts?.Dispose();
            }
            catch { }
        }
        else
        {
            cts?.Dispose();
        }

        _log.Info("HE THONG", "Server đã dừng");
    }

    /// <summary>
    /// Thực thi lệnh quản trị trực tiếp từ cửa sổ Console. Trả về false nếu người vận hành yêu cầu dừng server.
    /// </summary>
    public bool ExecuteConsoleCommand(string? raw)
    {
        var cmd = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(cmd)) return true;

        var parts = cmd.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        switch (parts[0].ToLowerInvariant())
        {
            case "/help":
                _log.Info("LENH", "Các lệnh hỗ trợ: /rooms | /watch <MaPhong|all> | /loglevel <debug|step|info|warn|error> | /clear | /stop");
                break;

            case "/rooms":
                var list = _rooms.GetAllRoomsSnapshot();
                _log.Info("LENH", $"Tổng số phòng đang quản lý: {list.Count} | Kết nối TCP: {_connections.Count}/{ServerSecurityGuard.MaxConnections} | Phiên online: {_sessions.Count}");
                foreach (var r in list)
                    _log.Info("LENH", $"  - Phòng {r.Code} | Trạng thái: {r.Status} | Người chơi: {r.MemberCount}/{Protocol.MaxPlayers} | StateVer: {r.StateVersion}");
                break;

            case "/watch":
                if (parts.Length < 2 || parts[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    _log.WatchRoomCode = null;
                    _log.Ok("LENH", "Đã tắt lọc phòng -> hiển thị log tất cả các phòng.");
                }
                else
                {
                    _log.WatchRoomCode = ServerSecurityGuard.SanitizeSingleLine(parts[1], 16);
                    _log.Ok("LENH", $"Chỉ hiển thị log chi tiết của phòng {_log.WatchRoomCode} (vẫn hiện Warn/Error toàn cục).");
                }
                break;

            case "/loglevel":
                if (parts.Length >= 2 && Enum.TryParse<LogKind>(parts[1].Trim(), true, out var lvl))
                {
                    _log.MinLevel = lvl;
                    _log.Ok("LENH", $"Đã đặt mức log tối thiểu: {lvl}");
                }
                else
                {
                    _log.Warn("LENH", "Cú pháp: /loglevel <debug|step|info|warn|error>");
                }
                break;

            case "/clear":
                Console.Clear();
                break;

            case "/stop":
            case "/exit":
                return false;

            default:
                _log.Warn("LENH", $"Không nhận diện được lệnh '{ServerSecurityGuard.SanitizeSingleLine(parts[0], 32)}'. Gõ /help để xem hướng dẫn.");
                break;
        }
        return true;
    }

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            // SEC-02: Chặn vượt trần tổng kết nối TCP nguyên tử
            int count = Interlocked.Increment(ref _activeConnections);
            if (count > ServerSecurityGuard.MaxConnections)
            {
                Interlocked.Decrement(ref _activeConnections);
                _log.Warn("KET NOI", $"Đạt trần {ServerSecurityGuard.MaxConnections} kết nối TCP -> từ chối {tcp.Client.RemoteEndPoint}");
                try { tcp.Close(); } catch { }
                continue;
            }

            _ = HandleClientAsync(tcp, ct);
        }
    }

    async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        Connection? conn = null;
        try
        {
            tcp.NoDelay = true;
            conn = new Connection(tcp);
            _connections[conn.Id] = conn;
            await conn.RunAsync(_dispatcher.Handle, ct);
        }
        catch (Exception)
        {
            try { tcp.Close(); } catch { }
        }
        finally
        {
            if (conn != null)
            {
                _connections.TryRemove(conn.Id, out _);
                OnClosed(conn);
            }
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    /// <summary>Một kết nối đóng: đẩy ConnectionLost vào phòng (không xóa người chơi ngay, còn ân hạn).</summary>
    void OnClosed(Connection conn)
    {
        var s = conn.Session;
        if (s == null) return;                              // chưa đăng nhập hoặc đã đăng xuất
        if (!ReferenceEquals(s.Conn, conn)) return;         // đã nối lại bằng kết nối khác

        _matchmaking.RemovePlayer(s.PlayerId);
        _matchmaking.OnUserDisconnected(s);
        s.Conn = null;
        var room = _rooms.FindByPlayer(s.PlayerId);
        if (room == null)
        {
            _log.Info("PHIEN", $"\"{s.PlayerName}\" ngắt kết nối khi không ở phòng (không đăng xuất)");
            _sessions.Remove(s, "mất kết nối khi không ở phòng");
            return;
        }

        _log.Warn("PHIEN", $"\"{s.PlayerName}\" mất kết nối khi ở phòng {room.Code}: giữ token {ServerLogger.Mask(s.ResumeToken)} để nối lại");
        room.Inbox.Writer.TryWrite(new ConnectionLost(s.PlayerId));
    }

    /// <summary>45 giây không có khung hợp lệ thì đóng kết nối (mục 4). Cũng dọn token & cooldown quên mật khẩu hết hạn.</summary>
    async Task WatchdogLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var limit = DateTime.UtcNow.AddSeconds(-Protocol.DeadAfterSeconds);
                foreach (var c in _connections.Values)
                {
                    if (c.LastSeenUtc < limit)
                    {
                        _log.Warn("KET NOI", $"{c.RemoteEndPoint} quá {Protocol.DeadAfterSeconds}s không hoạt động -> đóng");
                        c.Close();
                    }
                }
                _sessions.PurgeExpired();
                _auth.PurgeForgotCooldown(); // SEC-08: dọn các mục hết cooldown 60s
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task MatchmakingLoopAsync(CancellationToken ct)
    {
        // Quét mỗi 200ms để đồng hồ hiển thị & thời điểm nổ trận bám sát thời gian thực
        // (MatchmakingService chỉ gửi MatchStatus khi số giây hoặc sĩ số thực sự đổi nên không spam mạng)
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                _matchmaking.Tick();
            }
        }
        catch (OperationCanceledException) { }
    }
}