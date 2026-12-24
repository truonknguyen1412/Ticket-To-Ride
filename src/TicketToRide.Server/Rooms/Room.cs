using System.Threading.Channels;
using TicketToRide.Shared;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public enum RoomStatus { Lobby, InGame, Ended, Recovering, Closed }

public sealed class Member
{
    public Member(Session session) => Session = session;
    public Session Session { get; }
    public bool Ready { get; set; }
}

public interface IGameEngine
{
    int StateVersion { get; }
    string CurrentTurnPlayerId { get; }
    bool IsSetupTicketsPhase { get; }
    object CreateSnapshot();
    void AdvanceTurnSkippingLeftMatch(IReadOnlyList<Member> members);
    (bool Ok, string ErrorCode, string ErrorText, object? StateDelta, bool GameEnded) ApplyAction(
        string playerId, Message msg, IReadOnlyList<Member> members);
}

public interface IMatchPersistence
{
    Task SaveMatchStepAsync(string roomCode, int stateVersion, string playerId, string? reqId, string cachedReply, object snapshot);
}

public sealed record ExternalMemberRemoval(string PlayerId, string? ReasonText = null) : RoomCommand;

public sealed class Room
{
    const int InGameGraceSeconds = 60;
    const int RecoveryConfirmSeconds = 60;
    const int EndedRetentionSeconds = 600;
    const int TurnTimeoutSeconds = Protocol.TurnSeconds;
    const int InboxCapacity = 1024; // SEC-02: giới hạn trần hàng đợi lệnh phòng

    enum TimerKind { LobbyGrace, InGameGrace, RecoveryConfirm, EndedCleanup }
    readonly record struct ActiveTimer(int Seq, TimerKind Kind);

    readonly SessionManager _sessions;
    readonly RoomManager _manager;
    readonly IGameEngine? _engine;
    readonly IMatchPersistence? _persistence;
    readonly SqlMatchPersistence? _sqlPersistence;
    readonly bool _isMatchReadyCheck; // true = Ghép trận (Rank/Casual), false = Tạo phòng bạn bè
    readonly bool _isRankedMatch;
    readonly MatchmakingService? _matchmaking;
    readonly ServerLogger? _log;
    readonly List<Member> _members = new();
    readonly List<Session> _leftMatchSessions = new();
    readonly Dictionary<(string PlayerId, string ReqId), string> _processed = new();
    readonly Dictionary<string, Queue<string>> _processedOrder = new();
    readonly Dictionary<string, ActiveTimer> _timers = new();
    readonly CancellationTokenSource _roomCts = new(); // SEC-01 & SEC-07: hủy sạch timer khi đóng/dừng phòng
    int _timersCancelled;
    Guid? _dbRoomId;
    Guid? _dbMatchId;
    int _seqCounter;
    int _endedTimerSeq;
    int _readyCheckRemaining;
    int _readyCheckSeq;
    bool _readyCheckStarted;
    bool _readyCheckResolved;

    // Bộ đếm thời gian lượt đi (60s)
    int _turnTimerSeq;
    string _trackedTurnPlayerId = "";
    int _trackedStateVersion = -1;

    public Room(
        string code,
        Session host,
        SessionManager sessions,
        RoomManager manager,
        IGameEngine? engine = null,
        IMatchPersistence? persistence = null,
        bool isMatchReadyCheck = false,
        bool isRankedMatch = false,
        MatchmakingService? matchmaking = null,
        ServerLogger? log = null)
    {
        Code = code;
        HostId = host.PlayerId;
        _sessions = sessions;
        _manager = manager;
        _engine = engine;
        _persistence = persistence;
        _sqlPersistence = persistence as SqlMatchPersistence;
        _isMatchReadyCheck = isMatchReadyCheck;
        _isRankedMatch = isRankedMatch;
        _matchmaking = matchmaking;
        _log = log;
        lock (_members) { _members.Add(new Member(host)); }
    }

    public string Code { get; }
    public string HostId { get; private set; }
    /// <summary>true = phòng "Tạo phòng" chơi với bạn bè (không phải ghép trận).</summary>
    public bool IsFriendRoom => !_isMatchReadyCheck;
    public RoomStatus Status { get; private set; } = RoomStatus.Lobby;
    public int CurrentStateVersion => _engine?.StateVersion ?? 0;
    public IReadOnlyList<Member> Members => _members;
    public IReadOnlyList<Member> GetMembersSnapshot()
    {
        lock (_members) { return _members.ToArray(); }
    }
    public Member? GetMember(string playerId) => Find(playerId);

    public string WireRoomStatus => Status switch
    {
        RoomStatus.Lobby => WireStatus.Lobby,
        RoomStatus.Ended or RoomStatus.Closed => WireStatus.Ended,
        _ => WireStatus.InGame,
    };

