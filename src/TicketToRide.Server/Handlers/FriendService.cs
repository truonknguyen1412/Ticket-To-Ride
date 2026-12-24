using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Shared;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed record FriendRow(Guid AccountId, string Username, int RankPoints, bool Accepted, bool Incoming);

public sealed class FriendService
{
    const string Tag = "BAN BE";
    const int HistoryLimit = 20;

    readonly SessionManager _sessions;
    readonly RoomManager _rooms;
    readonly AccountStore _accounts;
    readonly ServerLogger _log;

    public FriendService(SessionManager sessions, RoomManager rooms, AccountStore accounts, ServerLogger log)
    {
        _sessions = sessions;
        _rooms = rooms;
        _accounts = accounts;
        _log = log;
    }

    public async Task HandleAsync(Connection conn, Session session, Message msg)
    {
        if (session.DbAccountId is not Guid me)
        {
            Err(conn, msg, ErrorCodes.ProfileUnavailable, "Tài khoản khách không dùng được tính năng bạn bè.");
            return;
        }

        try
        {
            switch (msg.Type)
            {
                case MessageTypes.FriendList: await OnListAsync(conn, me, msg); break;
                case MessageTypes.FriendAdd: await OnAddAsync(conn, session, me, msg); break;
                case MessageTypes.FriendRespond: await OnRespondAsync(conn, me, msg); break;
                case MessageTypes.FriendRemove: await OnRemoveAsync(conn, me, msg); break;
                case MessageTypes.FriendHistory: await OnHistoryAsync(conn, me, msg); break;
                case MessageTypes.FriendInvite: await OnInviteAsync(conn, session, me, msg); break;
                case MessageTypes.FriendChat: await OnChatAsync(conn, session, me, msg); break;
            }
        }
        catch (Exception ex)
        {
            _log.Error(Tag, $"Lỗi xử lý {msg.Type}: {ex.Message}");
            Err(conn, msg, ErrorCodes.DbUnavailable, "Không xử lý được yêu cầu bạn bè, hãy thử lại sau.");
        }
    }

    // ---------------------------------------------------------------- danh sách

    async Task OnListAsync(Connection conn, Guid me, Message msg)
    {
        var rows = await _accounts.ListFriendshipsAsync(me);

        var friends = rows.Where(r => r.Accepted)
            .Select(r => new FriendEntryPayload(r.AccountId.ToString(), r.Username, r.RankPoints, StatusOf(r.AccountId)))
            .OrderBy(f => f.Status == FriendStatus.Offline ? 1 : 0)
            .ThenBy(f => f.Username)
            .ToList();
        var incoming = rows.Where(r => !r.Accepted && r.Incoming)
            .Select(r => new FriendRequestEntryPayload(r.AccountId.ToString(), r.Username, r.RankPoints)).ToList();
        var outgoing = rows.Where(r => !r.Accepted && !r.Incoming)
            .Select(r => new FriendRequestEntryPayload(r.AccountId.ToString(), r.Username, r.RankPoints)).ToList();

        conn.Enqueue(Message.Create(MessageTypes.FriendList,
            new FriendListPayload(friends, incoming, outgoing), msg.ReqId).ToJson());
    }

    string StatusOf(Guid accountId)
    {
        var s = _sessions.FindByDbAccount(accountId);
        if (s == null) return FriendStatus.Offline;
        var room = _rooms.FindByPlayer(s.PlayerId);
        if (room == null) return FriendStatus.Online;
        return room.Status == RoomStatus.Lobby ? FriendStatus.InRoom : FriendStatus.InGame;
    }

    // ---------------------------------------------------------------- kết bạn bằng tên chính xác

