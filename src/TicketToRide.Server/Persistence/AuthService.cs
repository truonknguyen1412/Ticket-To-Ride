using System.Collections.Concurrent;
using System.Net.Mail;
using TicketToRide.Shared;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

/// <summary>
/// Bốn luồng xác thực: đăng ký, đăng nhập, quên mật khẩu, đăng xuất.
/// Mật khẩu chỉ đi giữa client và Firebase. Server nhận idToken của Firebase, nhờ Firebase xác minh,
/// rồi cấp token phiên của riêng server (resumeToken) và quản lý vòng đời token đó trong <see cref="SessionManager"/>.
/// Mỗi bước đều ghi ra console của máy chạy server.
/// </summary>
public sealed class AuthService
{
    const string TagReg = "DANG KY";
    const string TagLogin = "DANG NHAP";
    const string TagForgot = "QUEN MK";
    const string TagLogout = "DANG XUAT";
    const string TagProfile = "HO SO";

    readonly object _establishLock = new();
    readonly SessionManager _sessions;
    readonly RoomManager _rooms;
    readonly AccountStore _accounts;
    readonly IIdentityProvider? _idp;
    readonly ServerLogger _log;
    readonly MatchmakingService? _matchmaking;
    readonly ConcurrentDictionary<string, DateTime> _forgotAt = new();   // email -> lần xin gần nhất

    public AuthService(SessionManager sessions, RoomManager rooms, AccountStore accounts, IIdentityProvider? idp, ServerLogger log, MatchmakingService? matchmaking = null)
    {
        _sessions = sessions;
        _rooms = rooms;
        _accounts = accounts;
        _idp = idp;
        _log = log;
        _matchmaking = matchmaking;
    }