    public Channel<RoomCommand> Inbox { get; } =
        Channel.CreateBounded<RoomCommand>(new BoundedChannelOptions(InboxCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

    public Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            await foreach (var cmd in Inbox.Reader.ReadAllAsync())
            {
                try { await HandleAsync(cmd); }
                catch (Exception ex)
                {
                    LogError(ex.ToString());
                    if (cmd is ClientMessage c)
                        SendError(c.Session, c.Msg, ErrorCodes.InternalError, "Lỗi nội bộ của server");
                }
            }
        }
        finally
        {
            CancelRoomTimers();
            _roomCts.Dispose();
        }
    });

    /// <summary>SEC-07: Hủy toàn bộ timer và đóng sạch kênh Inbox khi Server dừng.</summary>
    public void Shutdown()
    {
        Status = RoomStatus.Closed;
        _readyCheckSeq++;
        _turnTimerSeq++;
        CancelRoomTimers();
        Inbox.Writer.TryComplete();
    }

    void CancelRoomTimers()
    {
        if (Interlocked.Exchange(ref _timersCancelled, 1) == 0)
        {
            try { _roomCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    async Task HandleAsync(RoomCommand cmd)
    {
        switch (cmd)
        {
            case ClientMessage c: await OnClientMessageAsync(c); break;
            case ConnectionLost l: await OnConnectionLostAsync(l.PlayerId); break;
            case ConnectionRestored r: OnConnectionRestored(r.PlayerId); break;
            case MemberLoggedOut o: await OnMemberLoggedOutAsync(o.PlayerId); break;
            case TimerFired t: await OnTimerFiredAsync(t); break;
            case RecoveryConfirm rc: await OnRecoveryConfirmAsync(rc); break;
            case ExternalMemberRemoval rem: await OnExternalMemberRemovalAsync(rem); break;
        }
    }

    async Task OnExternalMemberRemovalAsync(ExternalMemberRemoval rem)
    {
        var m = Find(rem.PlayerId);
        if (m == null) return;

        if (!string.IsNullOrWhiteSpace(rem.ReasonText))
        {
            m.Session.Conn?.Enqueue(Message.Create(
                MessageTypes.Error,
                new ErrorPayload(ErrorCodes.MatchBanned, rem.ReasonText)).ToJson());
        }

        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
        {
            await HandleReadyCheckPlayerExitedAsync(m, penalizeExited: true, reason: rem.ReasonText);
            return;
        }

        if (Status is RoomStatus.Lobby or RoomStatus.Ended)
        {
            if (_sqlPersistence != null && Status == RoomStatus.Lobby)
            {
                try { await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, m.Session, "Left"); } catch { }
            }
            RemoveMember(m);
            await AfterMemberRemovedAsync();
        }
        else if (Status is RoomStatus.InGame or RoomStatus.Recovering)
        {
            await TransitionMemberToLeftMatchAsync(m);
        }
    }

    async Task OnClientMessageAsync(ClientMessage c)
    {
        var s = c.Session;
        var msg = c.Msg;

        if (msg.ReqId != null && _processed.TryGetValue((s.PlayerId, msg.ReqId), out var cached))
        {
            s.Conn?.Enqueue(cached);
            return;
        }

        if (Status == RoomStatus.Ended && msg.Type is not (MessageTypes.LeaveRoom or MessageTypes.SyncRequest))
        {
            SendError(s, msg, ErrorCodes.GameEnded, "Trận đấu đã kết thúc");
            return;
        }

        if (Status == RoomStatus.Recovering && msg.Type is not (MessageTypes.RecoveryConfirm or MessageTypes.LeaveRoom))
        {
            SendError(s, msg, ErrorCodes.Recovering, "Server đang khôi phục ván, vui lòng xác nhận tiếp tục");
            return;
        }

        switch (msg.Type)
        {
            case MessageTypes.CreateRoom: await OnCreateRoomAsync(s, msg); break;
            case MessageTypes.JoinRoom: await OnJoinAsync(s, msg); break;
            case MessageTypes.SetReady: await OnSetReadyAsync(s, msg); break;
            case MessageTypes.StartGame: await OnStartGameAsync(s, msg); break;
            case MessageTypes.LeaveRoom: await OnLeaveAsync(s, msg); break;
            case MessageTypes.SyncRequest: OnSyncRequest(s, msg); break;
            case MessageTypes.RecoveryConfirm: await OnRecoveryConfirmAsync(new RecoveryConfirm(s.PlayerId, true), s, msg); break;
            case MessageTypes.Chat: OnChat(s, msg); break;
            default: await OnGameActionAsync(s, msg); break;
        }
    }

    async Task OnCreateRoomAsync(Session host, Message msg)
    {
        if (host.Conn != null) host.State = ConnState.Connected;
        var hostMember = Find(host.PlayerId);
        if (hostMember != null) hostMember.Ready = false;

        if (_sqlPersistence != null)
        {
            try { _dbRoomId = await _sqlPersistence.EnsureRoomCreatedAsync(Code, host, (byte)Protocol.MaxPlayers); }
            catch (Exception ex) { LogError($"Lỗi lưu CreateRoom: {ex.Message}"); }
        }

        SendAck(host, msg, new AckPayload(Code));

        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
        {
            EnsureReadyCheckStarted();
            BroadcastReadyCheck();
        }
        else
        {
            Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
        }
    }

    async Task OnJoinAsync(Session s, Message msg)
    {
        // SEC-03: Tái kiểm tra thành viên đang ở phòng hiện tại hoặc phòng khác trước khi nhận vào phòng
        if (Find(s.PlayerId) != null)
        {
            SendError(s, msg, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");
            return;
        }
        var existingRoom = _manager.FindByPlayer(s.PlayerId);
        if (existingRoom != null && !ReferenceEquals(existingRoom, this))
        {
            SendError(s, msg, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");
            return;
        }

        if (Status != RoomStatus.Lobby) { SendError(s, msg, ErrorCodes.RoomInGame, "Phòng đã bắt đầu ván"); return; }
        if (_members.Count >= Protocol.MaxPlayers) { SendError(s, msg, ErrorCodes.RoomFull, "Phòng đã đầy"); return; }
        if (_members.Any(m => string.Equals(m.Session.PlayerName, s.PlayerName, StringComparison.OrdinalIgnoreCase)))
        { SendError(s, msg, ErrorCodes.NameTaken, "Tên người chơi đã có trong phòng"); return; }

        // SEC-03: Gắn người chơi vào phòng một cách nguyên tử để chặn 2 JOIN_ROOM đồng thời (<1ms) vào 2 phòng
        if (!_manager.TryBind(s, Code))
        {
            var boundRoom = _manager.FindByPlayer(s.PlayerId);
            if (!ReferenceEquals(boundRoom, this))
            {
                SendError(s, msg, ErrorCodes.AlreadyInRoom, "Bạn đang ở trong một phòng");
                return;
            }
        }

        if (s.Conn != null) s.State = ConnState.Connected;
        lock (_members) { _members.Add(new Member(s) { Ready = false }); }

        if (_sqlPersistence != null)
        {
            try
            {
                _dbRoomId ??= await _sqlPersistence.EnsureRoomCreatedAsync(Code, _members[0].Session, (byte)Protocol.MaxPlayers);
                await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, s, "Joined");
            }
            catch (Exception ex) { LogError($"Lỗi lưu JoinRoom: {ex.Message}"); }
        }

        SendAck(s, msg, new AckPayload(Code));

        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
        {
            EnsureReadyCheckStarted();
            BroadcastReadyCheck();
        }
        else
        {
            Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
        }
    }

    void EnsureReadyCheckStarted()
    {
        if (_readyCheckStarted) return;
        _readyCheckStarted = true;
        _readyCheckRemaining = Protocol.ReadyCheckSeconds;
        var seq = ++_readyCheckSeq;
        var ct = _roomCts.Token;
        // SEC-01 & SEC-07: Dùng PeriodicTimer + CancellationToken và điều kiện thoát tường minh
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (Status != RoomStatus.Lobby || _readyCheckResolved || seq != _readyCheckSeq)
                        break;
                    if (!Inbox.Writer.TryWrite(new TimerFired(seq, "__READY_CHECK__")))
                        break;
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    void BroadcastReadyCheck() =>
        Broadcast(Message.Create(MessageTypes.ReadyCheckUpdated,
            new ReadyCheckUpdatedPayload(Code, _isRankedMatch, Math.Max(0, _readyCheckRemaining), BuildPlayersPublic())));

    async Task OnSetReadyAsync(Session s, Message msg)
    {
        var m = Find(s.PlayerId);
        if (m == null) { SendError(s, msg, ErrorCodes.NotInRoom, "Bạn không ở trong phòng"); return; }
        if (Status != RoomStatus.Lobby) { SendError(s, msg, ErrorCodes.RoomInGame, "Phòng đã bắt đầu ván"); return; }

        var p = msg.ReadPayload<SetReadyPayload>();
        if (p == null) { SendError(s, msg, ErrorCodes.BadPayload, "Thiếu trường ready"); return; }
        m.Ready = p.Ready;

        if (_isMatchReadyCheck)
        {
            if (_members.Count >= Protocol.MinPlayers &&
                _members.All(x => x.Ready && x.Session.State == ConnState.Connected))
            {
                _readyCheckSeq++;
                _readyCheckResolved = true;
                _matchmaking?.ClearSavedElapsed(_members.Select(x => x.Session.PlayerId));
                SendAck(s, msg, null);
                await StartMatchInternalAsync();
                return;
            }
            SendAck(s, msg, null);
            BroadcastReadyCheck();
            return;
        }

        SendAck(s, msg, null);
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
    }

    async Task OnStartGameAsync(Session s, Message msg)
    {
        if (Find(s.PlayerId) == null) { SendError(s, msg, ErrorCodes.NotInRoom, "Bạn không ở trong phòng"); return; }
        if (Status != RoomStatus.Lobby) { SendError(s, msg, ErrorCodes.RoomInGame, "Phòng đã bắt đầu ván"); return; }
        if (s.PlayerId != HostId) { SendError(s, msg, ErrorCodes.NotHost, "Chỉ chủ phòng được bắt đầu"); return; }
        if (_members.Count < Protocol.MinPlayers || _members.Count > Protocol.MaxPlayers)
        { SendError(s, msg, ErrorCodes.NotEnoughPlayers, "Cần 2–4 người chơi"); return; }
        if (_members.Any(m => m.Session.PlayerId != HostId && (!m.Ready || m.Session.State != ConnState.Connected)))
        { SendError(s, msg, ErrorCodes.NotAllReady, "Chưa phải ai cũng sẵn sàng"); return; }

        SendAck(s, msg, null);
        await StartMatchInternalAsync();
    }

    async Task StartMatchInternalAsync()
    {
        Status = RoomStatus.InGame;
        _leftMatchSessions.Clear();
        if (_engine is MatchGameEngine matchEngine)
            matchEngine.EnsureInitialized(_members);

        var fullSnap = _engine?.CreateSnapshot();

        if (_sqlPersistence != null)
        {
            try { _dbMatchId = await _sqlPersistence.StartMatchAsync(_dbRoomId, Code, _members, fullSnap); }
            catch (Exception ex) { LogError($"Lỗi lưu StartGame: {ex.Message}"); }
        }

        ResetTurnTimerIfNeeded();
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
        BroadcastPersonalizedSnapshots();
    }

    void ResetTurnTimerIfNeeded()
    {
        if (Status != RoomStatus.InGame || _engine == null || _engine.IsSetupTicketsPhase)
            return;

        string curPlayer = _engine.CurrentTurnPlayerId;
        int curVer = _engine.StateVersion;
        if (curPlayer == _trackedTurnPlayerId && curVer == _trackedStateVersion)
            return;

        _trackedTurnPlayerId = curPlayer;
        _trackedStateVersion = curVer;

        var seq = ++_turnTimerSeq;
        var ct = _roomCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(TurnTimeoutSeconds), ct);
                Inbox.Writer.TryWrite(new TimerFired(seq, "__TURN_TIMEOUT__"));
            }
            catch (OperationCanceledException) { }
        });
    }

    void PenalizeMemberForReadyCheck(Member member, string reason)
    {
        // Chỉ phạt khi đang ghép trận (Rank / Casual), không phạt phòng tạo tay
        if (!_isMatchReadyCheck) return;

        _matchmaking?.BanPlayer(member.Session.PlayerId, Protocol.MatchPenaltySeconds);
        member.Session.Conn?.Enqueue(Message.Create(
            MessageTypes.MatchPenalty,
            new MatchPenaltyPayload(Protocol.MatchPenaltySeconds, reason)).ToJson());
    }

    void RequeueSurvivorsToMatchmaking(IEnumerable<Member> survivors)
    {
        foreach (var good in survivors)
        {
            if (good.Session.State == ConnState.LeftMatch) continue;
            RemoveMember(good);
            if (good.Session.Conn != null && good.Session.State == ConnState.Connected)
            {
                _matchmaking?.RequeueAfterReadyCheck(good.Session, _isRankedMatch);
                good.Session.Conn.Enqueue(Message.Create(
                    MessageTypes.MatchStatus,
                    new MatchStatusPayload(_isRankedMatch, 1, Protocol.MinPlayers, 0)).ToJson());
            }
        }
    }

    async Task HandleReadyCheckPlayerExitedAsync(Member exitedMember, bool penalizeExited, string? reason = null)
    {
        if (Status != RoomStatus.Lobby || !_isMatchReadyCheck || _readyCheckResolved) return;
        _readyCheckResolved = true;
        _readyCheckSeq++;

        if (penalizeExited)
        {
            PenalizeMemberForReadyCheck(
                exitedMember,
                reason ?? $"Bạn thoát/mất kết nối khi đang xác nhận sẵn sàng nên bị cấm ghép trận Rank/Thường trong {Protocol.MatchPenaltySeconds} giây.");
        }

        RemoveMember(exitedMember);

        var survivors = _members
            .Where(x => x.Session.Conn != null && x.Session.State == ConnState.Connected)
            .ToList();

        LogInfo($"Hủy ReadyCheck (chưa bắt đầu ván) do {exitedMember.Session.PlayerName} thoát -> {survivors.Count} người còn lại tiếp tục ghép trận.");
        RequeueSurvivorsToMatchmaking(survivors);
        await CloseAsync("Cancelled");
    }

    async Task ResolveReadyCheckTimeoutAsync()
    {
        if (Status != RoomStatus.Lobby || !_isMatchReadyCheck || _readyCheckResolved) return;

        if (_members.Count >= Protocol.MinPlayers &&
            _members.All(x => x.Ready && x.Session.State == ConnState.Connected))
        {
            _readyCheckResolved = true;
            _matchmaking?.ClearSavedElapsed(_members.Select(x => x.Session.PlayerId));
            await StartMatchInternalAsync();
            return;
        }

        _readyCheckResolved = true;
        var readyMembers = _members.Where(x => x.Ready && x.Session.State != ConnState.LeftMatch).ToList();
        var notReadyMembers = _members.Where(x => !x.Ready && x.Session.State != ConnState.LeftMatch).ToList();

        foreach (var bad in notReadyMembers)
        {
            PenalizeMemberForReadyCheck(
                bad,
                $"Bạn chưa sẵn sàng nên bị cấm ghép trận Rank/Thường trong {Protocol.MatchPenaltySeconds} giây.");
            RemoveMember(bad);
        }

        LogInfo($"Hết giờ ReadyCheck (chưa bắt đầu ván) -> {readyMembers.Count} người tiếp tục ghép trận.");
        RequeueSurvivorsToMatchmaking(readyMembers);
        await CloseAsync("Cancelled");
    }

    async Task OnGameActionAsync(Session s, Message msg)
    {
        var m = Find(s.PlayerId);
        if (m == null) { SendError(s, msg, ErrorCodes.NotInRoom, "Bạn không ở trong phòng"); return; }
        if (Status != RoomStatus.InGame) { SendError(s, msg, ErrorCodes.UnknownType, $"Phòng không xử lý thông điệp {msg.Type}"); return; }
        if (s.State != ConnState.Connected) { SendError(s, msg, ErrorCodes.InvalidState, "Trạng thái kết nối hiện tại không thể thực hiện hành động"); return; }
        if (_engine == null) { SendError(s, msg, ErrorCodes.InternalError, "GameEngine chưa được gắn vào phòng"); return; }

        // SEC-05: Chặn danh sách CardIds / TicketCodes rác vượt trần trước khi vào GameEngine
        if (msg.Type == MessageTypes.ClaimRoute)
        {
            var cp = msg.ReadPayload<ClaimRoutePayload>();
            if (cp?.CardIds is { Count: > ServerSecurityGuard.MaxCardIdsPerClaim })
            {
                SendError(s, msg, ErrorCodes.BadPayload, $"Số lượng thẻ tàu vượt quá giới hạn ({ServerSecurityGuard.MaxCardIdsPerClaim})");
                return;
            }
        }
        else if (msg.Type == MessageTypes.KeepTickets)
        {
            var kp = msg.ReadPayload<KeepTicketsPayload>();
            if (kp?.TicketCodes is { Count: > ServerSecurityGuard.MaxTicketCodesPerKeep })
            {
                SendError(s, msg, ErrorCodes.BadPayload, $"Số lượng vé giữ lại vượt quá giới hạn ({ServerSecurityGuard.MaxTicketCodesPerKeep})");
                return;
            }
        }

        var (ok, errCode, errText, stateDelta, gameEnded) = _engine.ApplyAction(s.PlayerId, msg, _members);
        if (!ok) { SendError(s, msg, errCode, errText); return; }

        var ackReply = Message.Create(MessageTypes.Ack, null, msg.ReqId).ToJson();
        var nextSnapshot = _engine.CreateSnapshot();

        if (_sqlPersistence != null && _dbMatchId != null)
        {
            await _sqlPersistence.SaveMatchStepWithMatchIdAsync(
                _dbMatchId, s.DbAccountId, msg.Type, _engine.StateVersion, msg.ReqId, true, ackReply, nextSnapshot);
        }
        else if (_persistence != null)
        {
            await _persistence.SaveMatchStepAsync(Code, _engine.StateVersion, s.PlayerId, msg.ReqId, ackReply, nextSnapshot);
        }

        if (msg.ReqId != null) Remember(s.PlayerId, msg.ReqId, ackReply);
        s.Conn?.Enqueue(ackReply);

        if (stateDelta != null)
            Broadcast(Message.Create(MessageTypes.StateUpdate, stateDelta));

        if (!gameEnded)
            ResetTurnTimerIfNeeded();

        BroadcastPersonalizedSnapshots();

        if (gameEnded)
            await TransitionToEndedAsync(byForfeit: false);
    }

    void OnChat(Session s, Message msg)
    {
        if (Find(s.PlayerId) == null) return;
        // SEC-06: Lọc sạch ký tự điều khiển / xuống dòng / định dạng ẩn và khóa trần 200 ký tự
        var text = ServerSecurityGuard.SanitizeSingleLine(msg.ReadPayload<ChatPayload>()?.Text, Protocol.MaxChatLength);
        if (string.IsNullOrEmpty(text)) return;
        Broadcast(Message.Create(MessageTypes.ChatMessage,
            new ChatMessagePayload(s.PlayerId, s.PlayerName, text, DateTime.UtcNow)));
    }

    void OnSyncRequest(Session s, Message msg)
    {
        if (s.State == ConnState.LeftMatch || Find(s.PlayerId) == null)
        {
            SendError(s, msg, ErrorCodes.NotInRoom, "Bạn đã rời trận hoặc không còn ở trong phòng");
            return;
        }
        if (_engine is MatchGameEngine matchEngine)
            s.Conn?.Enqueue(Message.Create(MessageTypes.GameSnapshot, matchEngine.CreateSnapshotFor(s.PlayerId), msg.ReqId).ToJson());
        else if (_engine != null)
            s.Conn?.Enqueue(Message.Create(MessageTypes.GameSnapshot, _engine.CreateSnapshot(), msg.ReqId).ToJson());
        else
            s.Conn?.Enqueue(Message.Create(MessageTypes.RoomUpdated, BuildUpdate(), msg.ReqId).ToJson());
    }

    void BroadcastPersonalizedSnapshots()
    {
        if (_engine == null) return;
        foreach (var mem in _members)
        {
            if (mem.Session.Conn == null || mem.Session.State == ConnState.LeftMatch) continue;
            var snap = _engine is MatchGameEngine matchEngine
                ? matchEngine.CreateSnapshotFor(mem.Session.PlayerId)
                : _engine.CreateSnapshot();
            mem.Session.Conn.Enqueue(Message.Create(MessageTypes.GameSnapshot, snap).ToJson());
        }
    }

    async Task OnLeaveAsync(Session s, Message msg)
    {
        var m = Find(s.PlayerId);
        if (m == null) { SendError(s, msg, ErrorCodes.NotInRoom, "Bạn không ở trong phòng"); return; }

        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
        {
            SendError(s, msg, ErrorCodes.RoomInGame, "Đã ghép trận xong, không thể rời phòng khi đang xác nhận sẵn sàng.");
            BroadcastReadyCheck();
            return;
        }

        if (Status is RoomStatus.Lobby or RoomStatus.Ended)
        {
            if (_sqlPersistence != null && Status == RoomStatus.Lobby)
            {
                try { await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, s, "Left"); } catch { }
            }
            RemoveMember(m);
            SendAck(s, msg, null);
            await AfterMemberRemovedAsync();
            return;
        }

        SendAck(s, msg, null);
        await TransitionMemberToLeftMatchAsync(m);
    }

    async Task TransitionMemberToLeftMatchAsync(Member m)
    {
        var s = m.Session;
        if (s.State == ConnState.LeftMatch && Find(s.PlayerId) == null) return;

        _timers.Remove(s.PlayerId);
        s.State = ConnState.LeftMatch;
        s.RoomCode = null;
        lock (_members) { _members.Remove(m); }
        if (!_leftMatchSessions.Any(x => x.PlayerId == s.PlayerId))
            _leftMatchSessions.Add(s);

        _manager.Unbind(s);
        _sessions.Remove(s, $"rời trận tại phòng {Code} (LEFT_MATCH)");

        if (_sqlPersistence != null)
        {
            try { await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, s, "Left"); } catch { }
        }

        // Nếu chỉ còn 1 người chơi chưa LeftMatch trong trận thì kết thúc ván và xử thắng cho người còn lại
        var remainingActive = _members.Where(x => x.Session.State != ConnState.LeftMatch).ToList();
        if (remainingActive.Count == 1)
        {
            LogInfo($"Chỉ còn 1 người chơi ({remainingActive[0].Session.PlayerName}) chưa LeftMatch -> kết thúc ván và xử thắng.");
            await TransitionToEndedAsync(byForfeit: true);
            return;
        }

        bool stateChanged = false;
        if (_engine is MatchGameEngine matchEngine)
        {
            var (changed, gameEnded) = matchEngine.MarkPlayerLeft(s.PlayerId);
            if (gameEnded)
            {
                await TransitionToEndedAsync(byForfeit: false);
                return;
            }
            if (changed)
            {
                ResetTurnTimerIfNeeded();
                stateChanged = true;
            }
        }
        else if (_engine != null && !_engine.IsSetupTicketsPhase && _engine.CurrentTurnPlayerId == s.PlayerId)
        {
            _engine.AdvanceTurnSkippingLeftMatch(_members);
            ResetTurnTimerIfNeeded();
            stateChanged = true;
        }

        if (_members.Count == 0)
        {
            await CloseAsync("Abandoned");
            return;
        }

        if (_members.All(x => x.Session.PlayerId != HostId))
        {
            var next = _members.FirstOrDefault(x => x.Session.State == ConnState.Connected) ?? _members[0];
            HostId = next.Session.PlayerId;
        }

        BroadcastConnection(s);
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
        if (stateChanged) BroadcastPersonalizedSnapshots();
    }

    async Task OnConnectionLostAsync(string playerId)
    {
        var m = Find(playerId);
        if (m == null) return;
        var s = m.Session;
        if (s.Conn != null || s.State == ConnState.LeftMatch) return;

        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
        {
            await HandleReadyCheckPlayerExitedAsync(m, penalizeExited: true);
            return;
        }

        if (Status == RoomStatus.Ended)
        {
            RemoveMember(m);
            _sessions.Remove(s, $"ngắt kết nối sau khi ván {Code} kết thúc");
            await AfterMemberRemovedAsync();
            return;
        }

        s.State = ConnState.Disconnected;
        if (Status == RoomStatus.Lobby)
            StartPlayerTimer(playerId, TimerKind.LobbyGrace, Protocol.LobbyGraceSeconds);
        else if (Status == RoomStatus.InGame)
            StartPlayerTimer(playerId, TimerKind.InGameGrace, InGameGraceSeconds);

        BroadcastConnection(s);
        if (Status == RoomStatus.Lobby)
            Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
    }

    void OnConnectionRestored(string playerId)
    {
        var m = Find(playerId);
        if (m == null || m.Session.State == ConnState.LeftMatch) return;

        var s = m.Session;
        _timers.Remove(playerId);
        if (Status == RoomStatus.Recovering)
        {
            s.State = ConnState.AwaitingConfirm;
            s.Conn?.Enqueue(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()).ToJson());
            BroadcastConnection(s);
            return;
        }

        s.State = ConnState.Connected;
        SendCurrentStateTo(s);
    }

    public void SendCurrentStateTo(Session s)
    {
        if (s.State == ConnState.LeftMatch) return;

        var m = Find(s.PlayerId);
        if (m == null || m.Session.State == ConnState.LeftMatch) return;

        _timers.Remove(s.PlayerId);
        s.State = ConnState.Connected;

        if (Status == RoomStatus.Lobby || _engine == null)
            s.Conn?.Enqueue(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()).ToJson());
        else if (_engine is MatchGameEngine matchEngine)
            s.Conn?.Enqueue(Message.Create(MessageTypes.GameSnapshot, matchEngine.CreateSnapshotFor(s.PlayerId)).ToJson());
        else
            s.Conn?.Enqueue(Message.Create(MessageTypes.GameSnapshot, _engine.CreateSnapshot()).ToJson());

        BroadcastConnection(s);
    }

    async Task OnMemberLoggedOutAsync(string playerId)
    {
        var m = Find(playerId);
        if (m == null) return;
        _timers.Remove(playerId);

        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
        {
            await HandleReadyCheckPlayerExitedAsync(m, penalizeExited: true);
            return;
        }

        if (Status is RoomStatus.Lobby or RoomStatus.Ended)
        {
            RemoveMember(m);
            await AfterMemberRemovedAsync();
        }
        else
        {
            await TransitionMemberToLeftMatchAsync(m);
        }
    }

    public void EnterRecoveryMode()
    {
        Status = RoomStatus.Recovering;
        _turnTimerSeq++;
        foreach (var m in _members)
        {
            if (m.Session.State == ConnState.LeftMatch) continue;
            m.Session.State = ConnState.AwaitingConfirm;
            StartPlayerTimer(m.Session.PlayerId, TimerKind.RecoveryConfirm, RecoveryConfirmSeconds);
        }
    }

    async Task OnRecoveryConfirmAsync(RecoveryConfirm rc, Session? s = null, Message? req = null)
    {
        if (Status != RoomStatus.Recovering) return;
        var m = Find(rc.PlayerId);
        if (m == null) return;

        if (!rc.Accept)
        {
            if (s != null && req != null) SendAck(s, req, null);
            await TransitionMemberToLeftMatchAsync(m);
        }
        else
        {
            _timers.Remove(rc.PlayerId);
            m.Session.State = ConnState.Connected;
            if (s != null && req != null) SendAck(s, req, null);
            BroadcastConnection(m.Session);
        }

        if (_members.All(x => x.Session.State != ConnState.AwaitingConfirm))
        {
            Status = RoomStatus.InGame;
            _trackedStateVersion = -1;
            ResetTurnTimerIfNeeded();
            Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
            BroadcastPersonalizedSnapshots();
        }
    }

    async Task TransitionToEndedAsync(bool byForfeit = false)
    {
        if (Status == RoomStatus.Ended) return;
        Status = RoomStatus.Ended;
        _timers.Clear();
        _turnTimerSeq++;

        var activeMembers = _members.ToList();

        // Chỉ tính thưởng/phạt Rank & Uy tín ở chế độ Ghép trận (_isMatchReadyCheck == true)
        // Phòng tạo tay chơi với bạn bè (_isMatchReadyCheck == false) không tính Rank/Uy tín
        if (_sqlPersistence != null && _dbMatchId != null)
        {
            if (byForfeit)
            {
                try
                {
                    bool applyPenaltyOrRank = _isMatchReadyCheck;
                    int rankWin = (applyPenaltyOrRank && _isRankedMatch) ? 50 : 0;
                    int rankLose = (applyPenaltyOrRank && _isRankedMatch) ? -25 : 0;
                    int repWin = applyPenaltyOrRank ? 5 : 0;
                    int repLose = applyPenaltyOrRank ? -10 : 0;

                    int place = 1;
                    foreach (var winner in activeMembers)
                    {
                        if (winner.Session.DbAccountId is Guid accId)
                        {
                            await _sqlPersistence.SaveMatchResultAsync(
                                _dbMatchId.Value,
                                accId,
                                place,
                                finalScore: 10,
                                completedTickets: 0,
                                routeScore: 0,
                                longestRouteBonus: 0,
                                rankPointsChange: place == 1 ? rankWin : 0,
                                reputationChange: repWin);
                        }
                        place++;
                    }

                    foreach (var quitter in _leftMatchSessions)
                    {
                        if (quitter.DbAccountId is Guid accId)
                        {
                            await _sqlPersistence.SaveMatchResultAsync(
                                _dbMatchId.Value,
                                accId,
                                place,
                                finalScore: 0,
                                completedTickets: 0,
                                routeScore: 0,
                                longestRouteBonus: 0,
                                rankPointsChange: rankLose,
                                reputationChange: repLose);
                        }
                        place++;
                    }
                }
                catch (Exception ex)
                {
                    LogError($"Lỗi lưu MatchResults khi đối thủ rời trận: {ex.Message}");
                }
            }
            else if (_engine is MatchGameEngine matchEngineForDb)
            {
                try
                {
                    var rawResults = matchEngineForDb.GetRawFinalResults();
                    if (rawResults != null)
                    {
                        var sessionLookup = activeMembers
                            .Select(m => m.Session)
                            .Concat(_leftMatchSessions)
                            .GroupBy(s => s.PlayerId)
                            .ToDictionary(g => g.Key, g => g.First());

                        bool applyPenaltyOrRank = _isMatchReadyCheck;

                        // Kiểm tra trường hợp hòa đồng hạng nhất (bằng tổng điểm, số vé hoàn thành và thưởng tuyến dài nhất)
                        var topActive = rawResults
                            .Where(x => !sessionLookup.TryGetValue(x.PlayerId, out var s) || s.State != ConnState.LeftMatch)
                            .OrderBy(x => x.Result.Place)
                            .FirstOrDefault();

                        int tiedFirstCount = topActive.Result == null
                            ? 0
                            : rawResults.Count(x =>
                                (!sessionLookup.TryGetValue(x.PlayerId, out var s) || s.State != ConnState.LeftMatch)
                                && x.Result.Total == topActive.Result.Total
                                && x.Result.CompletedTickets == topActive.Result.CompletedTickets
                                && x.Result.LongestRouteLength == topActive.Result.LongestRouteLength);

                        bool isTopDraw = tiedFirstCount >= 2;

                        foreach (var (playerId, r) in rawResults)
                        {
                            if (!sessionLookup.TryGetValue(playerId, out var sess) || sess.DbAccountId is not Guid accId)
                                continue;

                            bool isLeft = sess.State == ConnState.LeftMatch;
                            bool isTiedWinner = !isLeft && isTopDraw && topActive.Result != null
                                && r.Total == topActive.Result.Total
                                && r.CompletedTickets == topActive.Result.CompletedTickets
                                && r.LongestRouteLength == topActive.Result.LongestRouteLength;

                            int rankDelta = 0;
                            int repDelta = 0;

                            if (applyPenaltyOrRank)
                            {
                                repDelta = isLeft ? -10 : 5;
                                if (_isRankedMatch)
                                {
                                    rankDelta = isLeft
                                        ? -25
                                        : isTiedWinner
                                            ? 20
                                            : (r.Place == 1 ? 50 : -25);
                                }
                            }

                            await _sqlPersistence.SaveMatchResultAsync(
                                _dbMatchId.Value,
                                accId,
                                r.Place,
                                finalScore: r.Total,
                                completedTickets: r.CompletedTickets,
                                routeScore: r.RouteScore,
                                longestRouteBonus: r.LongestRouteBonus,
                                rankPointsChange: rankDelta,
                                reputationChange: repDelta);
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogError($"Lỗi lưu MatchResults khi ván kết thúc bình thường: {ex.Message}");
                }
            }

            try
            {
                await _sqlPersistence.CompleteMatchAsync(_dbMatchId, _dbRoomId, Code, "Completed", "Closed");
            }
            catch { }
        }

        object? endedPayload;
        if (byForfeit)
        {
            var forfeitResults = new List<ResultRowDto>();
            int p = 1;
            foreach (var w in activeMembers)
                forfeitResults.Add(new ResultRowDto(p++, w.Session.PlayerId, w.Session.PlayerName, 10));
            foreach (var q in _leftMatchSessions)
                forfeitResults.Add(new ResultRowDto(p++, q.PlayerId, q.PlayerName, 0, Forfeited: true));

            endedPayload = new GameEndedPayload(
                forfeitResults,
                _engine is MatchGameEngine me ? me.CreateSnapshotFor(null) : _engine?.CreateSnapshot());
        }
        else
        {
            endedPayload = _engine is MatchGameEngine matchEngine
                ? new GameEndedPayload(matchEngine.GetFinalResults(), matchEngine.CreateSnapshotFor(null))
                : _engine?.CreateSnapshot();
        }

        Broadcast(Message.Create(MessageTypes.GameEnded, endedPayload));
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));

        // Giải phóng phòng khỏi phiên người chơi ngay sau khi trận kết thúc để có thể tìm trận mới
        foreach (var mem in _members.ToList())
        {
            mem.Session.RoomCode = null;
            _manager.Unbind(mem.Session);
            if (mem.Session.Conn != null && mem.Session.State != ConnState.LeftMatch)
                mem.Session.State = ConnState.Connected;
        }
        lock (_members) { _members.Clear(); }

        var seq = ++_endedTimerSeq;
        var ct = _roomCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(EndedRetentionSeconds), ct);
                Inbox.Writer.TryWrite(new TimerFired(seq, "__ENDED__"));
            }
            catch (OperationCanceledException) { }
        });
    }

    async Task OnTimerFiredAsync(TimerFired t)
    {
        if (t.PlayerId == "__TURN_TIMEOUT__")
        {
            if (Status == RoomStatus.InGame && t.Seq == _turnTimerSeq && _engine != null && !_engine.IsSetupTicketsPhase)
            {
                _engine.AdvanceTurnSkippingLeftMatch(_members);
                BroadcastPersonalizedSnapshots();

                if (_engine is MatchGameEngine me && me.IsGameEnded)
                    await TransitionToEndedAsync(byForfeit: false);
                else
                    ResetTurnTimerIfNeeded();
            }
            return;
        }

        if (t.PlayerId == "__READY_CHECK__")
        {
            if (Status != RoomStatus.Lobby || !_isMatchReadyCheck || _readyCheckResolved || t.Seq != _readyCheckSeq) return;
            _readyCheckRemaining--;
            if (_readyCheckRemaining > 0) BroadcastReadyCheck();
            else await ResolveReadyCheckTimeoutAsync();
            return;
        }

        if (t.PlayerId == "__ENDED__")
        {
            if (Status == RoomStatus.Ended && t.Seq == _endedTimerSeq) await CloseAsync("Closed");
            return;
        }

        if (!_timers.TryGetValue(t.PlayerId, out var active) || active.Seq != t.Seq) return;
        _timers.Remove(t.PlayerId);

        var m = Find(t.PlayerId);
        if (m == null) return;
        var s = m.Session;

        switch (active.Kind)
        {
            case TimerKind.LobbyGrace:
                if (s.State != ConnState.Disconnected) return;
                RemoveMember(m);
                _sessions.Remove(s, $"hết ân hạn {Protocol.LobbyGraceSeconds}s ở phòng {Code}");
                await AfterMemberRemovedAsync();
                break;

            case TimerKind.InGameGrace:
                if (s.State != ConnState.Disconnected) return;
                await TransitionMemberToLeftMatchAsync(m);
                break;

            case TimerKind.RecoveryConfirm:
                if (s.State != ConnState.AwaitingConfirm) return;
                await TransitionMemberToLeftMatchAsync(m);
                if (Status == RoomStatus.Recovering && _members.All(x => x.Session.State != ConnState.AwaitingConfirm))
                {
                    Status = RoomStatus.InGame;
                    _trackedStateVersion = -1;
                    ResetTurnTimerIfNeeded();
                    Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
                }
                break;
        }
    }

    void StartPlayerTimer(string playerId, TimerKind kind, int seconds)
    {
        var seq = ++_seqCounter;
        _timers[playerId] = new ActiveTimer(seq, kind);
        var ct = _roomCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
                Inbox.Writer.TryWrite(new TimerFired(seq, playerId));
            }
            catch (OperationCanceledException) { }
        });
    }

    Member? Find(string playerId) => _members.FirstOrDefault(m => m.Session.PlayerId == playerId);

    void RemoveMember(Member m)
    {
        lock (_members) { _members.Remove(m); }
        _timers.Remove(m.Session.PlayerId);
        _manager.Unbind(m.Session);
        if (m.Session.Conn != null && m.Session.State != ConnState.LeftMatch)
            m.Session.State = ConnState.Connected;
    }

    async Task AfterMemberRemovedAsync()
    {
        if (_members.Count == 0) { await CloseAsync("Closed"); return; }
        if (_members.All(m => m.Session.PlayerId != HostId))
        {
            var next = _members.FirstOrDefault(m => m.Session.State == ConnState.Connected) ?? _members[0];
            HostId = next.Session.PlayerId;
        }
        if (_isMatchReadyCheck && Status == RoomStatus.Lobby)
            BroadcastReadyCheck();
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
    }

    async Task CloseAsync(string matchStatus = "Closed")
    {
        if (Status == RoomStatus.Closed) return;
        Status = RoomStatus.Closed;
        _readyCheckSeq++;
        _turnTimerSeq++;

        if (_sqlPersistence != null && _dbMatchId != null)
        {
            try
            {
                await _sqlPersistence.CompleteMatchAsync(_dbMatchId, _dbRoomId, Code, matchStatus, "Closed");
            }
            catch { }
        }

        foreach (var m in _members.ToList())
        {
            _manager.Unbind(m.Session);
            if (m.Session.Conn == null) _sessions.Remove(m.Session, $"phòng {Code} đã đóng");
        }
        lock (_members) { _members.Clear(); }
        _timers.Clear();
        _manager.Remove(Code);
        CancelRoomTimers();
        Inbox.Writer.TryComplete();
    }

    List<PlayerPublic> BuildPlayersPublic() =>
        _members.Select(m => new PlayerPublic(
            m.Session.PlayerId,
            m.Session.PlayerName,
            ConnStatus(m.Session.State),
            m.Ready,
            m.Session.PlayerId == HostId)).ToList();

    RoomUpdatedPayload BuildUpdate() => new(
        Code,
        Status switch
        {
            RoomStatus.Lobby => WireStatus.Lobby,
            RoomStatus.Ended or RoomStatus.Closed => WireStatus.Ended,
            _ => WireStatus.InGame,
        },
        HostId,
        BuildPlayersPublic());

    static string ConnStatus(ConnState st) => st switch
    {
        ConnState.Connected => WireStatus.Connected,
        ConnState.LeftMatch => WireStatus.LeftMatch,
        _ => WireStatus.Disconnected,
    };

    void Broadcast(Message m)
    {
        var json = m.ToJson();
        foreach (var mem in _members) mem.Session.Conn?.Enqueue(json);
    }

    void BroadcastConnection(Session s) =>
        Broadcast(Message.Create(MessageTypes.PlayerConnection, new PlayerConnectionPayload(s.PlayerId, ConnStatus(s.State))));

    void SendAck(Session s, Message req, object? payload)
    {
        var reply = Message.Create(MessageTypes.Ack, payload, req.ReqId).ToJson();
        if (req.ReqId != null) Remember(s.PlayerId, req.ReqId, reply);
        s.Conn?.Enqueue(reply);
    }

    void SendError(Session s, Message req, string code, string text) =>
        s.Conn?.Enqueue(Message.Create(MessageTypes.Error, new ErrorPayload(code, text), req.ReqId).ToJson());

    void Remember(string playerId, string reqId, string reply)
    {
        _processed[(playerId, reqId)] = reply;
        if (!_processedOrder.TryGetValue(playerId, out var q))
            _processedOrder[playerId] = q = new Queue<string>();
        q.Enqueue(reqId);
        while (q.Count > Protocol.MaxProcessedPerPlayer)
            _processed.Remove((playerId, q.Dequeue()));
    }

    void LogInfo(string text)
    {
        if (_log != null) _log.RoomInfo(Code, text);
        else Console.WriteLine($"[Room {Code}] {text}");
    }

    void LogError(string text)
    {
        if (_log != null) _log.RoomError(Code, text);
        else Console.Error.WriteLine($"[Room {Code}] {text}");
    }
}