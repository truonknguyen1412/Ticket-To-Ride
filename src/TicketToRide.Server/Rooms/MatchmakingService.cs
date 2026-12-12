using System.Collections.Concurrent;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed class MatchmakingService
{
    sealed class QueueEntry
    {
        public required Session Session { get; init; }
        public required bool IsRanked { get; init; }
        public required int RankPoints { get; init; }
        public required DateTime EnqueuedAtUtc { get; init; }
    }

    sealed class AccountPenaltyState
    {
        public int InitialSeconds { get; set; }
        public int RemainingSeconds { get; set; }
        public DateTime LastTickUtc { get; set; }
        public DateTime? DisconnectedAtUtc { get; set; }
        public int LastPersistedSeconds { get; set; }
        public bool IsActiveSession { get; set; }
    }

    // Thời gian cho phép kết nối lại để giữ số giây phạt hiện tại và đếm tiếp; quá mốc này thì đếm lại từ đầu
    static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(30);

    readonly object _lock = new();
    readonly RoomManager _rooms;
    readonly ServerLogger _log;
    readonly AccountStore? _accounts;
    readonly List<QueueEntry> _rankedQueue = new();
    readonly List<QueueEntry> _casualQueue = new();
    readonly ConcurrentDictionary<string, bool> _inQueue = new(); // playerId -> isRanked
    readonly ConcurrentDictionary<string, AccountPenaltyState> _penalties = new(); // accountKey -> trạng thái phạt
    readonly ConcurrentDictionary<string, TimeSpan> _savedElapsed = new(); // playerId -> thời gian đã tìm trận trước lúc vào ReadyCheck

    // Ngưỡng chênh lệch điểm rank: cơ bản +-50, tự nới thêm +25 mỗi 10s chờ (tối đa +-300)
    const int BaseRankSpread = 50;
    const int SpreadStep = 25;
    const int SpreadIntervalSeconds = 10;
    const int MaxRankSpread = 300;

    // Cửa sổ gom nhóm ngắn (5s) khi mới có 2-3 người để kịp ghép đủ 3-4 người cùng lúc (đủ 4 người thì nổ trận ngay)
    const int GatherWindowSeconds = 5;

    public MatchmakingService(RoomManager rooms, ServerLogger log, AccountStore? accounts = null)
    {
        _rooms = rooms;
        _log = log;
        _accounts = accounts;
    }

    static string NormalizeAccountKey(string? accountId, string fallbackPlayerId) =>
        !string.IsNullOrWhiteSpace(accountId) ? $"ACC:{accountId.Trim()}" : $"PLR:{fallbackPlayerId}";

    static bool TryParseDbAccountId(string penaltyKey, out Guid accountId)
    {
        accountId = Guid.Empty;
        if (!penaltyKey.StartsWith("ACC:", StringComparison.OrdinalIgnoreCase))
            return false;
        return Guid.TryParse(penaltyKey[4..], out accountId);
    }

    string ResolvePenaltyKey(string playerId, Session? session = null)
    {
        if (session != null)
            return NormalizeAccountKey(session.AccountId ?? session.DbAccountId?.ToString(), session.PlayerId);

        lock (_lock)
        {
            var qEntry = _rankedQueue.FirstOrDefault(e => e.Session.PlayerId == playerId)
                      ?? _casualQueue.FirstOrDefault(e => e.Session.PlayerId == playerId);
            if (qEntry != null)
                return NormalizeAccountKey(qEntry.Session.AccountId ?? qEntry.Session.DbAccountId?.ToString(), qEntry.Session.PlayerId);
        }

        var room = _rooms.FindByPlayer(playerId);
        var member = room?.GetMember(playerId);
        if (member != null)
            return NormalizeAccountKey(member.Session.AccountId ?? member.Session.DbAccountId?.ToString(), member.Session.PlayerId);

        return NormalizeAccountKey(null, playerId);
    }

    static bool IsSessionActivelyLoggedIn(Session? s) =>
        s != null &&
        s.Conn != null &&
        s.State != ConnState.Disconnected &&
        s.State != ConnState.LeftMatch;

    void PersistPenaltyAsync(string key, int seconds)
    {
        if (_accounts == null || !TryParseDbAccountId(key, out var accountId))
            return;

        int clamped = Math.Max(0, seconds);
        _ = Task.Run(async () =>
        {
            try
            {
                await _accounts.SetMatchmakingPenaltySecondsAsync(accountId, clamped);
            }
            catch (Exception ex)
            {
                _log.Warn("MATCH", $"Không lưu được thời gian phạt ({clamped}s) cho AccountId={accountId}: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Gọi ngay khi đăng nhập thành công:
    /// - Nạp phạt từ DB nếu có
    /// - Nếu mất kết nối và còn trong thời gian khôi phục: giữ nguyên số giây còn lại và đếm tiếp
    /// - Nếu đã quá thời gian khôi phục hoặc đã hết thời gian phạt trước đó: đếm lại từ đầu mức phạt ban đầu
    /// - Bật phiên đang hoạt động để Tick() đếm ngược liên tục ngay khi đăng nhập
    /// </summary>
    public async Task OnUserLoggedInAsync(Guid accountId, Session session, CancellationToken ct = default)
    {
        var key = NormalizeAccountKey(accountId.ToString(), session.PlayerId);
        int dbSeconds = 0;

        if (_accounts != null)
        {
            try
            {
                dbSeconds = await _accounts.GetMatchmakingPenaltySecondsAsync(accountId, ct);
            }
            catch (Exception ex)
            {
                _log.Warn("MATCH", $"Không đọc được thời gian phạt từ DB cho AccountId={accountId}: {ex.Message}");
            }
        }

        var now = DateTime.UtcNow;
        int finalRemaining = 0;
        string modeLog = "";

        lock (_lock)
        {
            if (_penalties.TryGetValue(key, out var state))
            {
                int baseSeconds = Math.Max(state.InitialSeconds, Math.Max(state.RemainingSeconds, dbSeconds));
                bool withinRecoveryWindow = state.DisconnectedAtUtc.HasValue &&
                                          (now - state.DisconnectedAtUtc.Value) <= RecoveryWindow &&
                                          state.RemainingSeconds > 0;

                if (withinRecoveryWindow)
                {
                    state.InitialSeconds = Math.Max(state.InitialSeconds, baseSeconds);
                    state.RemainingSeconds = Math.Max(1, state.RemainingSeconds);
                    state.LastTickUtc = now;
                    state.DisconnectedAtUtc = null;
                    state.IsActiveSession = true;
                    finalRemaining = state.RemainingSeconds;
                    modeLog = $"còn thời gian khôi phục -> đếm tiếp từ {finalRemaining}s";
                }
                else if (baseSeconds > 0)
                {
                    state.InitialSeconds = baseSeconds;
                    state.RemainingSeconds = baseSeconds;
                    state.LastTickUtc = now;
                    state.DisconnectedAtUtc = null;
                    state.IsActiveSession = true;
                    state.LastPersistedSeconds = baseSeconds;
                    finalRemaining = baseSeconds;
                    modeLog = $"hết thời gian khôi phục/phạt -> đếm lại từ đầu {finalRemaining}s";
                }
                else
                {
                    _penalties.TryRemove(key, out _);
                }
            }
            else if (dbSeconds > 0)
            {
                int baseSeconds = Math.Max(dbSeconds, Protocol.MatchPenaltySeconds);
                _penalties[key] = new AccountPenaltyState
                {
                    InitialSeconds = baseSeconds,
                    RemainingSeconds = dbSeconds,
                    LastTickUtc = now,
                    DisconnectedAtUtc = null,
                    LastPersistedSeconds = dbSeconds,
                    IsActiveSession = true
                };
                finalRemaining = dbSeconds;
                modeLog = $"nạp từ DB & đếm tiếp từ {finalRemaining}s";
            }
        }

        if (finalRemaining > 0)
        {
            PersistPenaltyAsync(key, finalRemaining);
            _log.Info("MATCH", $"Đăng nhập AccountId={accountId}: {modeLog}");
        }
    }

    /// <summary>Gọi khi mất kết nối / thoát / đóng tab để ghi nhận mốc bắt đầu tính thời gian khôi phục.</summary>
    public void OnUserDisconnected(Session? session)
    {
        if (session == null) return;
        var key = NormalizeAccountKey(session.AccountId ?? session.DbAccountId?.ToString(), session.PlayerId);
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            if (_penalties.TryGetValue(key, out var state))
            {
                AdvancePenaltyForKey(key, state.IsActiveSession, now);
                if (_penalties.TryGetValue(key, out var current))
                {
                    current.IsActiveSession = false;
                    current.DisconnectedAtUtc ??= now;
                    current.LastTickUtc = now;
                }
            }
        }
    }

    void AdvancePenaltyForKey(string key, bool isLoggedInNow, DateTime nowUtc)
    {
        if (!_penalties.TryGetValue(key, out var state)) return;

        if (state.RemainingSeconds <= 0)
        {
            if (state.LastPersistedSeconds > 0)
                PersistPenaltyAsync(key, 0);
            _penalties.TryRemove(key, out _);
            return;
        }

        state.IsActiveSession = isLoggedInNow;
        bool changed = false;

        if (isLoggedInNow)
        {
            state.DisconnectedAtUtc = null;
            int elapsedSec = Math.Max(0, (int)(nowUtc - state.LastTickUtc).TotalSeconds);
            if (elapsedSec > 0)
            {
                int nextSec = Math.Max(0, state.RemainingSeconds - elapsedSec);
                if (nextSec != state.RemainingSeconds)
                {
                    state.RemainingSeconds = nextSec;
                    changed = true;
                }
                state.LastTickUtc = nowUtc;
            }
        }
        else
        {
            state.DisconnectedAtUtc ??= nowUtc;
            state.LastTickUtc = nowUtc;
        }

        if (state.RemainingSeconds <= 0)
        {
            _penalties.TryRemove(key, out _);
            if (state.LastPersistedSeconds != 0)
            {
                state.LastPersistedSeconds = 0;
                PersistPenaltyAsync(key, 0);
            }
        }
        else if (changed && state.RemainingSeconds != state.LastPersistedSeconds)
        {
            state.LastPersistedSeconds = state.RemainingSeconds;
            PersistPenaltyAsync(key, state.RemainingSeconds);
        }
    }

    public int GetRemainingBanSeconds(string playerId)
    {
        var key = ResolvePenaltyKey(playerId);
        var room = _rooms.FindByPlayer(playerId);
        var session = room?.GetMember(playerId)?.Session;
        bool loggedIn = IsSessionActivelyLoggedIn(session);

        lock (_lock)
        {
            AdvancePenaltyForKey(key, loggedIn, DateTime.UtcNow);
            return _penalties.TryGetValue(key, out var state) ? Math.Max(0, state.RemainingSeconds) : 0;
        }
    }

    public int GetRemainingBanSeconds(Session session)
    {
        var key = NormalizeAccountKey(session.AccountId ?? session.DbAccountId?.ToString(), session.PlayerId);
        bool loggedIn = IsSessionActivelyLoggedIn(session);

        lock (_lock)
        {
            AdvancePenaltyForKey(key, loggedIn, DateTime.UtcNow);
            return _penalties.TryGetValue(key, out var state) ? Math.Max(0, state.RemainingSeconds) : 0;
        }
    }

    public void BanPlayer(string playerId, int seconds = Protocol.MatchPenaltySeconds)
    {
        _savedElapsed.TryRemove(playerId, out _);
        _inQueue.TryRemove(playerId, out _);

        var room = _rooms.FindByPlayer(playerId);
        var session = room?.GetMember(playerId)?.Session;
        var key = ResolvePenaltyKey(playerId, session);
        bool loggedIn = IsSessionActivelyLoggedIn(session);
        var now = DateTime.UtcNow;
        int clamped = Math.Max(0, seconds);

        int finalSeconds;
        lock (_lock)
        {
            if (_penalties.TryGetValue(key, out var existing))
            {
                int next = Math.Max(existing.RemainingSeconds, clamped);
                existing.InitialSeconds = Math.Max(existing.InitialSeconds, next);
                existing.RemainingSeconds = next;
                existing.LastTickUtc = now;
                existing.DisconnectedAtUtc = loggedIn ? null : now;
                existing.IsActiveSession = loggedIn;
                existing.LastPersistedSeconds = next;
                finalSeconds = next;
            }
            else
            {
                _penalties[key] = new AccountPenaltyState
                {
                    InitialSeconds = clamped,
                    RemainingSeconds = clamped,
                    LastTickUtc = now,
                    DisconnectedAtUtc = loggedIn ? null : now,
                    LastPersistedSeconds = clamped,
                    IsActiveSession = loggedIn
                };
                finalSeconds = clamped;
            }
        }

        PersistPenaltyAsync(key, finalSeconds);
        _log.Warn("MATCH", $"Cấm ghép trận Rank/Thường {finalSeconds}s gắn với tài khoản key={key} (playerId={playerId[..Math.Min(8, playerId.Length)]})");
    }

    public void ClearPenalty(string playerId, Session? session = null)
    {
        var key = ResolvePenaltyKey(playerId, session);
        lock (_lock)
        {
            _penalties.TryRemove(key, out _);
        }
        PersistPenaltyAsync(key, 0);
        _log.Info("MATCH", $"Đã reset thời gian phạt cho key={key}");
    }

    public void ClearSavedElapsed(IEnumerable<string> playerIds)
    {
        foreach (var id in playerIds)
            _savedElapsed.TryRemove(id, out _);
    }

    /// <summary>Đưa người đã sẵn sàng quay lại hàng chờ và tiếp tục đếm từ đúng mốc thời gian tìm trận cũ.</summary>
    public void RequeueAfterReadyCheck(Session session, bool isRanked)
    {
        if (!IsSessionActivelyLoggedIn(session)) return;
        if (GetRemainingBanSeconds(session) > 0) return;

        lock (_lock)
        {
            if (_inQueue.ContainsKey(session.PlayerId)) return;

            TimeSpan priorElapsed = TimeSpan.Zero;
            if (_savedElapsed.TryRemove(session.PlayerId, out var saved) && saved > TimeSpan.Zero)
                priorElapsed = saved;

            var entry = new QueueEntry
            {
                Session = session,
                IsRanked = isRanked,
                RankPoints = isRanked ? session.RankPoints : 0,
                EnqueuedAtUtc = DateTime.UtcNow - priorElapsed
            };

            var queue = isRanked ? _rankedQueue : _casualQueue;
            queue.Add(entry);
            _inQueue[session.PlayerId] = isRanked;

            _log.Info("MATCH", $"\"{session.PlayerName}\" quay lại hàng chờ {(isRanked ? "RANK" : "CASUAL")} tại mốc {(int)priorElapsed.TotalSeconds}s");
            SendStatusLocked(entry, queue.Count);
        }
    }

    public (bool Ok, string ErrorCode, string ErrorText) Enqueue(Session session, bool isRanked)
    {
        int banLeft = GetRemainingBanSeconds(session);
        if (banLeft > 0)
            return (false, ErrorCodes.MatchBanned, $"Tài khoản của bạn đang bị cấm ghép trận Rank/Thường trong {banLeft} giây.");

        if (_rooms.FindByPlayer(session.PlayerId) != null)
            return (false, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");

        if (session.Conn == null)
        {
            _log.Warn("MATCH", $"Chặn \"{session.PlayerName}\" tìm trận: ConnNull=True, State={session.State}");
            return (false, ErrorCodes.BadPayload, "Kết nối chưa sẵn sàng để tìm trận");
        }

        if (session.State == ConnState.LeftMatch)
        {
            session.State = ConnState.Connected;
        }

        if (session.State != ConnState.Connected)
        {
            _log.Warn("MATCH", $"Chặn \"{session.PlayerName}\" tìm trận: ConnNull=False, State={session.State}");
            return (false, ErrorCodes.BadPayload, "Kết nối chưa sẵn sàng để tìm trận");
        }

        lock (_lock)
        {
            if (_inQueue.ContainsKey(session.PlayerId))
                return (false, ErrorCodes.AlreadyInQueue, "Bạn đang ở trong hàng chờ ghép trận");

            DateTime enqueuedAt = DateTime.UtcNow;
            if (_savedElapsed.TryRemove(session.PlayerId, out var priorElapsed) && priorElapsed > TimeSpan.Zero)
                enqueuedAt = enqueuedAt - priorElapsed;

            var entry = new QueueEntry
            {
                Session = session,
                IsRanked = isRanked,
                RankPoints = isRanked ? session.RankPoints : 0,
                EnqueuedAtUtc = enqueuedAt
            };

            var queue = isRanked ? _rankedQueue : _casualQueue;
            queue.Add(entry);
            _inQueue[session.PlayerId] = isRanked;

            _log.Info("MATCH", $"\"{session.PlayerName}\" (rank={session.RankPoints}) vào hàng chờ {(isRanked ? "RANK" : "CASUAL")} ({queue.Count} người)");

            TryMatchLocked(isRanked);

            if (_inQueue.ContainsKey(session.PlayerId))
            {
                SendStatusLocked(entry, queue.Count);
            }
        }

        return (true, "", "");
    }

    public bool Cancel(string playerId)
    {
        lock (_lock)
        {
            _savedElapsed.TryRemove(playerId, out _);
            if (!_inQueue.TryRemove(playerId, out var isRanked))
                return false;

            var queue = isRanked ? _rankedQueue : _casualQueue;
            var entry = queue.FirstOrDefault(e => e.Session.PlayerId == playerId);
            queue.RemoveAll(e => e.Session.PlayerId == playerId);

            var playerName = entry?.Session.PlayerName ?? "Unknown";
            _log.Info("MATCH", $"\"{playerName}\" (id={playerId[..Math.Min(8, playerId.Length)]}) đã rời hàng chờ ghép trận");
            return true;
        }
    }

    public void RemovePlayer(string playerId) => Cancel(playerId);

    /// <summary>Gọi định kỳ mỗi 1 giây để tự trừ thời gian phạt ngay khi tài khoản đang đăng nhập, nới ngưỡng Rank và ghép cặp.</summary>
    public void Tick()
    {
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            foreach (var kv in _penalties.ToArray())
            {
                var qEntry = _rankedQueue.FirstOrDefault(e => NormalizeAccountKey(e.Session.AccountId ?? e.Session.DbAccountId?.ToString(), e.Session.PlayerId) == kv.Key)
                          ?? _casualQueue.FirstOrDefault(e => NormalizeAccountKey(e.Session.AccountId ?? e.Session.DbAccountId?.ToString(), e.Session.PlayerId) == kv.Key);

                bool hasActiveSession = kv.Value.IsActiveSession ||
                                        IsSessionActivelyLoggedIn(qEntry?.Session) ||
                                        _rooms.HasActiveMemberForAccountKey(kv.Key);

                AdvancePenaltyForKey(kv.Key, hasActiveSession, now);
            }

            TryMatchLocked(true);
            TryMatchLocked(false);

            foreach (var entry in _rankedQueue)
                SendStatusLocked(entry, _rankedQueue.Count);

            foreach (var entry in _casualQueue)
                SendStatusLocked(entry, _casualQueue.Count);
        }
    }

    void TryMatchLocked(bool isRanked)
    {
        var queue = isRanked ? _rankedQueue : _casualQueue;

        queue.RemoveAll(e =>
        {
            bool invalid = e.Session.Conn == null ||
                           e.Session.State == ConnState.LeftMatch ||
                           GetRemainingBanSeconds(e.Session) > 0 ||
                           _rooms.FindByPlayer(e.Session.PlayerId) != null;
            if (invalid) _inQueue.TryRemove(e.Session.PlayerId, out _);
            return invalid;
        });

        if (queue.Count < Protocol.MinPlayers) return;

        var now = DateTime.UtcNow;
        List<QueueEntry>? group = null;

        if (!isRanked)
        {
            int take = Math.Min(Protocol.MaxPlayers, queue.Count);
            var candidates = queue
                .OrderBy(x => x.EnqueuedAtUtc)
                .Take(take)
                .ToList();

            double earliestWaitedSec = (now - candidates[0].EnqueuedAtUtc).TotalSeconds;
            if (candidates.Count >= Protocol.MaxPlayers || earliestWaitedSec >= GatherWindowSeconds)
            {
                group = candidates;
            }
        }
        else
        {
            foreach (var anchor in queue.OrderBy(x => x.EnqueuedAtUtc))
            {
                int waitedSec = Math.Max(0, (int)(now - anchor.EnqueuedAtUtc).TotalSeconds);
                int spread = Math.Min(MaxRankSpread, BaseRankSpread + (waitedSec / SpreadIntervalSeconds) * SpreadStep);

                var candidates = queue
                    .Where(x => Math.Abs(x.RankPoints - anchor.RankPoints) <= spread)
                    .OrderBy(x => Math.Abs(x.RankPoints - anchor.RankPoints))
                    .ThenBy(x => x.EnqueuedAtUtc)
                    .Take(Protocol.MaxPlayers)
                    .ToList();

                if (candidates.Count >= Protocol.MinPlayers)
                {
                    double earliestWaitedSec = (now - candidates.Min(x => x.EnqueuedAtUtc)).TotalSeconds;
                    if (candidates.Count >= Protocol.MaxPlayers || earliestWaitedSec >= GatherWindowSeconds)
                    {
                        group = candidates;
                        break;
                    }
                }
            }
        }

        if (group == null) return;

        var foundAtUtc = DateTime.UtcNow;
        foreach (var item in group)
        {
            var elapsed = foundAtUtc - item.EnqueuedAtUtc;
            _savedElapsed[item.Session.PlayerId] = elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
            queue.Remove(item);
            _inQueue.TryRemove(item.Session.PlayerId, out _);
        }

        var host = group[0].Session;
        var room = _rooms.Create(host, isMatchReadyCheck: true, isRankedMatch: isRanked, matchmaking: this);
        if (room == null)
        {
            foreach (var item in group)
            {
                queue.Insert(0, item);
                _inQueue[item.Session.PlayerId] = isRanked;
            }
            return;
        }

        var createMsg = Message.Create(MessageTypes.CreateRoom, null, Guid.NewGuid().ToString("N"));
        room.Inbox.Writer.TryWrite(new ClientMessage(host, createMsg));

        foreach (var member in group.Skip(1))
        {
            var joinMsg = Message.Create(
                MessageTypes.JoinRoom,
                new JoinRoomPayload(room.Code),
                Guid.NewGuid().ToString("N"));
            room.Inbox.Writer.TryWrite(new ClientMessage(member.Session, joinMsg));
        }

        var players = group.Select((x, idx) => new PlayerPublic(
            x.Session.PlayerId,
            x.Session.PlayerName,
            WireStatus.Connected,
            false,
            idx == 0)).ToList();

        var matchFoundJson = Message.Create(
            MessageTypes.MatchFound,
            new MatchFoundPayload(room.Code, isRanked, players)).ToJson();

        foreach (var item in group)
        {
            item.Session.Conn?.Enqueue(matchFoundJson);
        }

        _log.Ok("MATCH", $"Ghép xong phòng chờ sẵn sàng {room.Code} ({(isRanked ? "RANK" : "CASUAL")}) với {group.Count} người chơi");
    }

    static void SendStatusLocked(QueueEntry entry, int queuedCount)
    {
        int elapsed = Math.Max(0, (int)(DateTime.UtcNow - entry.EnqueuedAtUtc).TotalSeconds);
        var json = Message.Create(
            MessageTypes.MatchStatus,
            new MatchStatusPayload(entry.IsRanked, queuedCount, Protocol.MinPlayers, elapsed)).ToJson();
        entry.Session.Conn?.Enqueue(json);
    }
}