    async Task OnAddAsync(Connection conn, Session session, Guid me, Message msg)
    {
        var rawName = msg.ReadPayload<FriendAddPayload>()?.Username;
        if (!ServerSecurityGuard.TryValidateUsername(rawName, out var name))
        {
            Err(conn, msg, ErrorCodes.BadPayload, $"Tên người chơi phải dài 1–{Protocol.MaxPlayerNameLength} ký tự và không chứa ký tự điều khiển.");
            return;
        }

        var other = await _accounts.FindByUsernameAsync(name);
        if (other == null)
        {
            Err(conn, msg, ErrorCodes.UserNotFound, $"Không tìm thấy người chơi tên \"{name}\". Hãy nhập chính xác tên.");
            return;
        }
        if (other.AccountId == me)
        {
            Err(conn, msg, ErrorCodes.BadPayload, "Bạn không thể kết bạn với chính mình.");
            return;
        }

        var result = await _accounts.SendFriendRequestAsync(me, other.AccountId);
        switch (result)
        {
            case "SENT":
                _log.Ok(Tag, $"\"{session.PlayerName}\" gửi lời mời kết bạn tới \"{other.Username}\"");
                Notify(other.AccountId);
                Ack(conn, msg, $"Đã gửi lời mời kết bạn tới {other.Username}.");
                break;
            case "ACCEPTED":
                _log.Ok(Tag, $"\"{session.PlayerName}\" và \"{other.Username}\" đã thành bạn bè");
                Notify(other.AccountId);
                Ack(conn, msg, $"Bạn và {other.Username} đã trở thành bạn bè.");
                break;
            case "ALREADY_FRIENDS":
                Err(conn, msg, ErrorCodes.AlreadyFriends, $"Bạn và {other.Username} đã là bạn bè.");
                break;
            default:
                Err(conn, msg, ErrorCodes.FriendPending, $"Đã có lời mời kết bạn đang chờ với {other.Username}.");
                break;
        }
    }

    async Task OnRespondAsync(Connection conn, Guid me, Message msg)
    {
        var p = msg.ReadPayload<FriendRespondPayload>();
        if (!Guid.TryParse(p?.AccountId, out var other))
        {
            Err(conn, msg, ErrorCodes.BadPayload, "Thiếu AccountId.");
            return;
        }

        if (p!.Accept)
        {
            if (!await _accounts.AcceptFriendAsync(me, other))
            {
                Err(conn, msg, ErrorCodes.NotFriends, "Lời mời này không còn hiệu lực.");
                return;
            }
            Notify(other);
            Ack(conn, msg, "Đã chấp nhận lời mời kết bạn.");
        }
        else
        {
            await _accounts.RemoveFriendshipAsync(me, other);
            Notify(other);
            Ack(conn, msg, "Đã từ chối lời mời.");
        }
    }

    async Task OnRemoveAsync(Connection conn, Guid me, Message msg)
    {
        if (!Guid.TryParse(msg.ReadPayload<FriendTargetPayload>()?.AccountId, out var other))
        {
            Err(conn, msg, ErrorCodes.BadPayload, "Thiếu AccountId.");
            return;
        }
        await _accounts.RemoveFriendshipAsync(me, other);
        Notify(other);
        Ack(conn, msg, "Đã xóa khỏi danh sách bạn bè.");
    }

    // ---------------------------------------------------------------- lịch sử đấu của bạn

    async Task OnHistoryAsync(Connection conn, Guid me, Message msg)
    {
        if (!Guid.TryParse(msg.ReadPayload<FriendTargetPayload>()?.AccountId, out var other))
        {
            Err(conn, msg, ErrorCodes.BadPayload, "Thiếu AccountId.");
            return;
        }
        if (!await _accounts.AreFriendsAsync(me, other))
        {
            Err(conn, msg, ErrorCodes.NotFriends, "Chỉ xem được lịch sử đấu của bạn bè.");
            return;
        }
        var acc = await _accounts.FindByAccountIdAsync(other);
        if (acc == null)
        {
            Err(conn, msg, ErrorCodes.UserNotFound, "Không tìm thấy người chơi.");
            return;
        }
        var history = await _accounts.GetMatchHistoryAsync(other, HistoryLimit);
        conn.Enqueue(Message.Create(MessageTypes.FriendHistory,
            new FriendHistoryPayload(acc.Username, acc.RankPoints, history), msg.ReqId).ToJson());
    }

    // ---------------------------------------------------------------- mời bạn vào phòng

