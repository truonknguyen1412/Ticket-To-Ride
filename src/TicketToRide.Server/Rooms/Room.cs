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
public sealed record InitMatchReadyCheck(IReadOnlyList<Session> Players, bool IsRanked) : RoomCommand;

public sealed class Room
{
    const int InGameGraceSeconds = 60;
    const int RecoveryConfirmSeconds = 60;
    const int TurnTimeoutSeconds = Protocol.TurnSeconds;
    const int InboxCapacity = 1024; // SEC-02: giới hạn trần hàng đợi lệnh phòng

    enum TimerKind { LobbyGrace, InGameGrace, RecoveryConfirm }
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
    readonly HashSet<string> _leftMatchPlayerIds = new(); // tách biệt theo từng phòng để không phụ thuộc State toàn cục
    readonly Dictionary<(string PlayerId, string ReqId), string> _processed = new();
    readonly Dictionary<string, Queue<string>> _processedOrder = new();
    readonly Dictionary<string, ActiveTimer> _timers = new();
    readonly CancellationTokenSource _roomCts = new(); // SEC-01 & SEC-07: hủy sạch timer khi đóng/dừng phòng

    int _status = (int)RoomStatus.Lobby;
    int _timersCancelled;
    bool _dbMatchCompleted;
    Guid? _dbRoomId;
    Guid? _dbMatchId;
    int _seqCounter;
    int _readyCheckRemaining;
    int _readyCheckSeq;
    bool _readyCheckStarted;
    volatile bool _readyCheckResolved;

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
    public RoomStatus Status
    {
        get => (RoomStatus)Volatile.Read(ref _status);
        private set => Volatile.Write(ref _status, (int)value);
    }
    public int CurrentStateVersion => _engine?.StateVersion ?? 0;
    public IReadOnlyList<Member> Members => GetMembersSnapshot();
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
        Interlocked.Increment(ref _readyCheckSeq);
        Interlocked.Increment(ref _turnTimerSeq);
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
            case InitMatchReadyCheck init: await OnInitMatchReadyCheckAsync(init); break;
            case ClientMessage c: await OnClientMessageAsync(c); break;
            case ConnectionLost l: await OnConnectionLostAsync(l.PlayerId); break;
            case ConnectionRestored r: OnConnectionRestored(r.PlayerId); break;
            case MemberLoggedOut o: await OnMemberLoggedOutAsync(o.PlayerId); break;
            case TimerFired t: await OnTimerFiredAsync(t); break;
            case RecoveryConfirm rc: await OnRecoveryConfirmAsync(rc); break;
            case ExternalMemberRemoval rem: await OnExternalMemberRemovalAsync(rem); break;
        }
    }

    async Task OnInitMatchReadyCheckAsync(InitMatchReadyCheck init)
    {
        if (Status != RoomStatus.Lobby || !_isMatchReadyCheck) return;

        var accepted = new List<Member>();
        var seenIds = new HashSet<string>();
        var seenAccountKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Xác thực lại host (đã nằm sẵn trong _members từ constructor)
        var hostMember = Find(HostId);
        if (hostMember != null)
        {
            if (hostMember.Session.Conn != null && hostMember.Session.State == ConnState.Connected)
            {
                hostMember.Ready = false;
                accepted.Add(hostMember);
                seenIds.Add(hostMember.Session.PlayerId);
                seenAccountKeys.Add(MatchmakingService.BuildAccountKey(hostMember.Session));
                seenNames.Add(hostMember.Session.PlayerName);
            }
            else
            {
                RemoveMember(hostMember);
                if (hostMember.Session.Conn == null)
                    _sessions.Remove(hostMember.Session, $"mất kết nối trước khi bắt đầu ReadyCheck phòng {Code}");
            }
        }

        foreach (var s in init.Players)
        {
            if (!seenIds.Add(s.PlayerId)) continue;
            if (s.Conn == null || s.State != ConnState.Connected) continue;

            var accKey = MatchmakingService.BuildAccountKey(s);
            if (!seenAccountKeys.Add(accKey)) continue;
            if (!seenNames.Add(s.PlayerName)) continue;

            var existingRoom = _manager.FindByPlayer(s.PlayerId);
            if (existingRoom != null && !ReferenceEquals(existingRoom, this)) continue;
            if (!_manager.TryBind(s, Code)) continue;

            var mem = new Member(s) { Ready = false };
            lock (_members) { _members.Add(mem); }
            accepted.Add(mem);
        }

        if (accepted.Count < Protocol.MinPlayers)
        {
            RequeueSurvivorsToMatchmaking(accepted);
            await CloseAsync("Cancelled");
            return;
        }

        HostId = accepted[0].Session.PlayerId;

        if (_sqlPersistence != null)
        {
            try
            {
                _dbRoomId = await _sqlPersistence.EnsureRoomCreatedAsync(Code, accepted[0].Session, (byte)Protocol.MaxPlayers);
                foreach (var mem in accepted.Skip(1))
                    await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, mem.Session, "Joined");
            }
            catch (Exception ex) { LogError($"Lỗi lưu InitMatchReadyCheck: {ex.Message}"); }
        }

        var matchFoundJson = Message.Create(
            MessageTypes.MatchFound,
            new MatchFoundPayload(Code, init.IsRanked, BuildPlayersPublic())).ToJson();

        foreach (var mem in accepted)
            mem.Session.Conn?.Enqueue(matchFoundJson);

        EnsureReadyCheckStarted();
        BroadcastReadyCheck();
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
        if (_isMatchReadyCheck)
        {
            SendError(s, msg, ErrorCodes.InvalidState, "Không thể tự tham gia phòng ghép trận");
            return;
        }
        if (s.Conn == null)
        {
            SendError(s, msg, ErrorCodes.InvalidState, "Kết nối chưa sẵn sàng");
            return;
        }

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

        s.State = ConnState.Connected;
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
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
    }

    void EnsureReadyCheckStarted()
    {
        if (_readyCheckStarted || Volatile.Read(ref _timersCancelled) == 1 || Status == RoomStatus.Closed)
            return;

        _readyCheckStarted = true;
        _readyCheckRemaining = Protocol.ReadyCheckSeconds;
        var seq = Interlocked.Increment(ref _readyCheckSeq);
        var ct = _roomCts.Token;

        // SEC-01 & SEC-07: Dùng PeriodicTimer + CancellationToken và điều kiện thoát tường minh
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (Status != RoomStatus.Lobby || _readyCheckResolved || seq != Volatile.Read(ref _readyCheckSeq))
                        break;
                    if (!Inbox.Writer.TryWrite(new TimerFired(seq, "__READY_CHECK__")))
                        break;
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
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
        if (_isMatchReadyCheck && _readyCheckResolved)
        { SendError(s, msg, ErrorCodes.InvalidState, "Xác nhận sẵn sàng đã kết thúc"); return; }

        var p = msg.ReadPayload<SetReadyPayload>();
        if (p == null) { SendError(s, msg, ErrorCodes.BadPayload, "Thiếu trường ready"); return; }
        m.Ready = p.Ready;

        if (_isMatchReadyCheck)
        {
            if (_members.Count >= Protocol.MinPlayers &&
                _members.All(x => x.Ready && x.Session.State == ConnState.Connected))
            {
                Interlocked.Increment(ref _readyCheckSeq);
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
        if (_isMatchReadyCheck)
        { SendError(s, msg, ErrorCodes.InvalidState, "Phòng ghép trận sẽ tự bắt đầu khi tất cả người chơi xác nhận"); return; }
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
        _leftMatchPlayerIds.Clear();
        _trackedTurnPlayerId = "";
        _trackedStateVersion = -1;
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
        if (Volatile.Read(ref _timersCancelled) == 1)
            return;

        string curPlayer = _engine.CurrentTurnPlayerId;
        int curVer = _engine.StateVersion;
        // Chỉ reset 60s khi đổi người đến lượt hoặc được ép reset (_trackedStateVersion == -1)
        // Tránh lỗ hổng rút 1 lá bài ở giây 59 để câu thêm 60s và giữ đồng bộ với đồng hồ client
        if (curPlayer == _trackedTurnPlayerId && _trackedStateVersion != -1)
            return;

        _trackedTurnPlayerId = curPlayer;
        _trackedStateVersion = curVer;

        var seq = Interlocked.Increment(ref _turnTimerSeq);
        var ct = _roomCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(TurnTimeoutSeconds), ct);
                Inbox.Writer.TryWrite(new TimerFired(seq, "__TURN_TIMEOUT__"));
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
    }

    void PenalizeMemberForReadyCheck(Member member, string reason)
    {
        // Chỉ phạt khi đang ghép trận (Rank / Casual), không phạt phòng tạo tay
        if (!_isMatchReadyCheck) return;

        _matchmaking?.BanPlayer(member.Session, Protocol.MatchPenaltySeconds);
        member.Session.Conn?.Enqueue(Message.Create(
            MessageTypes.MatchPenalty,
            new MatchPenaltyPayload(Protocol.MatchPenaltySeconds, reason)).ToJson());
    }

    void RequeueSurvivorsToMatchmaking(IEnumerable<Member> survivors)
    {
        foreach (var good in survivors)
        {
            if (_leftMatchPlayerIds.Contains(good.Session.PlayerId)) continue;
            RemoveMember(good);
            if (good.Session.Conn != null && good.Session.State == ConnState.Connected)
            {
                _matchmaking?.RequeueAfterReadyCheck(good.Session, _isRankedMatch);
            }
            else if (good.Session.Conn == null)
            {
                _sessions.Remove(good.Session, $"mất kết nối khi quay lại hàng chờ ghép trận từ phòng {Code}");
            }
        }
    }

    async Task HandleReadyCheckPlayerExitedAsync(Member exitedMember, bool penalizeExited, string? reason = null)
    {
        if (Status != RoomStatus.Lobby || !_isMatchReadyCheck || _readyCheckResolved) return;
        _readyCheckResolved = true;
        Interlocked.Increment(ref _readyCheckSeq);

        if (penalizeExited)
        {
            PenalizeMemberForReadyCheck(
                exitedMember,
                reason ?? $"Bạn thoát/mất kết nối khi đang xác nhận sẵn sàng nên bị cấm ghép trận Rank/Thường trong {Protocol.MatchPenaltySeconds} giây.");
        }

        RemoveMember(exitedMember);
        if (exitedMember.Session.Conn == null)
            _sessions.Remove(exitedMember.Session, $"ngắt kết nối khi xác nhận sẵn sàng ở phòng {Code}");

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
        var readyMembers = _members.Where(x => x.Ready && !_leftMatchPlayerIds.Contains(x.Session.PlayerId)).ToList();
        var notReadyMembers = _members.Where(x => !x.Ready && !_leftMatchPlayerIds.Contains(x.Session.PlayerId)).ToList();

        foreach (var bad in notReadyMembers)
        {
            PenalizeMemberForReadyCheck(
                bad,
                $"Bạn chưa sẵn sàng nên bị cấm ghép trận Rank/Thường trong {Protocol.MatchPenaltySeconds} giây.");
            RemoveMember(bad);
            if (bad.Session.Conn == null)
                _sessions.Remove(bad.Session, $"hết giờ xác nhận sẵn sàng (mất kết nối) ở phòng {Code}");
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

        // Bọc try/catch để lỗi DB tạm thời không làm mất ACK/snapshot gây lệch trạng thái bàn cờ
        if (_sqlPersistence != null && _dbMatchId != null)
        {
            try
            {
                await _sqlPersistence.SaveMatchStepWithMatchIdAsync(
                    _dbMatchId, s.DbAccountId, msg.Type, _engine.StateVersion, msg.ReqId, true, ackReply, nextSnapshot);
            }
            catch (Exception ex)
            {
                LogError($"Lỗi lưu bước đi {msg.Type} (v{_engine.StateVersion}): {ex.Message}");
            }
        }
        else if (_persistence != null)
        {
            try
            {
                await _persistence.SaveMatchStepAsync(Code, _engine.StateVersion, s.PlayerId, msg.ReqId, ackReply, nextSnapshot);
            }
            catch (Exception ex)
            {
                LogError($"Lỗi lưu bước đi {msg.Type} (v{_engine.StateVersion}): {ex.Message}");
            }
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
        if (_leftMatchPlayerIds.Contains(s.PlayerId) || s.State == ConnState.LeftMatch || Find(s.PlayerId) == null)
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
            if (mem.Session.Conn == null || _leftMatchPlayerIds.Contains(mem.Session.PlayerId) || mem.Session.State == ConnState.LeftMatch)
                continue;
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

    async Task TransitionMemberToLeftMatchAsync(Member m, bool forceRemoveSession = false)
    {
        var s = m.Session;
        if (_leftMatchPlayerIds.Contains(s.PlayerId) && Find(s.PlayerId) == null) return;

        _timers.Remove(s.PlayerId);
        _leftMatchPlayerIds.Add(s.PlayerId);
        lock (_members) { _members.Remove(m); }
        if (!_leftMatchSessions.Any(x => x.PlayerId == s.PlayerId))
            _leftMatchSessions.Add(s);

        _manager.UnbindFromRoom(s, Code);

        // Chỉ thu hồi phiên khỏi _sessions khi đăng xuất hoặc đã mất kết nối TCP;
        // nếu socket vẫn còn mở thì giữ trong _sessions để Client 2 đăng nhập vẫn kick được Client 1.
        if (forceRemoveSession || s.Conn == null)
        {
            s.State = ConnState.LeftMatch;
            _sessions.Remove(s, $"rời trận tại phòng {Code} (LEFT_MATCH)");
        }
        else
        {
            s.State = ConnState.Connected;
        }

        if (_sqlPersistence != null)
        {
            try { await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, s, "Left"); } catch { }
        }

        // Nếu chỉ còn 1 người chơi chưa LeftMatch trong trận thì kết thúc ván và xử thắng cho người còn lại
        var remainingActive = _members.Where(x => !_leftMatchPlayerIds.Contains(x.Session.PlayerId)).ToList();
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
                _trackedStateVersion = -1;
                ResetTurnTimerIfNeeded();
                stateChanged = true;
            }
        }
        else if (_engine != null && !_engine.IsSetupTicketsPhase && _engine.CurrentTurnPlayerId == s.PlayerId)
        {
            _engine.AdvanceTurnSkippingLeftMatch(_members);
            _trackedStateVersion = -1;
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

        Broadcast(Message.Create(MessageTypes.PlayerConnection, new PlayerConnectionPayload(s.PlayerId, WireStatus.LeftMatch)));
        if (TryResumeFromRecovery())
            return;

        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
        if (stateChanged) BroadcastPersonalizedSnapshots();
    }

    async Task OnConnectionLostAsync(string playerId)
    {
        var m = Find(playerId);
        if (m == null) return;
        var s = m.Session;
        if (s.Conn != null || _leftMatchPlayerIds.Contains(s.PlayerId) || s.State == ConnState.LeftMatch) return;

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

        if (Status == RoomStatus.Recovering)
        {
            // Giữ nguyên AwaitingConfirm để timer RecoveryConfirm còn hiệu lực và không thoát sớm khỏi Recovering
            BroadcastConnection(s);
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
        if (m == null || _leftMatchPlayerIds.Contains(m.Session.PlayerId) || m.Session.State == ConnState.LeftMatch) return;

        var s = m.Session;
        if (Status == RoomStatus.Recovering)
        {
            s.State = ConnState.AwaitingConfirm;
            s.Conn?.Enqueue(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()).ToJson());
            BroadcastConnection(s);
            return;
        }

        _timers.Remove(playerId);
        s.State = ConnState.Connected;
        SendCurrentStateTo(s);
    }

    public void SendCurrentStateTo(Session s)
    {
        if (_leftMatchPlayerIds.Contains(s.PlayerId) || s.State == ConnState.LeftMatch) return;

        var m = Find(s.PlayerId);
        if (m == null || _leftMatchPlayerIds.Contains(m.Session.PlayerId) || m.Session.State == ConnState.LeftMatch) return;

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
            if (_sqlPersistence != null && Status == RoomStatus.Lobby)
            {
                try { await _sqlPersistence.SyncRoomPlayerAsync(_dbRoomId, Code, m.Session, "Left"); } catch { }
            }
            RemoveMember(m);
            await AfterMemberRemovedAsync();
        }
        else
        {
            await TransitionMemberToLeftMatchAsync(m, forceRemoveSession: true);
        }
    }

    public void EnterRecoveryMode()
    {
        Status = RoomStatus.Recovering;
        Interlocked.Increment(ref _turnTimerSeq);
        _trackedStateVersion = -1;
        foreach (var m in _members)
        {
            if (_leftMatchPlayerIds.Contains(m.Session.PlayerId) || m.Session.State == ConnState.LeftMatch) continue;
            m.Session.State = ConnState.AwaitingConfirm;
            StartPlayerTimer(m.Session.PlayerId, TimerKind.RecoveryConfirm, RecoveryConfirmSeconds);
        }
    }

    bool TryResumeFromRecovery()
    {
        if (Status != RoomStatus.Recovering || _members.Count == 0 ||
            _members.Any(x => x.Session.State == ConnState.AwaitingConfirm))
        {
            return false;
        }

        Status = RoomStatus.InGame;
        _trackedStateVersion = -1;
        ResetTurnTimerIfNeeded();
        Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
        BroadcastPersonalizedSnapshots();
        return true;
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

        TryResumeFromRecovery();
    }

    async Task TransitionToEndedAsync(bool byForfeit = false)
    {
        if (Status == RoomStatus.Ended) return;
        Status = RoomStatus.Ended;
        _timers.Clear();
        Interlocked.Increment(ref _turnTimerSeq);

        var activeMembers = _members.Where(m => !_leftMatchPlayerIds.Contains(m.Session.PlayerId)).ToList();

        // Chỉ tính thưởng/phạt Rank & Uy tín ở chế độ Ghép trận (_isMatchReadyCheck == true)
        // Phòng tạo tay chơi với bạn bè (_isMatchReadyCheck == false) không tính Rank/Uy tín
        if (_sqlPersistence != null && _dbMatchId != null)
        {
            bool applyPenaltyOrRank = _isMatchReadyCheck;

            if (byForfeit)
            {
                int rankWin = (applyPenaltyOrRank && _isRankedMatch) ? 50 : 0;
                int rankLose = (applyPenaltyOrRank && _isRankedMatch) ? -25 : 0;
                int repWin = applyPenaltyOrRank ? 5 : 0;
                int repLose = applyPenaltyOrRank ? -10 : 0;

                int place = 1;
                foreach (var winner in activeMembers)
                {
                    int delta = place == 1 ? rankWin : 0;
                    if (winner.Session.DbAccountId is Guid accId)
                    {
                        try
                        {
                            await _sqlPersistence.SaveMatchResultAsync(
                                _dbMatchId.Value,
                                accId,
                                place,
                                finalScore: 10,
                                completedTickets: 0,
                                routeScore: 0,
                                longestRouteBonus: 0,
                                rankPointsChange: delta,
                                reputationChange: repWin);
                            if (delta != 0)
                                winner.Session.RankPoints = Math.Max(0, winner.Session.RankPoints + delta);
                        }
                        catch (Exception ex)
                        {
                            LogError($"Lỗi lưu MatchResult thắng forfeit ({winner.Session.PlayerName}): {ex.Message}");
                        }
                    }
                    place++;
                }

                // Người rời sau cùng xếp trên người rời đầu tiên
                foreach (var quitter in _leftMatchSessions.AsEnumerable().Reverse())
                {
                    if (quitter.DbAccountId is Guid accId)
                    {
                        try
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
                            if (rankLose != 0)
                                quitter.RankPoints = Math.Max(0, quitter.RankPoints + rankLose);
                        }
                        catch (Exception ex)
                        {
                            LogError($"Lỗi lưu MatchResult thoát trận ({quitter.PlayerName}): {ex.Message}");
                        }
                    }
                    place++;
                }
            }
            else if (_engine is MatchGameEngine matchEngineForDb)
            {
                var rawResults = matchEngineForDb.GetRawFinalResults();
                if (rawResults != null)
                {
                    var sessionLookup = activeMembers
                        .Select(m => m.Session)
                        .Concat(_leftMatchSessions)
                        .GroupBy(s => s.PlayerId)
                        .ToDictionary(g => g.Key, g => g.First());

                    var activeOrdered = rawResults
                        .Where(x => !_leftMatchPlayerIds.Contains(x.PlayerId))
                        .OrderBy(x => x.Result.Place)
                        .ToList();

                    var topActive = activeOrdered.FirstOrDefault();
                    int tiedFirstCount = topActive.Result == null
                        ? 0
                        : activeOrdered.Count(x =>
                            x.Result.Total == topActive.Result.Total
                            && x.Result.CompletedTickets == topActive.Result.CompletedTickets
                            && x.Result.LongestRouteLength == topActive.Result.LongestRouteLength);

                    bool isTopDraw = tiedFirstCount >= 2;

                    // Người ở lại luôn xếp hạng DB cao hơn người đã rời trận
                    var orderedForDb = activeOrdered
                        .Concat(rawResults.Where(x => _leftMatchPlayerIds.Contains(x.PlayerId)).OrderBy(x => x.Result.Place))
                        .ToList();

                    int dbPlace = 1;
                    foreach (var (playerId, r) in orderedForDb)
                    {
                        int currentPlace = dbPlace++;
                        if (!sessionLookup.TryGetValue(playerId, out var sess) || sess.DbAccountId is not Guid accId)
                            continue;

                        bool isLeft = _leftMatchPlayerIds.Contains(playerId);
                        bool matchesTopActive = !isLeft && topActive.Result != null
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
                                    : matchesTopActive
                                        ? (isTopDraw ? 20 : 50)
                                        : -25;
                            }
                        }

                        try
                        {
                            await _sqlPersistence.SaveMatchResultAsync(
                                _dbMatchId.Value,
                                accId,
                                currentPlace,
                                finalScore: r.Total,
                                completedTickets: r.CompletedTickets,
                                routeScore: r.RouteScore,
                                longestRouteBonus: r.LongestRouteBonus,
                                rankPointsChange: rankDelta,
                                reputationChange: repDelta);
                            if (rankDelta != 0)
                                sess.RankPoints = Math.Max(0, sess.RankPoints + rankDelta);
                        }
                        catch (Exception ex)
                        {
                            LogError($"Lỗi lưu MatchResult ({sess.PlayerName}): {ex.Message}");
                        }
                    }
                }
            }

            try
            {
                await _sqlPersistence.CompleteMatchAsync(_dbMatchId, _dbRoomId, Code, "Completed", "Closed");
                _dbMatchCompleted = true;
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
            foreach (var q in _leftMatchSessions.AsEnumerable().Reverse())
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
            _manager.UnbindFromRoom(mem.Session, Code);
            if (mem.Session.Conn != null && mem.Session.State != ConnState.LeftMatch)
                mem.Session.State = ConnState.Connected;
        }
        lock (_members) { _members.Clear(); }

        // Đóng sạch phòng ngay lập tức thay vì treo phòng rỗng 600s
        await CloseAsync("Completed");
    }

    async Task OnTimerFiredAsync(TimerFired t)
    {
        if (t.PlayerId == "__TURN_TIMEOUT__")
        {
            if (Status == RoomStatus.InGame && t.Seq == Volatile.Read(ref _turnTimerSeq) &&
                _engine != null && !_engine.IsSetupTicketsPhase)
            {
                _engine.AdvanceTurnSkippingLeftMatch(_members);
                BroadcastPersonalizedSnapshots();

                if (_engine is MatchGameEngine me && me.IsGameEnded)
                {
                    await TransitionToEndedAsync(byForfeit: false);
                }
                else
                {
                    _trackedStateVersion = -1;
                    ResetTurnTimerIfNeeded();
                }
            }
            return;
        }

        if (t.PlayerId == "__READY_CHECK__")
        {
            if (Status != RoomStatus.Lobby || !_isMatchReadyCheck || _readyCheckResolved ||
                t.Seq != Volatile.Read(ref _readyCheckSeq))
                return;

            _readyCheckRemaining--;
            if (_readyCheckRemaining > 0) BroadcastReadyCheck();
            else await ResolveReadyCheckTimeoutAsync();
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
                TryResumeFromRecovery();
                break;
        }
    }

    void StartPlayerTimer(string playerId, TimerKind kind, int seconds)
    {
        if (Volatile.Read(ref _timersCancelled) == 1 || Status == RoomStatus.Closed)
            return;

        var seq = Interlocked.Increment(ref _seqCounter);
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
            catch (ObjectDisposedException) { }
        });
    }

    Member? Find(string playerId)
    {
        lock (_members) { return _members.FirstOrDefault(m => m.Session.PlayerId == playerId); }
    }

    void RemoveMember(Member m)
    {
        lock (_members) { _members.Remove(m); }
        _timers.Remove(m.Session.PlayerId);
        _manager.UnbindFromRoom(m.Session, Code);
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
        else
            Broadcast(Message.Create(MessageTypes.RoomUpdated, BuildUpdate()));
    }

    async Task CloseAsync(string matchStatus = "Closed")
    {
        if (Status == RoomStatus.Closed) return;
        Status = RoomStatus.Closed;
        Interlocked.Increment(ref _readyCheckSeq);
        Interlocked.Increment(ref _turnTimerSeq);

        if (!_dbMatchCompleted && _sqlPersistence != null && _dbMatchId != null)
        {
            try
            {
                await _sqlPersistence.CompleteMatchAsync(_dbMatchId, _dbRoomId, Code, matchStatus, "Closed");
                _dbMatchCompleted = true;
            }
            catch { }
        }

        foreach (var m in _members.ToList())
        {
            _manager.UnbindFromRoom(m.Session, Code);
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