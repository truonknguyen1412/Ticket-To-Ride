using System.Collections.Concurrent;
using System.Security.Cryptography;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed class RoomManager
{
    public sealed record RoomSummary(string Code, RoomStatus Status, int MemberCount, int StateVersion, string HostId);

    readonly ConcurrentDictionary<string, Room> _rooms = new();
    readonly ConcurrentDictionary<string, string> _roomOfPlayer = new();
    readonly SessionManager _sessions;
    readonly SqlMatchPersistence? _persistence;
    readonly ServerLogger? _log;
    readonly MapData? _sharedMap;

    public RoomManager(SessionManager sessions, SqlMatchPersistence? persistence = null, ServerLogger? log = null)
    {
        _sessions = sessions;
        _persistence = persistence;
        _log = log;
        try { _sharedMap = MapData.Load(); } catch { _sharedMap = null; }
    }

    public Room? Create(
        Session host,
        IGameEngine? engine = null,
        bool isMatchReadyCheck = false,
        bool isRankedMatch = false,
        MatchmakingService? matchmaking = null)
    {
        for (int i = 0; i < 10; i++)
        {
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            var effectiveEngine = engine ?? new MatchGameEngine(_sharedMap);
            var room = new Room(code, host, _sessions, this, effectiveEngine, _persistence, isMatchReadyCheck, isRankedMatch, matchmaking, _log);
            if (_rooms.TryAdd(code, room))
            {
                if (!TryBind(host, code))
                {
                    _log?.Warn("MATCH", $"TryBind thất bại cho host \"{host.PlayerName}\" vào phòng {code}");
                    room.Shutdown();
                    _rooms.TryRemove(code, out _);
                    return null;
                }
                _ = room.RunAsync();
                return room;
            }
        }
        return null;
    }

    public Room? Find(string code) => _rooms.TryGetValue(code, out var r) ? r : null;

    public Room? FindByPlayer(string playerId)
    {
        if (!_roomOfPlayer.TryGetValue(playerId, out var code))
            return null;
        if (_rooms.TryGetValue(code, out var room))
            return room;
        // Tự xóa binding mồ côi nếu phòng đã bị xóa khỏi _rooms
        _roomOfPlayer.TryRemove(new KeyValuePair<string, string>(playerId, code));
        return null;
    }

    public IReadOnlyList<RoomSummary> GetAllRoomsSnapshot()
    {
        return _rooms.Values
            .Select(r => new RoomSummary(
                r.Code,
                r.Status,
                r.GetMembersSnapshot().Count,
                r.CurrentStateVersion,
                r.HostId))
            .OrderBy(x => x.Code)
            .ToList();
    }

    /// <summary>SEC-07: Hủy timer và đóng sạch kênh Inbox của toàn bộ phòng đang quản lý khi Server dừng.</summary>
    public void ShutdownAllRooms()
    {
        foreach (var room in _rooms.Values.ToArray())
            room.Shutdown();
    }

    public bool HasActiveMemberForAccountKey(string accountKey)
    {
        foreach (var room in _rooms.Values)
        {
            foreach (var m in room.GetMembersSnapshot())
            {
                var key = MatchmakingService.BuildAccountKey(m.Session);
                if (string.Equals(key, accountKey, StringComparison.OrdinalIgnoreCase) &&
                    m.Session.Conn != null &&
                    m.Session.State != ConnState.Disconnected &&
                    m.Session.State != ConnState.LeftMatch)
                {
                    return true;
                }
            }
        }
        return false;
    }

    public void RemovePlayerFromRoomsByAccountKey(string accountKey, string? reasonText = null)
    {
        foreach (var room in _rooms.Values.ToArray())
        {
            foreach (var m in room.GetMembersSnapshot().Where(m =>
                string.Equals(MatchmakingService.BuildAccountKey(m.Session), accountKey, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                room.Inbox.Writer.TryWrite(new ExternalMemberRemoval(m.Session.PlayerId, reasonText));
            }
        }
    }

    public void Bind(Session s, string code)
    {
        _roomOfPlayer[s.PlayerId] = code;
        s.RoomCode = code;
    }

    /// <summary>SEC-03: Gắn người chơi vào phòng một cách nguyên tử, tự dọn binding cũ nếu phòng đó không còn tồn tại.</summary>
    public bool TryBind(Session s, string code)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (_roomOfPlayer.TryAdd(s.PlayerId, code))
            {
                s.RoomCode = code;
                return true;
            }
            if (!_roomOfPlayer.TryGetValue(s.PlayerId, out var existingCode))
                continue;
            if (_rooms.ContainsKey(existingCode))
                return false;
            _roomOfPlayer.TryRemove(new KeyValuePair<string, string>(s.PlayerId, existingCode));
        }
        return false;
    }

    public void Unbind(Session s)
    {
        _roomOfPlayer.TryRemove(s.PlayerId, out _);
        s.RoomCode = null;
    }

    /// <summary>Chỉ gỡ binding nếu người chơi vẫn đang gắn với đúng phòng <paramref name="roomCode"/>.</summary>
    public void UnbindFromRoom(Session s, string roomCode)
    {
        if (_roomOfPlayer.TryRemove(new KeyValuePair<string, string>(s.PlayerId, roomCode)) &&
            string.Equals(s.RoomCode, roomCode, StringComparison.Ordinal))
        {
            s.RoomCode = null;
        }
    }

    public void Remove(string code) => _rooms.TryRemove(code, out _);
}