    /// <summary>Dọn các mục hết thời gian chờ quên mật khẩu để tránh rò RAM (SEC-08).</summary>
    public void PurgeForgotCooldown()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _forgotAt)
        {
            if ((now - kv.Value).TotalSeconds >= Protocol.ForgotCooldownSeconds)
                _forgotAt.TryRemove(new KeyValuePair<string, DateTime>(kv.Key, kv.Value));
        }
    }

    // ------------------------------------------------------------ đăng ký

    public async Task OnRegisterAsync(Connection conn, Message msg)
    {
        _log.Info(TagReg, $"{conn.RemoteEndPoint} gửi yêu cầu đăng ký");
        var p = msg.ReadPayload<AuthRegisterPayload>();

        if (!ServerSecurityGuard.TryValidateUsername(p?.Username, out var username))
        {
            Fail(conn, msg, TagReg, ErrorCodes.BadPayload, $"Tên hiển thị dài 1–{Protocol.MaxPlayerNameLength} ký tự và không chứa ký tự điều khiển");
            return;
        }
        try
        {
            if (await _accounts.UsernameExistsAsync(username))
            {
                Fail(conn, msg, TagReg, ErrorCodes.NameTaken, $"Tên \"{username}\" đã có người dùng, hãy chọn tên khác", countFailure: false);
                return;
            }
        }
        catch (Exception ex)
        {
            FailDb(conn, msg, TagReg, ex);
            return;
        }
        var user = await VerifyAsync(conn, msg, TagReg, p?.IdToken);
        if (user == null) return;

        AccountRecord account;
        try
        {
            var (created, record) = await _accounts.TryCreateAsync(user.Uid, user.Email, username);
            if (!created)
            {
                Fail(conn, msg, TagReg, ErrorCodes.AccountExists, "Tài khoản đã được đăng ký trên server, hãy đăng nhập");
                return;
            }
            account = record;
        }
        catch (Exception ex)
        {
            FailDb(conn, msg, TagReg, ex);
            return;
        }
        _log.Step(TagReg, $"Đã lưu hồ sơ vào SQL Server (bảng Accounts): \"{account.Username}\" <{account.Email}> uid={user.Uid}");

        var (session, activeRoom) = Establish(conn, account);
        if (session == null)
        {
            _log.Warn(TagReg, $"{conn.RemoteEndPoint} đã ngắt kết nối trước khi hoàn tất đăng ký");
            return;
        }
        conn.AuthFailures = 0;
        if (_matchmaking != null)
            await _matchmaking.OnUserLoggedInAsync(account.AccountId, session);
        if (conn.IsClosed || !ReferenceEquals(session.Conn, conn))
            return;

        SendWelcome(conn, msg, session, activeRoom);
        if (activeRoom != null)
            activeRoom.Inbox.Writer.TryWrite(new ConnectionRestored(session.PlayerId));
        _log.Ok(TagReg, $"Đăng ký thành công: \"{account.Username}\" <{account.Email}>, tự đăng nhập, token {ServerLogger.Mask(session.ResumeToken)}");
    }

    // ------------------------------------------------------------ kiểm tra trùng tên (trước khi tạo Firebase)

    public async Task OnCheckUsernameAsync(Connection conn, Message msg)
    {
        var raw = msg.ReadPayload<CheckUsernamePayload>()?.Username;
        if (!ServerSecurityGuard.TryValidateUsername(raw, out var name))
        {
            Fail(conn, msg, TagReg, ErrorCodes.BadPayload, $"Tên hiển thị dài 1–{Protocol.MaxPlayerNameLength} ký tự và không chứa ký tự điều khiển", countFailure: false);
            return;
        }
        try
        {
            if (await _accounts.UsernameExistsAsync(name))
            {
                Fail(conn, msg, TagReg, ErrorCodes.NameTaken, $"Tên \"{name}\" đã có người dùng, hãy chọn tên khác", countFailure: false);
                return;
            }
        }
        catch (Exception ex)
        {
            FailDb(conn, msg, TagReg, ex);
            return;
        }
        conn.Enqueue(Message.Create(MessageTypes.Ack, new AuthAckPayload("Tên hợp lệ"), msg.ReqId).ToJson());
    }

    // ------------------------------------------------------------ đăng nhập

    public async Task OnLoginAsync(Connection conn, Message msg)
    {
        _log.Info(TagLogin, $"{conn.RemoteEndPoint} gửi yêu cầu đăng nhập");
        var p = msg.ReadPayload<AuthLoginPayload>();

        var user = await VerifyAsync(conn, msg, TagLogin, p?.IdToken);
        if (user == null) return;

        AccountRecord account;
        bool created;
        try
        {
            (account, created) = await _accounts.RecordLoginAsync(user.Uid, user.Email, PickName(user));
        }
        catch (Exception ex)
        {
            FailDb(conn, msg, TagLogin, ex);
            return;
        }
        if (created)
            _log.Warn(TagLogin, $"uid={user.Uid} chưa có hồ sơ trên server (tạo trực tiếp ở Firebase) -> tự tạo hồ sơ \"{account.Username}\"");

        var (session, activeRoom) = Establish(conn, account);
        if (session == null)
        {
            _log.Warn(TagLogin, $"{conn.RemoteEndPoint} đã ngắt kết nối trước khi hoàn tất đăng nhập");
            return;
        }
        conn.AuthFailures = 0;
        if (_matchmaking != null)
            await _matchmaking.OnUserLoggedInAsync(account.AccountId, session);
        if (conn.IsClosed || !ReferenceEquals(session.Conn, conn))
            return;

        SendWelcome(conn, msg, session, activeRoom);
        if (activeRoom != null)
            activeRoom.Inbox.Writer.TryWrite(new ConnectionRestored(session.PlayerId));
        _log.Ok(TagLogin, $"Đăng nhập thành công: \"{account.Username}\" <{account.Email}>, lần thứ {account.LoginCount}, token {ServerLogger.Mask(session.ResumeToken)}");
    }

    // ------------------------------------------------------------ quên mật khẩu

    public async Task OnForgotAsync(Connection conn, Message msg)
    {
        _log.Info(TagForgot, $"{conn.RemoteEndPoint} gửi yêu cầu đặt lại mật khẩu");
        var email = msg.ReadPayload<AuthForgotPayload>()?.Email?.Trim();

        if (ServerSecurityGuard.HasControlOrFormatChars(email) || !IsValidEmail(email))
        {
            Fail(conn, msg, TagForgot, ErrorCodes.EmailInvalid, "Định dạng email không hợp lệ");
            return;
        }

        var addr = email!;
        var key = addr.ToLowerInvariant();
        var now = DateTime.UtcNow;
        if (_forgotAt.TryGetValue(key, out var last) && (now - last).TotalSeconds < Protocol.ForgotCooldownSeconds)
        {
            var wait = (int)Math.Ceiling(Protocol.ForgotCooldownSeconds - (now - last).TotalSeconds);
            Fail(conn, msg, TagForgot, ErrorCodes.Cooldown, $"Vừa gửi email cho địa chỉ này, thử lại sau {wait} giây", countFailure: false);
            return;
        }
        _forgotAt[key] = now;

        if (_idp == null)
        {
            Fail(conn, msg, TagForgot, ErrorCodes.AuthUnavailable, "Server chưa cấu hình Firebase API key (FIREBASE_API_KEY)", countFailure: false);
            return;
        }

        _log.Step(TagForgot, $"Nhờ Firebase gửi email đặt lại mật khẩu tới {addr} ...");
        var r = await _idp.SendPasswordResetAsync(addr, CancellationToken.None);
        if (!r.Ok)
        {
            _forgotAt.TryRemove(key, out _);
            Fail(conn, msg, TagForgot, r.Code, r.Message, countFailure: r.Code != ErrorCodes.AuthUnavailable);
            return;
        }

        conn.Enqueue(Message.Create(MessageTypes.Ack, new AuthAckPayload(r.Message), msg.ReqId).ToJson());
        _log.Ok(TagForgot, $"Firebase đã gửi email đặt lại mật khẩu tới {addr}");
    }

    // ------------------------------------------------------------ đăng xuất

    public void OnLogout(Connection conn, Session session, Message msg)
    {
        _log.Info(TagLogout, $"{conn.RemoteEndPoint} yêu cầu đăng xuất: \"{session.PlayerName}\" (playerId {session.PlayerId[..8]})");

        _matchmaking?.RemovePlayer(session.PlayerId);
        var room = _rooms.FindByPlayer(session.PlayerId);

        session.Conn = null;
        conn.Session = null;
        _matchmaking?.OnUserDisconnected(session);

        if (room != null)
        {
            _log.Step(TagLogout, $"Đang ở phòng {room.Code} ({room.Status}) -> báo phòng xử lý rời phòng/rời ván");
            room.Inbox.Writer.TryWrite(new MemberLoggedOut(session.PlayerId));
        }

        _sessions.Remove(session, "người chơi đăng xuất");

        conn.Enqueue(Message.Create(MessageTypes.Ack, new AuthAckPayload("Đã đăng xuất, token đã bị thu hồi"), msg.ReqId).ToJson());
        _log.Ok(TagLogout, $"Đăng xuất thành công: \"{session.PlayerName}\". Số phiên còn lại: {_sessions.Count}");
    }

    // ------------------------------------------------------------ hồ sơ cá nhân + lịch sử đấu

    public async Task OnGetProfileAsync(Connection conn, Session session, Message msg)
    {
        if (session.DbAccountId == null && string.IsNullOrWhiteSpace(session.AccountId))
        {
            conn.Enqueue(Message.Create(MessageTypes.Error,
                new ErrorPayload(ErrorCodes.ProfileUnavailable, "Tài khoản khách không có hồ sơ lưu trữ."), msg.ReqId).ToJson());
            return;
        }

        try
        {
            AccountRecord? account = session.DbAccountId is Guid dbGuid
                ? await _accounts.FindByAccountIdAsync(dbGuid)
                : Guid.TryParse(session.AccountId, out var accGuid)
                    ? await _accounts.FindByAccountIdAsync(accGuid)
                    : await _accounts.FindByUidAsync(session.AccountId!);

            if (account == null)
            {
                conn.Enqueue(Message.Create(MessageTypes.Error,
                    new ErrorPayload(ErrorCodes.ProfileUnavailable, "Không tìm thấy dữ liệu hồ sơ người chơi."), msg.ReqId).ToJson());
                return;
            }

            session.RankPoints = account.RankPoints;
            var history = await _accounts.GetMatchHistoryAsync(account.AccountId, 20);

            conn.Enqueue(Message.Create(MessageTypes.ProfileStats,
                new ProfileStatsPayload(account.RankPoints, account.Reputation, history), msg.ReqId).ToJson());
        }
        catch (Exception ex)
        {
            _log.Error(TagProfile, $"Lỗi truy vấn hồ sơ của \"{session.PlayerName}\": {ex.Message}");
            conn.Enqueue(Message.Create(MessageTypes.Error,
                new ErrorPayload(ErrorCodes.DbUnavailable, "Không thể tải hồ sơ từ cơ sở dữ liệu."), msg.ReqId).ToJson());
        }
    }

    // ------------------------------------------------------------ dùng chung

    async Task<IdentityUser?> VerifyAsync(Connection conn, Message msg, string tag, string? idToken)
    {
        if (!ServerSecurityGuard.IsValidIdToken(idToken))
        {
            Fail(conn, msg, tag, ErrorCodes.BadPayload, "idToken không hợp lệ hoặc vượt quá kích thước cho phép");
            return null;
        }
        if (_idp == null)
        {
            Fail(conn, msg, tag, ErrorCodes.AuthUnavailable, "Server chưa cấu hình Firebase API key (FIREBASE_API_KEY)", countFailure: false);
            return null;
        }

        var token = idToken!;
        _log.Step(tag, $"Xác minh idToken Firebase {ServerLogger.Mask(token)} ...");
        var r = await _idp.VerifyIdTokenAsync(token, CancellationToken.None);
        if (!r.Ok || r.User == null)
        {
            Fail(conn, msg, tag, r.Code, r.Message, countFailure: r.Code != ErrorCodes.AuthUnavailable);
            return null;
        }

        var u = r.User;
        var exp = u.TokenExpiresAt?.ToLocalTime().ToString("HH:mm:ss dd/MM") ?? "?";
        _log.Step(tag, $"idToken hợp lệ: uid={u.Uid}, email={u.Email}, emailVerified={u.EmailVerified}, idToken hết hạn {exp}");

        if (conn.IsClosed)
        {
            _log.Warn(tag, $"{conn.RemoteEndPoint} đã ngắt kết nối trong lúc xác minh -> hủy");
            return null;
        }
        return u;
    }

    /// <summary>Gắn kết nối vào phiên của tài khoản một cách nguyên tử: tái sử dụng phiên chính, đá sạch MỌI kết nối/phiên trùng theo UID hoặc DbAccountId.</summary>
    (Session? Session, Room? ActiveRoom) Establish(Connection conn, AccountRecord account)
    {
        Session primary;
        Room? activeRoom;
        var toKick = new HashSet<Connection>();
        var duplicateSessions = new List<(Session Sess, Room? Room)>();

        lock (_establishLock)
        {
            if (conn.IsClosed)
                return (null, null);

            var matches = _sessions.FindAllByAccountOrDbAccount(account.Uid, account.AccountId);
            if (matches.Count == 0)
            {
                var created = _sessions.Create(account.Username, account.Uid, account.Email, account.AccountId, account.RankPoints);
                created.Conn = conn;
                conn.Session = created;
                return (created, null);
            }

            primary = matches.FirstOrDefault(s => _rooms.FindByPlayer(s.PlayerId) != null) ?? matches[0];
            activeRoom = _rooms.FindByPlayer(primary.PlayerId);

            foreach (var dup in matches)
            {
                if (ReferenceEquals(dup, primary)) continue;
                var dupRoom = _rooms.FindByPlayer(dup.PlayerId);
                var dupConn = dup.Conn;
                if (dupConn != null && !ReferenceEquals(dupConn, conn))
                {
                    dupConn.Session = null;
                    toKick.Add(dupConn);
                }
                dup.Conn = null;
                _sessions.Remove(dup, "phát hiện phiên trùng khi đăng nhập lại");
                duplicateSessions.Add((dup, dupRoom));
            }

            var old = primary.Conn;
            _sessions.Rotate(primary);
            primary.RankPoints = account.RankPoints;
            primary.Conn = conn;
            if (activeRoom == null)
                primary.State = ConnState.Connected;
            conn.Session = primary;

            if (old != null && !ReferenceEquals(old, conn))
            {
                old.Session = null;
                toKick.Add(old);
            }
        }

        _matchmaking?.RemovePlayer(primary.PlayerId);
        foreach (var (dup, dupRoom) in duplicateSessions)
        {
            _matchmaking?.RemovePlayer(dup.PlayerId);
            dupRoom?.Inbox.Writer.TryWrite(new MemberLoggedOut(dup.PlayerId));
        }

        if (toKick.Count > 0)
        {
            var kickJson = Message.Create(
                MessageTypes.Error,
                new ErrorPayload(ErrorCodes.SessionReplaced, "Tài khoản đã được đăng nhập trên một thiết bị khác."),
                null).ToJson();

            foreach (var oldConn in toKick)
            {
                _log.Warn(TagLogin, $"\"{primary.PlayerName}\" đăng nhập ở nơi khác -> ngắt kết nối cũ {oldConn.RemoteEndPoint}");
                oldConn.EnqueueAndClose(kickJson);
            }
        }

        return (primary, activeRoom);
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

    void Fail(Connection conn, Message msg, string tag, string code, string text, bool countFailure = true)
    {
        _log.Error(tag, $"{conn.RemoteEndPoint} bị từ chối [{code}] {text}");
        conn.Enqueue(Message.Create(MessageTypes.Error, new ErrorPayload(code, text), msg.ReqId).ToJson());
        if (!countFailure) return;

        conn.AuthFailures++;
        if (conn.AuthFailures >= Protocol.MaxAuthFailures)
        {
            _log.Warn(tag, $"{conn.RemoteEndPoint} thất bại {conn.AuthFailures} lần liên tiếp -> đóng kết nối");
            conn.FlushAndClose();
        }
    }

    /// <summary>SQL Server lỗi/không kết nối được: báo client, không tính vào số lần sai xác thực.</summary>
    void FailDb(Connection conn, Message msg, string tag, Exception ex)
    {
        _log.Error(tag, $"Lỗi SQL Server: {ex.Message}");
        Fail(conn, msg, tag, ErrorCodes.DbUnavailable,
            "Server không truy cập được cơ sở dữ liệu SQL Server, hãy báo người chạy server", countFailure: false);
    }

    static string PickName(IdentityUser u)
    {
        var raw = !string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName
                : u.Email.Contains('@') ? u.Email.Split('@')[0]
                : "Player";
        var safe = ServerSecurityGuard.SanitizeSingleLine(raw, Protocol.MaxPlayerNameLength);
        return string.IsNullOrEmpty(safe) ? "Player" : safe;
    }

    static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254) return false;
        try { return new MailAddress(email).Address == email; }
        catch (FormatException) { return false; }
    }
}