using TicketToRide.Shared;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed class Dispatcher
{
    const string Tag = "PHIEN";

    readonly SessionManager _sessions;
    readonly RoomManager _rooms;
    readonly AuthService _auth;
    readonly FriendService _friends;
    readonly MatchmakingService _matchmaking;
    readonly ServerOptions _options;
    readonly ServerLogger _log;
    readonly string? _serverMapVersion;

    public Dispatcher(SessionManager sessions, RoomManager rooms, AuthService auth, FriendService friends, MatchmakingService matchmaking, ServerOptions options, ServerLogger log)
    {
        _sessions = sessions;
        _rooms = rooms;
        _auth = auth;
        _friends = friends;
        _matchmaking = matchmaking;
        _options = options;
        _log = log;
        try { _serverMapVersion = MapData.Load().MapVersion; } catch { _serverMapVersion = null; }
    }

    public async Task Handle(Connection conn, string json)
    {
        try { await HandleCore(conn, json); }
        catch (Exception ex)
        {
            _log.Error("LOI", $"{conn.RemoteEndPoint} lỗi nội bộ khi xử lý thông điệp: {ex.Message}");
            Reply(conn, null, ErrorCodes.InternalError, "Lỗi nội bộ của server");
        }
    }

    async Task HandleCore(Connection conn, string json)
    {
        var msg = Message.Parse(json);
        if (msg == null || string.IsNullOrEmpty(msg.Type))
        {
            Reply(conn, null, ErrorCodes.BadMessage, "Thông điệp không hợp lệ");
            return;
        }
        // SEC-05 & SEC-06: Chặn reqId quá dài (>64 ký tự) hoặc chứa ký tự điều khiển
        if (!ServerSecurityGuard.IsValidReqId(msg.ReqId))
        {
            Reply(conn, null, ErrorCodes.BadMessage, "Mã reqId không hợp lệ");
            return;
        }
        if (msg.Version != Protocol.Version)
        {
            Reply(conn, msg.ReqId, ErrorCodes.UnsupportedVersion, $"Server dùng phiên bản giao thức {Protocol.Version}");
            return;
        }

        var session = conn.Session;
        if (session == null)
        {
            switch (msg.Type)
            {
                case MessageTypes.AuthRegister: await _auth.OnRegisterAsync(conn, msg); break;
                case MessageTypes.AuthLogin: await _auth.OnLoginAsync(conn, msg); break;
                case MessageTypes.AuthForgot: await _auth.OnForgotAsync(conn, msg); break;
                case MessageTypes.CheckUsername: await _auth.OnCheckUsernameAsync(conn, msg); break;
                case MessageTypes.Hello: await OnHelloAsync(conn, msg); break;
                case MessageTypes.Ping: conn.Enqueue(Message.Create(MessageTypes.Pong, null, msg.ReqId).ToJson()); break;
                case MessageTypes.Bye: conn.Close(); break;
                default:
                    var safeUnauthType = ServerSecurityGuard.SanitizeSingleLine(msg.Type, 64);
                    _log.Warn(Tag, $"{conn.RemoteEndPoint} gửi {safeUnauthType} khi chưa đăng nhập -> từ chối");
                    Reply(conn, msg.ReqId, ErrorCodes.AuthRequired, "Phải đăng nhập trước");
                    break;
            }
            return;
        }

        switch (msg.Type)
        {
            case MessageTypes.Hello: Reply(conn, msg.ReqId, ErrorCodes.AlreadyHello, "Đã HELLO rồi"); break;
            case MessageTypes.AuthLogin:
            case MessageTypes.AuthRegister:
            case MessageTypes.AuthForgot: Reply(conn, msg.ReqId, ErrorCodes.AlreadyLoggedIn, "Đang đăng nhập, hãy đăng xuất trước"); break;
            case MessageTypes.AuthLogout: _auth.OnLogout(conn, session, msg); break;
            case MessageTypes.GetProfile: await _auth.OnGetProfileAsync(conn, session, msg); break;
            case MessageTypes.FriendList:
            case MessageTypes.FriendAdd:
            case MessageTypes.FriendRespond:
            case MessageTypes.FriendRemove:
            case MessageTypes.FriendHistory:
            case MessageTypes.FriendInvite:
            case MessageTypes.FriendChat:
                await _friends.HandleAsync(conn, session, msg);
                break;
            case MessageTypes.Ping:
                _sessions.Renew(session);
                conn.Enqueue(Message.Create(MessageTypes.Pong, null, msg.ReqId).ToJson());
                break;
            case MessageTypes.Bye: conn.Close(); break;
            case MessageTypes.FindMatch: OnFindMatch(conn, session, msg); break;
            case MessageTypes.CancelMatch: OnCancelMatch(conn, session, msg); break;
            case MessageTypes.CreateRoom: OnCreateRoom(conn, session, msg); break;
            case MessageTypes.JoinRoom: OnJoinRoom(conn, session, msg); break;
            case MessageTypes.SetReady:
            case MessageTypes.StartGame:
            case MessageTypes.LeaveRoom:
            case MessageTypes.SyncRequest:
            case MessageTypes.RecoveryConfirm:
            case MessageTypes.KeepTickets:
            case MessageTypes.DrawCard:
            case MessageTypes.ClaimRoute:
            case MessageTypes.DrawTickets:
            case MessageTypes.Chat:
                Forward(conn, session, msg);
                break;
            default:
                var safeUnknownType = ServerSecurityGuard.SanitizeSingleLine(msg.Type, 64);
                Reply(conn, msg.ReqId, ErrorCodes.UnknownType, $"Không hỗ trợ thông điệp {safeUnknownType}");
                break;
        }
    }

    async Task OnHelloAsync(Connection conn, Message msg)
    {
        var p = msg.ReadPayload<HelloPayload>();
        if (p == null) { Reply(conn, msg.ReqId, ErrorCodes.BadPayload, "HELLO thiếu payload"); return; }

        if (_serverMapVersion != null &&
            !string.IsNullOrWhiteSpace(p.MapVersion) &&
            !string.Equals(p.MapVersion.Trim(), _serverMapVersion, StringComparison.OrdinalIgnoreCase))
        {
            var safeVer = ServerSecurityGuard.SanitizeSingleLine(p.MapVersion, 32);
            Reply(conn, msg.ReqId, ErrorCodes.MapVersionMismatch,
                $"Phiên bản bản đồ không khớp (Client: {safeVer}, Server: {_serverMapVersion})");
            return;
        }

        if (!string.IsNullOrWhiteSpace(p.ResumeToken))
        {
            var token = p.ResumeToken;
            var existing = _sessions.FindByToken(token);
            if (existing == null)
            {
                Reply(conn, msg.ReqId, ErrorCodes.ResumeRejected, "resumeToken không còn hiệu lực");
                return;
            }
            if (_sessions.IsExpired(existing))
            {
                _matchmaking.RemovePlayer(existing.PlayerId);
                _matchmaking.OnUserDisconnected(existing);
                _rooms.FindByPlayer(existing.PlayerId)?.Inbox.Writer.TryWrite(new MemberLoggedOut(existing.PlayerId));
                _sessions.Remove(existing, "token hết hạn khi nối lại");
                Reply(conn, msg.ReqId, ErrorCodes.TokenExpired, "resumeToken đã hết hạn, hãy đăng nhập lại");
                return;
            }

            var old = existing.Conn;
            existing.Conn = conn;
            conn.Session = existing;
            _sessions.Renew(existing);
            if (old != null && !ReferenceEquals(old, conn)) { old.Session = null; old.Close(); }

            var activeRoom = _rooms.FindByPlayer(existing.PlayerId);
            if (activeRoom != null)
                _matchmaking.RemovePlayer(existing.PlayerId);

            if (Guid.TryParse(existing.DbAccountId?.ToString(), out var dbAccountId) ||
                Guid.TryParse(existing.AccountId, out dbAccountId))
            {
                await _matchmaking.OnUserLoggedInAsync(dbAccountId, existing);
            }

            SendWelcome(conn, msg, existing, activeRoom);
            activeRoom?.Inbox.Writer.TryWrite(new ConnectionRestored(existing.PlayerId));
            return;
        }

        if (!_options.AllowAnonymous)
        {
            Reply(conn, msg.ReqId, ErrorCodes.AuthRequired, "Server yêu cầu đăng nhập (AUTH_LOGIN hoặc AUTH_REGISTER)");
            return;
        }

        // SEC-05 & SEC-06: Chặn tên rỗng, quá 20 ký tự hoặc chứa ký tự điều khiển / định dạng ẩn
        if (!ServerSecurityGuard.TryValidateUsername(p.PlayerName, out var name))
        {
            Reply(conn, msg.ReqId, ErrorCodes.BadPayload, $"Tên người chơi dài 1–{Protocol.MaxPlayerNameLength} ký tự và không chứa ký tự điều khiển");
            return;
        }

        var session = _sessions.Create(name);
        session.Conn = conn;
        conn.Session = session;
        SendWelcome(conn, msg, session, null);
    }

    static void SendWelcome(Connection conn, Message req, Session s, Room? activeRoom) =>
        conn.Enqueue(Message.Create(MessageTypes.Welcome,
            new WelcomePayload(
                s.PlayerId,
                s.ResumeToken,
                s.PlayerName,
                s.Email,
                (int)Math.Max(0, (s.ExpiresAtUtc - DateTime.UtcNow).TotalSeconds),
                activeRoom?.Code,
                activeRoom?.WireRoomStatus),
            req.ReqId).ToJson());

    void OnFindMatch(Connection conn, Session session, Message msg)
    {
        var p = msg.ReadPayload<FindMatchPayload>();
        var (ok, errCode, errText) = _matchmaking.Enqueue(session, p?.IsRanked ?? true);
        if (!ok) { Reply(conn, msg.ReqId, errCode, errText); return; }
        conn.Enqueue(Message.Create(MessageTypes.Ack, null, msg.ReqId).ToJson());
    }

    void OnCancelMatch(Connection conn, Session session, Message msg)
    {
        if (!_matchmaking.Cancel(session.PlayerId))
        {
            Reply(conn, msg.ReqId, ErrorCodes.NotInQueue, "Bạn không ở trong hàng chờ ghép trận");
            return;
        }
        conn.Enqueue(Message.Create(MessageTypes.Ack, null, msg.ReqId).ToJson());
    }

    void OnCreateRoom(Connection conn, Session session, Message msg)
    {
        if (_rooms.FindByPlayer(session.PlayerId) != null)
        {
            Reply(conn, msg.ReqId, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");
            return;
        }
        _matchmaking.RemovePlayer(session.PlayerId);
        var room = _rooms.Create(session);
        if (room == null)
        {
            Reply(conn, msg.ReqId, ErrorCodes.InternalError, "Không tạo được mã phòng");
            return;
        }
        room.Inbox.Writer.TryWrite(new ClientMessage(session, msg));
    }

    void OnJoinRoom(Connection conn, Session session, Message msg)
    {
        var code = msg.ReadPayload<JoinRoomPayload>()?.RoomCode?.Trim();
        if (string.IsNullOrEmpty(code)) { Reply(conn, msg.ReqId, ErrorCodes.BadPayload, "Thiếu roomCode"); return; }
        // SEC-05: Bắt buộc mã phòng gồm đúng 6 chữ số ASCII
        if (!ServerSecurityGuard.IsValidRoomCode(code)) { Reply(conn, msg.ReqId, ErrorCodes.BadPayload, "Mã phòng phải gồm đúng 6 chữ số"); return; }
        if (_rooms.FindByPlayer(session.PlayerId) != null)
        {
            Reply(conn, msg.ReqId, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");
            return;
        }
        var room = _rooms.Find(code);
        if (room == null)
        {
            Reply(conn, msg.ReqId, ErrorCodes.RoomNotFound, "Không tìm thấy phòng");
            return;
        }
        _matchmaking.RemovePlayer(session.PlayerId);
        if (!room.Inbox.Writer.TryWrite(new ClientMessage(session, msg)))
            Reply(conn, msg.ReqId, ErrorCodes.RoomNotFound, "Phòng đã đóng");
    }

    void Forward(Connection conn, Session session, Message msg)
    {
        var room = _rooms.FindByPlayer(session.PlayerId);
        if (room == null) { Reply(conn, msg.ReqId, ErrorCodes.NotInRoom, "Bạn không ở trong phòng"); return; }
        if (!room.Inbox.Writer.TryWrite(new ClientMessage(session, msg)))
            Reply(conn, msg.ReqId, ErrorCodes.RoomNotFound, "Phòng đã đóng");
    }

    static void Reply(Connection conn, string? reqId, string code, string text) =>
        conn.Enqueue(Message.Create(MessageTypes.Error, new ErrorPayload(code, text), reqId).ToJson());
}