    async Task OnInviteAsync(Connection conn, Session session, Guid me, Message msg)
    {
        if (!Guid.TryParse(msg.ReadPayload<FriendTargetPayload>()?.AccountId, out var other))
        {
            Err(conn, msg, ErrorCodes.BadPayload, "Thiếu AccountId.");
            return;
        }

        var room = _rooms.FindByPlayer(session.PlayerId);
        if (room == null || !room.IsFriendRoom || room.Status != RoomStatus.Lobby)
        {
            Err(conn, msg, ErrorCodes.InviteRejected, "Chỉ mời được khi bạn đang ở phòng chờ chơi với bạn bè.");
            return;
        }
        if (room.HostId != session.PlayerId)
        {
            Err(conn, msg, ErrorCodes.InviteRejected, "Chỉ chủ phòng mới được mời bạn bè.");
            return;
        }
        if (room.Members.Count >= Protocol.MaxPlayers)
        {
            Err(conn, msg, ErrorCodes.RoomFull, "Phòng đã đủ người.");
            return;
        }
        if (!await _accounts.AreFriendsAsync(me, other))
        {
            Err(conn, msg, ErrorCodes.NotFriends, "Người này chưa là bạn bè của bạn.");
            return;
        }

        var target = _sessions.FindByDbAccount(other);
        if (target?.Conn == null)
        {
            Err(conn, msg, ErrorCodes.InviteRejected, "Bạn này đang offline.");
            return;
        }
        if (_rooms.FindByPlayer(target.PlayerId) != null)
        {
            Err(conn, msg, ErrorCodes.InviteRejected, "Bạn này đang ở trong một phòng khác.");
            return;
        }

        target.Conn.Enqueue(Message.Create(MessageTypes.RoomInvite,
            new RoomInvitePayload(session.PlayerName, room.Code)).ToJson());
        _log.Ok(Tag, $"\"{session.PlayerName}\" mời \"{target.PlayerName}\" vào phòng {room.Code}");
        Ack(conn, msg, $"Đã gửi lời mời tới {target.PlayerName}.");
    }

    async Task OnChatAsync(Connection conn, Session session, Guid me, Message msg)
    {
        var p = msg.ReadPayload<FriendChatPayload>();
        var text = ServerSecurityGuard.SanitizeSingleLine(p?.Text, Protocol.MaxChatLength);
        if (!Guid.TryParse(p?.AccountId, out var other) || string.IsNullOrEmpty(text))
        {
            Err(conn, msg, ErrorCodes.BadPayload, "Thiếu người nhận hoặc nội dung tin nhắn.");
            return;
        }

        if (!await _accounts.AreFriendsAsync(me, other))
        {
            Err(conn, msg, ErrorCodes.NotFriends, "Người này chưa là bạn bè của bạn.");
            return;
        }
        var target = _sessions.FindByDbAccount(other);
        if (target?.Conn == null)
        {
            Err(conn, msg, ErrorCodes.InviteRejected, "Bạn này đang offline.");
            return;
        }

        target.Conn.Enqueue(Message.Create(MessageTypes.FriendChatMessage,
            new FriendChatMessagePayload(me.ToString(), session.PlayerName, text, DateTime.UtcNow)).ToJson());
        Ack(conn, msg, "Đã gửi.");
    }

    // ---------------------------------------------------------------- tiện ích

    /// <summary>Báo cho người kia (nếu đang online) rằng danh sách bạn bè của họ đã đổi.</summary>
    void Notify(Guid accountId) =>
        _sessions.FindByDbAccount(accountId)?.Conn?.Enqueue(Message.Create(MessageTypes.FriendUpdate).ToJson());

    static void Ack(Connection conn, Message msg, string text) =>
        conn.Enqueue(Message.Create(MessageTypes.Ack, new AuthAckPayload(text), msg.ReqId).ToJson());

    static void Err(Connection conn, Message msg, string code, string text) =>
        conn.Enqueue(Message.Create(MessageTypes.Error, new ErrorPayload(code, text), msg.ReqId).ToJson());
}