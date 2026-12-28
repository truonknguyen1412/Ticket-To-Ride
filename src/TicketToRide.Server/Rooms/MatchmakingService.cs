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
        public int LastSentElapsedSec { get; set; } = -1;
        public int LastSentQueueCount { get; set; } = -1;
    }

    sealed class AccountPenaltyState
    {
        public int InitialSeconds { get; set; }
        public int RemainingSeconds { get; set; }
        public DateTime LastTickUtc { get; set; }
        public DateTime? DisconnectedAtUtc { get; set; }
        public int LastPersistedSeconds { get; set; }
        public bool IsActiveSession { get; set; }
        public Session? ActiveSession { get; set; }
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
    readonly ConcurrentDictionary<string, long> _persistSeq = new(); // accountKey -> số thứ tự ghi DB chống ghi ngược
    readonly ConcurrentDictionary<string, SemaphoreSlim> _persistLocks = new(); // accountKey -> khóa tuần tự ghi DB
    DateTime? _casualGatherStartUtc;
    readonly Dictionary<string, DateTime> _rankedGatherStartUtc = new(); // anchorPlayerId -> thời điểm bắt đầu đủ >= MinPlayers
    DateTime _lastRankedNoMatchLogUtc = DateTime.MinValue;
    DateTime _lastCasualNoMatchLogUtc = DateTime.MinValue;

    // Ngưỡng chênh lệch điểm rank: cơ bản 50 (khóa chênh max-min <= spread), tự nới +50 mỗi 5s chờ (tối đa 400)
    const int BaseRankSpread = 50;
    const int SpreadStep = 50;
    const int SpreadIntervalSeconds = 5;
    const int MaxRankSpread = 400;

    // Cửa sổ gom nhóm ngắn (2s) khi mới có 2-3 người để kịp ghép đủ 3-4 người cùng lúc (đủ 4 người thì nổ trận ngay)
    const int GatherWindowSeconds = 2;

    public MatchmakingService(RoomManager rooms, ServerLogger log, AccountStore? accounts = null)
    {
        _rooms = rooms;
        _log = log;
        _accounts = accounts;
    }

    /// <summary>Ưu tiên SQL DbAccountId (Guid) để khớp tuyệt đối với DB và OnUserLoggedInAsync.</summary>
    public static string BuildAccountKey(Session session) =>
        NormalizeAccountKey(session.DbAccountId?.ToString("D") ?? session.AccountId, session.PlayerId);

    public static string NormalizeAccountKey(string? accountId, string fallbackPlayerId) =>
        !string.IsNullOrWhiteSpace(accountId) ? $"ACC:{accountId.Trim().ToLowerInvariant()}" : $"PLR:{fallbackPlayerId}";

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
            return BuildAccountKey(session);

        lock (_lock)
        {
            var qEntry = _rankedQueue.FirstOrDefault(e => e.Session.PlayerId == playerId)
                      ?? _casualQueue.FirstOrDefault(e => e.Session.PlayerId == playerId);
            if (qEntry != null)
                return BuildAccountKey(qEntry.Session);
        }

        var room = _rooms.FindByPlayer(playerId);
        var member = room?.GetMember(playerId);
        if (member != null)
            return BuildAccountKey(member.Session);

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
        long seq = _persistSeq.AddOrUpdate(key, 1, (_, old) => old + 1);
        var gate = _persistLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

        _ = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try
            {
                if (seq != _persistSeq.GetValueOrDefault(key)) return;
                await _accounts.SetMatchmakingPenaltySecondsAsync(accountId, clamped);
            }
            catch (Exception ex)
            {
                _log.Warn("MATCH", $"Không lưu được thời gian phạt ({clamped}s) cho AccountId={accountId}: {ex.Message}");
            }
            finally
            {
                gate.Release();
            }
        });
    }

    /// <summary>
    /// Gọi ngay khi đăng nhập thành công:
    /// - Nạp phạt từ DB nếu có
    /// - Nếu phiên đang hoạt động hoặc mất kết nối còn trong thời gian khôi phục: giữ nguyên số giây còn lại và đếm tiếp
    /// - Nếu đã quá thời gian khôi phục hoặc đã hết thời gian phạt trước đó: đếm lại từ đầu mức phạt ban đầu
    /// - Bật phiên đang hoạt động để Tick() đếm ngược liên tục ngay khi đăng nhập
    /// </summary>
    public async Task OnUserLoggedInAsync(Guid accountId, Session session, CancellationToken ct = default)
    {
        var key = NormalizeAccountKey(accountId.ToString("D"), session.PlayerId);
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
                bool keepCurrentRemaining = state.RemainingSeconds > 0 &&
                                            (state.IsActiveSession ||
                                             (state.DisconnectedAtUtc.HasValue &&
                                              (now - state.DisconnectedAtUtc.Value) <= RecoveryWindow));

                if (keepCurrentRemaining)
                {
                    bool wasActive = state.IsActiveSession;
                    state.InitialSeconds = Math.Max(state.InitialSeconds, baseSeconds);
                    state.RemainingSeconds = Math.Max(1, state.RemainingSeconds);
                    state.LastTickUtc = now;
                    state.DisconnectedAtUtc = null;
                    state.IsActiveSession = true;
                    state.ActiveSession = session;
                    finalRemaining = state.RemainingSeconds;
                    modeLog = wasActive
                        ? $"đăng nhập thay thế phiên đang hoạt động -> giữ nguyên & đếm tiếp từ {finalRemaining}s"
                        : $"còn thời gian khôi phục -> đếm tiếp từ {finalRemaining}s";
                }
                else if (baseSeconds > 0)
                {
                    state.InitialSeconds = baseSeconds;
                    state.RemainingSeconds = baseSeconds;
                    state.LastTickUtc = now;
                    state.DisconnectedAtUtc = null;
                    state.IsActiveSession = true;
                    state.ActiveSession = session;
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
                    IsActiveSession = true,
                    ActiveSession = session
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
        var key = BuildAccountKey(session);
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            if (_penalties.TryGetValue(key, out var state))
            {
                // Bỏ qua nếu đây chỉ là socket/phiên cũ đã bị thay thế bởi phiên đăng nhập mới hơn
                if (state.ActiveSession != null && !ReferenceEquals(state.ActiveSession, session))
                    return;

                AdvancePenaltyForKey(key, state.IsActiveSession, now);
                if (_penalties.TryGetValue(key, out var current))
                {
                    current.IsActiveSession = false;
                    current.ActiveSession = null;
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
            {
                state.LastPersistedSeconds = 0;
                PersistPenaltyAsync(key, 0);
            }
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

    int GetRemainingBanSecondsLocked(Session session, DateTime nowUtc)
    {
        var key = BuildAccountKey(session);
        bool loggedIn = IsSessionActivelyLoggedIn(session);
        AdvancePenaltyForKey(key, loggedIn, nowUtc);
        return _penalties.TryGetValue(key, out var state) ? Math.Max(0, state.RemainingSeconds) : 0;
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
        lock (_lock)
        {
            return GetRemainingBanSecondsLocked(session, DateTime.UtcNow);
        }
    }

    public void BanPlayer(Session session, int seconds = Protocol.MatchPenaltySeconds) =>
        BanPlayerCore(session.PlayerId, session, seconds);

    public void BanPlayer(string playerId, int seconds = Protocol.MatchPenaltySeconds)
    {
        var room = _rooms.FindByPlayer(playerId);
        var session = room?.GetMember(playerId)?.Session;
        BanPlayerCore(playerId, session, seconds);
    }

    void BanPlayerCore(string playerId, Session? session, int seconds)
    {
        _savedElapsed.TryRemove(playerId, out _);
        _inQueue.TryRemove(playerId, out _);

        var key = ResolvePenaltyKey(playerId, session);
        bool loggedIn = IsSessionActivelyLoggedIn(session);
        var now = DateTime.UtcNow;
        int clamped = Math.Max(0, seconds);

        int finalSeconds;
        lock (_lock)
        {
            _rankedGatherStartUtc.Remove(playerId);
            int removedRanked = _rankedQueue.RemoveAll(e => e.Session.PlayerId == playerId);
            int removedCasual = _casualQueue.RemoveAll(e => e.Session.PlayerId == playerId);
            if (removedRanked > 0) BroadcastQueueStatusLocked(_rankedQueue, now);
            if (removedCasual > 0) BroadcastQueueStatusLocked(_casualQueue, now);

            if (_penalties.TryGetValue(key, out var existing))
            {
                int next = Math.Max(existing.RemainingSeconds, clamped);
                existing.InitialSeconds = Math.Max(existing.InitialSeconds, next);
                existing.RemainingSeconds = next;
                existing.LastTickUtc = now;
                existing.DisconnectedAtUtc = loggedIn ? null : now;
                existing.IsActiveSession = loggedIn;
                if (loggedIn && session != null)
                    existing.ActiveSession = session;
                else if (!loggedIn)
                    existing.ActiveSession = null;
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
                    IsActiveSession = loggedIn,
                    ActiveSession = loggedIn ? session : null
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

            var now = DateTime.UtcNow;
            TimeSpan priorElapsed = TimeSpan.Zero;
            if (_savedElapsed.TryRemove(session.PlayerId, out var saved) && saved > TimeSpan.Zero)
                priorElapsed = saved;

            var entry = new QueueEntry
            {
                Session = session,
                IsRanked = isRanked,
                RankPoints = isRanked ? session.RankPoints : 0,
                EnqueuedAtUtc = now - priorElapsed
            };

            var queue = isRanked ? _rankedQueue : _casualQueue;
            queue.Add(entry);
            _inQueue[session.PlayerId] = isRanked;

            _log.Info("MATCH", $"\"{session.PlayerName}\" quay lại hàng chờ {(isRanked ? "RANK" : "CASUAL")} tại mốc {(int)priorElapsed.TotalSeconds}s");
            BroadcastQueueStatusLocked(queue, now);
        }
    }

    public (bool Ok, string ErrorCode, string ErrorText) Enqueue(Session session, bool isRanked)
    {
        int banLeft = GetRemainingBanSeconds(session);
        if (banLeft > 0)
            return (false, ErrorCodes.MatchBanned, $"Tài khoản của bạn đang bị cấm ghép trận Rank/Thường trong {banLeft} giây.");

        if (_rooms.FindByPlayer(session.PlayerId) != null)
            return (false, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");

        if (session.Conn == null || session.State != ConnState.Connected)
        {
            _log.Warn("MATCH", $"Chặn \"{session.PlayerName}\" tìm trận: ConnNull={session.Conn == null}, State={session.State}");
            return (false, ErrorCodes.BadPayload, "Kết nối chưa sẵn sàng để tìm trận");
        }

        lock (_lock)
        {
            if (_inQueue.ContainsKey(session.PlayerId))
                return (false, ErrorCodes.AlreadyInQueue, "Bạn đang ở trong hàng chờ ghép trận");

            DateTime now = DateTime.UtcNow;
            DateTime enqueuedAt = now;
            if (_savedElapsed.TryRemove(session.PlayerId, out var priorElapsed) && priorElapsed > TimeSpan.Zero)
                enqueuedAt = now - priorElapsed;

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

            // Cập nhật ngay sĩ số phù hợp & thời gian cho toàn bộ người đang ở trong hàng chờ
            BroadcastQueueStatusLocked(queue, DateTime.UtcNow);
        }

        return (true, "", "");
    }

    public bool Cancel(string playerId)
    {
        lock (_lock)
        {
            _savedElapsed.TryRemove(playerId, out _);
            _rankedGatherStartUtc.Remove(playerId);

            if (!_inQueue.TryRemove(playerId, out var isRanked))
                return false;

            var queue = isRanked ? _rankedQueue : _casualQueue;
            var entry = queue.FirstOrDefault(e => e.Session.PlayerId == playerId);
            queue.RemoveAll(e => e.Session.PlayerId == playerId);

            if (!isRanked && queue.Count < Protocol.MinPlayers)
                _casualGatherStartUtc = null;

            BroadcastQueueStatusLocked(queue, DateTime.UtcNow);

            var playerName = entry?.Session.PlayerName ?? "Unknown";
            _log.Info("MATCH", $"\"{playerName}\" (id={playerId[..Math.Min(8, playerId.Length)]}) đã rời hàng chờ ghép trận");
            return true;
        }
    }

    public void RemovePlayer(string playerId) => Cancel(playerId);

    /// <summary>Gọi định kỳ mỗi 200ms từ GameServer để trừ phạt, ghép cặp và đồng bộ thời gian chính xác (chỉ gửi khi số giây/sĩ số phù hợp đổi).</summary>
    public void Tick()
    {
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            foreach (var kv in _penalties.ToArray())
            {
                var qEntry = _rankedQueue.FirstOrDefault(e => string.Equals(BuildAccountKey(e.Session), kv.Key, StringComparison.OrdinalIgnoreCase))
                          ?? _casualQueue.FirstOrDefault(e => string.Equals(BuildAccountKey(e.Session), kv.Key, StringComparison.OrdinalIgnoreCase));

                bool hasActiveSession =
                    (kv.Value.ActiveSession != null ? IsSessionActivelyLoggedIn(kv.Value.ActiveSession) : kv.Value.IsActiveSession) ||
                    IsSessionActivelyLoggedIn(qEntry?.Session) ||
                    _rooms.HasActiveMemberForAccountKey(kv.Key);

                AdvancePenaltyForKey(kv.Key, hasActiveSession, now);
            }

            TryMatchLocked(true);
            TryMatchLocked(false);

            var postMatchNow = DateTime.UtcNow;
            BroadcastQueueStatusLocked(_rankedQueue, postMatchNow);
            BroadcastQueueStatusLocked(_casualQueue, postMatchNow);
        }
    }

    void TryMatchLocked(bool isRanked)
    {
        var queue = isRanked ? _rankedQueue : _casualQueue;
        var now = DateTime.UtcNow;

        queue.RemoveAll(e =>
        {
            bool invalid = e.Session.Conn == null ||
                           e.Session.State != ConnState.Connected ||
                           GetRemainingBanSecondsLocked(e.Session, now) > 0 ||
                           _rooms.FindByPlayer(e.Session.PlayerId) != null;
            if (invalid)
            {
                _inQueue.TryRemove(e.Session.PlayerId, out _);
                _savedElapsed.TryRemove(e.Session.PlayerId, out _);
                _rankedGatherStartUtc.Remove(e.Session.PlayerId);
            }
            return invalid;
        });

        while (queue.Count >= Protocol.MinPlayers)
        {
            now = DateTime.UtcNow;
            List<QueueEntry>? group = null;
            string? waitReason = null;

            if (!isRanked)
            {
                var candidates = PickDistinctCandidates(queue.OrderBy(x => x.EnqueuedAtUtc), Protocol.MaxPlayers);

                if (candidates.Count >= Protocol.MaxPlayers)
                {
                    group = candidates;
                }
                else if (candidates.Count >= Protocol.MinPlayers)
                {
                    _casualGatherStartUtc ??= now;
                    double gathered = (now - _casualGatherStartUtc.Value).TotalSeconds;
                    if (gathered >= GatherWindowSeconds)
                        group = candidates;
                    else
                        waitReason = $"CASUAL đang gom thêm người ({gathered:0.0}/{GatherWindowSeconds}s)";
                }
                else
                {
                    _casualGatherStartUtc = null;
                    waitReason = "CASUAL có >=2 người nhưng bị trùng tài khoản hoặc trùng tên hiển thị";
                }
            }
            else
            {
                var eligibleAnchors = new HashSet<string>();

                foreach (var anchor in queue.OrderBy(x => x.EnqueuedAtUtc))
                {
                    int spread = GetRankSpread(anchor, now);
                    var candidates = BuildRankedCandidates(queue, anchor, spread);

                    if (candidates.Count >= Protocol.MinPlayers)
                    {
                        string anchorId = anchor.Session.PlayerId;
                        eligibleAnchors.Add(anchorId);

                        if (candidates.Count >= Protocol.MaxPlayers)
                        {
                            group = candidates;
                            break;
                        }

                        if (!_rankedGatherStartUtc.TryGetValue(anchorId, out var gatherStart))
                        {
                            gatherStart = now;
                            _rankedGatherStartUtc[anchorId] = gatherStart;
                        }

                        double gathered = (now - gatherStart).TotalSeconds;
                        if (gathered >= GatherWindowSeconds)
                        {
                            group = candidates;
                            break;
                        }
                        waitReason = $"RANK đã lọt ngưỡng (spread=±{spread}), đang gom thêm ({gathered:0.0}/{GatherWindowSeconds}s)";
                    }
                }

                if (group == null)
                {
                    foreach (var staleKey in _rankedGatherStartUtc.Keys.Where(k => !eligibleAnchors.Contains(k)).ToList())
                        _rankedGatherStartUtc.Remove(staleKey);

                    if (waitReason == null)
                    {
                        var detail = string.Join(", ", queue.Select(q =>
                            $"\"{q.Session.PlayerName}\"({q.RankPoints}đ, {Math.Max(0, (int)Math.Floor((now - q.EnqueuedAtUtc).TotalSeconds))}s, ±{GetRankSpread(q, now)}, key={BuildAccountKey(q.Session)})"));
                        waitReason = $"RANK chưa ghép được do chênh điểm vượt spread hoặc trùng tài khoản/tên: [{detail}]";
                    }
                }
            }

            if (group == null)
            {
                if (waitReason != null)
                {
                    ref var lastLog = ref (isRanked ? ref _lastRankedNoMatchLogUtc : ref _lastCasualNoMatchLogUtc);
                    if ((now - lastLog).TotalSeconds >= 5)
                    {
                        lastLog = now;
                        _log.Warn("MATCH", waitReason);
                    }
                }
                break;
            }

            var host = group[0].Session;
            var room = _rooms.Create(host, isMatchReadyCheck: true, isRankedMatch: isRanked, matchmaking: this);
            if (room == null)
            {
                _log.Error("MATCH", $"_rooms.Create trả null cho host \"{host.PlayerName}\" -> dừng ghép tick này");
                break;
            }

            var initCmd = new InitMatchReadyCheck(group.Select(x => x.Session).ToList(), isRanked);
            if (!room.Inbox.Writer.TryWrite(initCmd))
            {
                _log.Error("MATCH", $"Không ghi được InitMatchReadyCheck vào phòng {room.Code} -> đóng phòng rác và giữ lại hàng chờ");
                room.Shutdown();
                _rooms.UnbindFromRoom(host, room.Code);
                _rooms.Remove(room.Code);
                break;
            }

            var foundAtUtc = DateTime.UtcNow;
            foreach (var item in group)
            {
                var elapsed = foundAtUtc - item.EnqueuedAtUtc;
                _savedElapsed[item.Session.PlayerId] = elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
                queue.Remove(item);
                _inQueue.TryRemove(item.Session.PlayerId, out _);
                _rankedGatherStartUtc.Remove(item.Session.PlayerId);
            }

            if (!isRanked)
                _casualGatherStartUtc = null;

            _log.Ok("MATCH", $"Đã chuyển {group.Count} người sang phòng chờ sẵn sàng {room.Code} ({(isRanked ? "RANK" : "CASUAL")})");
        }

        if (queue.Count < Protocol.MinPlayers)
        {
            if (!isRanked) _casualGatherStartUtc = null;
            else _rankedGatherStartUtc.Clear();
        }
    }

    static int GetRankSpread(QueueEntry entry, DateTime nowUtc)
    {
        int waitedSec = Math.Max(0, (int)Math.Floor((nowUtc - entry.EnqueuedAtUtc).TotalSeconds));
        return Math.Min(MaxRankSpread, BaseRankSpread + (waitedSec / SpreadIntervalSeconds) * SpreadStep);
    }

    static List<QueueEntry> BuildRankedCandidates(List<QueueEntry> queue, QueueEntry anchor, int spread)
    {
        var ordered = queue
            .Where(x => x.Session.PlayerId == anchor.Session.PlayerId ||
                        Math.Abs(x.RankPoints - anchor.RankPoints) <= spread)
            .OrderBy(x => x.Session.PlayerId == anchor.Session.PlayerId ? -1 : Math.Abs(x.RankPoints - anchor.RankPoints))
            .ThenBy(x => x.EnqueuedAtUtc);

        // Đảm bảo chênh lệch giữa người Rank cao nhất và thấp nhất trong nhóm không vượt quá spread
        var candidates = new List<QueueEntry>();
        int minRank = anchor.RankPoints;
        int maxRank = anchor.RankPoints;
        foreach (var x in ordered)
        {
            if (candidates.Count >= Protocol.MaxPlayers) break;
            if (!IsDistinctForRoom(candidates, x)) continue;

            int nextMin = Math.Min(minRank, x.RankPoints);
            int nextMax = Math.Max(maxRank, x.RankPoints);
            if (nextMax - nextMin > spread) continue;

            candidates.Add(x);
            minRank = nextMin;
            maxRank = nextMax;
        }

        return candidates;
    }

    /// <summary>Tính số người thực sự có thể ghép chung với từng entry (dùng đúng luật spread và lọc trùng).</summary>
    static Dictionary<string, int> ComputeCompatibleCountsLocked(List<QueueEntry> queue, DateTime nowUtc)
    {
        var counts = new Dictionary<string, int>(queue.Count);
        foreach (var entry in queue)
            counts[entry.Session.PlayerId] = 1;

        if (queue.Count < 2)
            return counts;

        bool isRanked = queue[0].IsRanked;
        var orderedByWait = queue.OrderBy(x => x.EnqueuedAtUtc).ToList();

        if (!isRanked)
        {
            var group = PickDistinctCandidates(orderedByWait, Protocol.MaxPlayers);
            foreach (var member in group)
                counts[member.Session.PlayerId] = group.Count;

            foreach (var entry in orderedByWait)
            {
                if (counts[entry.Session.PlayerId] > 1) continue;
                var soloGroup = new List<QueueEntry> { entry };
                foreach (var other in orderedByWait)
                {
                    if (soloGroup.Count >= Protocol.MaxPlayers) break;
                    if (IsDistinctForRoom(soloGroup, other))
                        soloGroup.Add(other);
                }
                counts[entry.Session.PlayerId] = soloGroup.Count;
            }

            return counts;
        }

        foreach (var anchor in orderedByWait)
        {
            int spread = GetRankSpread(anchor, nowUtc);
            var candidates = BuildRankedCandidates(queue, anchor, spread);
            foreach (var member in candidates)
            {
                if (candidates.Count > counts[member.Session.PlayerId])
                    counts[member.Session.PlayerId] = candidates.Count;
            }
        }

        return counts;
    }

    static bool IsDistinctForRoom(List<QueueEntry> selected, QueueEntry candidate)
    {
        var candAcc = BuildAccountKey(candidate.Session);
        return selected.All(s =>
            s.Session.PlayerId != candidate.Session.PlayerId &&
            !string.Equals(BuildAccountKey(s.Session), candAcc, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Session.PlayerName, candidate.Session.PlayerName, StringComparison.OrdinalIgnoreCase));
    }

    static List<QueueEntry> PickDistinctCandidates(IEnumerable<QueueEntry> ordered, int max)
    {
        var result = new List<QueueEntry>();
        foreach (var x in ordered)
        {
            if (result.Count >= max) break;
            if (IsDistinctForRoom(result, x)) result.Add(x);
        }
        return result;
    }

    static void BroadcastQueueStatusLocked(List<QueueEntry> queue, DateTime nowUtc, bool force = false)
    {
        if (queue.Count == 0) return;
        var compatibleCounts = ComputeCompatibleCountsLocked(queue, nowUtc);
        foreach (var entry in queue)
            SendStatusLocked(entry, compatibleCounts.GetValueOrDefault(entry.Session.PlayerId, 1), nowUtc, force);
    }

    static void SendStatusLocked(QueueEntry entry, int queuedCount, DateTime nowUtc, bool force = false)
    {
        int elapsed = Math.Max(0, (int)Math.Floor((nowUtc - entry.EnqueuedAtUtc).TotalSeconds));
        if (!force && elapsed == entry.LastSentElapsedSec && queuedCount == entry.LastSentQueueCount)
            return;

        entry.LastSentElapsedSec = elapsed;
        entry.LastSentQueueCount = queuedCount;
        var json = Message.Create(
            MessageTypes.MatchStatus,
            new MatchStatusPayload(entry.IsRanked, queuedCount, Protocol.MinPlayers, elapsed)).ToJson();
        entry.Session.Conn?.Enqueue(json);
    }
}