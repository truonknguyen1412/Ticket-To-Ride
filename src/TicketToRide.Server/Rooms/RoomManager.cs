using System.Collections.Concurrent;
using System.Security.Cryptography;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed class RoomManager
{
    readonly ConcurrentDictionary<string, Room> _rooms = new();
    readonly ConcurrentDictionary<string, string> _roomOfPlayer = new();
    readonly SessionManager _sessions;
    readonly SqlMatchPersistence? _persistence;
    readonly MapData? _sharedMap;

    public RoomManager(SessionManager sessions, SqlMatchPersistence? persistence = null)
    {
        _sessions = sessions;
        _persistence = persistence;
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
            var room = new Room(code, host, _sessions, this, effectiveEngine, _persistence, isMatchReadyCheck, isRankedMatch, matchmaking);
            if (_rooms.TryAdd(code, room))
            {
                Bind(host, code);
                _ = room.RunAsync();
                return room;
            }
        }
        return null;
    }

    public Room? Find(string code) => _rooms.TryGetValue(code, out var r) ? r : null;
    public Room? FindByPlayer(string playerId) => _roomOfPlayer.TryGetValue(playerId, out var code) ? Find(code) : null;

    public bool HasActiveMemberForAccountKey(string accountKey)
    {
        foreach (var room in _rooms.Values)
        {
            foreach (var m in room.Members)
            {
                var rawId = m.Session.AccountId ?? m.Session.DbAccountId?.ToString();
                var key = !string.IsNullOrWhiteSpace(rawId)
                    ? $"ACC:{rawId.Trim()}"
                    : $"PLR:{m.Session.PlayerId}";

                if (key == accountKey &&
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
            foreach (var m in room.Members.Where(m =>
            {
                var rawId = m.Session.AccountId ?? m.Session.DbAccountId?.ToString();
                var key = !string.IsNullOrWhiteSpace(rawId)
                    ? $"ACC:{rawId.Trim()}"
                    : $"PLR:{m.Session.PlayerId}";
                return key == accountKey;
            }).ToList())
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

    public void Unbind(Session s)
    {
        _roomOfPlayer.TryRemove(s.PlayerId, out _);
        s.RoomCode = null;
    }

    public void Remove(string code) => _rooms.TryRemove(code, out _);
}