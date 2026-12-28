using System.Collections.Concurrent;
using System.Security.Cryptography;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

/// <summary>
/// Nơi duy nhất cấp / xoay / gia hạn / thu hồi token phiên. Mọi thay đổi đều được ghi ra console (nhãn TOKEN).
/// </summary>
public sealed class SessionManager
{
    const string Tag = "TOKEN";
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(Protocol.TokenLifetimeHours);

    readonly object _lock = new();
    readonly ConcurrentDictionary<string, Session> _byPlayer = new();   // playerId -> Session
    readonly ConcurrentDictionary<string, string> _byToken = new();     // resumeToken -> playerId
    readonly ConcurrentDictionary<string, string> _byAccount = new();   // uid Firebase -> playerId
    readonly ServerLogger _log;

    public SessionManager(ServerLogger log) => _log = log;

    public int Count => _byPlayer.Count;

    public Session Create(string playerName, string? accountId = null, string? email = null, Guid? dbAccountId = null, int rankPoints = 100)
    {
        Session s;
        int count;
        lock (_lock)
        {
            s = new Session(Guid.NewGuid().ToString("N"), playerName, NewToken(), accountId, email, dbAccountId)
            {
                RankPoints = rankPoints,
                ExpiresAtUtc = DateTime.UtcNow + TokenLifetime,
            };
            _byPlayer[s.PlayerId] = s;
            _byToken[s.ResumeToken] = s.PlayerId;
            if (accountId != null) _byAccount[accountId] = s.PlayerId;
            count = _byPlayer.Count;
        }

        _log.Ok(Tag, $"CAP token {ServerLogger.Mask(s.ResumeToken)} cho \"{playerName}\" (playerId {s.PlayerId[..8]}), hết hạn {ServerLogger.Time(s.ExpiresAtUtc)}. Số phiên đang giữ token: {count}");
        return s;
    }

    public Session? FindByPlayer(string playerId) =>
        _byPlayer.TryGetValue(playerId, out var s) ? s : null;

    public Session? FindByToken(string token) =>
        _byToken.TryGetValue(token, out var id) ? FindByPlayer(id) : null;

    public Session? FindByAccount(string accountId) =>
        _byAccount.TryGetValue(accountId, out var id) ? FindByPlayer(id) : null;

    /// <summary>Tìm phiên đang online theo AccountId trong SQL (dbo.Accounts).</summary>
    public Session? FindByDbAccount(Guid dbAccountId)
    {
        lock (_lock)
        {
            foreach (var s in _byPlayer.Values)
                if (s.DbAccountId == dbAccountId && s.Conn != null && s.State == ConnState.Connected)
                    return s;
            return null;
        }
    }

    /// <summary>Tìm tất cả phiên (kể cả đang Disconnected/AwaitingConfirm) khớp Firebase UID hoặc SQL DbAccountId để đá sạch phiên trùng.</summary>
    public IReadOnlyList<Session> FindAllByAccountOrDbAccount(string? accountId, Guid? dbAccountId)
    {
        lock (_lock)
        {
            var result = new List<Session>();
            foreach (var s in _byPlayer.Values)
            {
                bool matchUid = !string.IsNullOrEmpty(accountId) &&
                                string.Equals(s.AccountId, accountId, StringComparison.Ordinal);
                bool matchDb = dbAccountId.HasValue && s.DbAccountId == dbAccountId.Value;
                if (matchUid || matchDb)
                    result.Add(s);
            }
            return result;
        }
    }

    public bool IsExpired(Session s) => DateTime.UtcNow > s.ExpiresAtUtc;

    /// <summary>Gia hạn kéo dài thêm TokenLifetime (gọi khi nối lại hoặc khi nhận PING).</summary>
    public void Renew(Session s) => s.ExpiresAtUtc = DateTime.UtcNow + TokenLifetime;

    /// <summary>Đổi token mới, token cũ mất hiệu lực ngay (dùng khi cùng tài khoản đăng nhập lại).</summary>
    public void Rotate(Session s)
    {
        string old;
        string current;
        DateTime expiresAt;
        lock (_lock)
        {
            old = s.ResumeToken;
            _byToken.TryRemove(old, out _);
            current = NewToken();
            s.ResumeToken = current;
            _byToken[current] = s.PlayerId;
            if (s.AccountId != null) _byAccount[s.AccountId] = s.PlayerId;
            Renew(s);
            expiresAt = s.ExpiresAtUtc;
        }

        _log.Warn(Tag, $"XOAY token của \"{s.PlayerName}\": {ServerLogger.Mask(old)} (đã vô hiệu) -> {ServerLogger.Mask(current)}, hết hạn {ServerLogger.Time(expiresAt)}");
    }

    /// <summary>Gỡ session và thu hồi token.</summary>
    public void Remove(Session s, string reason = "thu hồi")
    {
        bool removed;
        int count;
        lock (_lock)
        {
            removed = _byPlayer.TryRemove(s.PlayerId, out _);
            if (removed)
            {
                _byToken.TryRemove(s.ResumeToken, out _);
                if (s.AccountId != null)
                    _byAccount.TryRemove(new KeyValuePair<string, string>(s.AccountId, s.PlayerId));
            }
            count = _byPlayer.Count;
        }

        if (removed)
            _log.Warn(Tag, $"THU HOI token {ServerLogger.Mask(s.ResumeToken)} của \"{s.PlayerName}\" - lý do: {reason}. Số phiên còn lại: {count}");
    }

    /// <summary>Dọn các phiên đã mất kết nối, không ở phòng nào và token đã hết hạn.</summary>
    public void PurgeExpired()
    {
        List<Session> expired;
        lock (_lock)
        {
            expired = _byPlayer.Values
                .Where(s => s.Conn == null && s.RoomCode == null && IsExpired(s))
                .ToList();
        }
        foreach (var s in expired)
            Remove(s, "token hết hạn");
    }

    static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}