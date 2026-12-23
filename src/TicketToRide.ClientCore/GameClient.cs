using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using TicketToRide.Shared;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;

namespace TicketToRide.ClientCore;

public sealed class ServerErrorException : Exception
{
    public ServerErrorException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}

public sealed class GameClient : IDisposable
{
    SynchronizationContext? _ui;
    readonly ConcurrentDictionary<string, TaskCompletionSource<Message>> _pending = new();
    readonly SemaphoreSlim _writeLock = new(1, 1);

    TcpClient? _tcp;
    NetworkStream? _stream;
    CancellationTokenSource? _cts;
    string? _host;
    int _port;
    string? _playerName;
    int _connVersion;

    public GameClient(SynchronizationContext? uiContext = null)
    {
        _ui = uiContext ?? SynchronizationContext.Current;
    }

    public string? PlayerId { get; private set; }
    public string? PlayerName { get; private set; }
    public DateTime? TokenExpiresUtc { get; private set; }
    public string? ResumeToken { get; private set; }

    public RoomUpdatedPayload? CurrentRoom { get; private set; }
    public JsonElement? LatestGameSnapshot { get; private set; }
    public long CurrentStateVersion { get; private set; }

    public event Action<Message>? MessageReceived;
    public event Action<RoomUpdatedPayload>? RoomUpdated;
    public event Action<JsonElement>? GameSnapshotUpdated;
    public event Action<JsonElement?>? GameEnded;
    public event Action<string>? Disconnected;

    void CaptureUiContext()
    {
        if (_ui == null && SynchronizationContext.Current != null)
            _ui = SynchronizationContext.Current;
    }

    static string GetClientMapVersion()
    {
        try { return MapData.Load().MapVersion; }
        catch { return "2.0"; }
    }

    public async Task ConnectAsync(string host, int port, string playerName)
    {
        CaptureUiContext();
        _host = host;
        _port = port;
        _playerName = playerName;
        await OpenAsync();
        ApplyWelcome(await RequestAsync(MessageTypes.Hello, new HelloPayload(playerName, null, GetClientMapVersion())));
    }

    public async Task ConnectAnonymousAsync(string host, int port)
    {
        CaptureUiContext();
        _host = host;
        _port = port;
        await OpenAsync();
    }

    public async Task<WelcomePayload> LoginAsync(string firebaseIdToken)
    {
        CaptureUiContext();
        return ApplyWelcome(await RequestAsync(MessageTypes.AuthLogin, new AuthLoginPayload(firebaseIdToken), 20_000));
    }

    public async Task<WelcomePayload> RegisterAsync(string firebaseIdToken, string username)
    {
        CaptureUiContext();
        return ApplyWelcome(await RequestAsync(MessageTypes.AuthRegister, new AuthRegisterPayload(firebaseIdToken, username), 20_000));
    }

    public async Task<string> ForgotPasswordAsync(string email)
    {
        var r = await RequestAsync(MessageTypes.AuthForgot, new AuthForgotPayload(email), 20_000);
        return r.ReadPayload<AuthAckPayload>()?.Message ?? "Đã gửi email đặt lại mật khẩu.";
    }

    /// <summary>Ném ServerErrorException (NAME_TAKEN) nếu tên đã có người dùng.</summary>
    public Task CheckUsernameAsync(string username) =>
        RequestAsync(MessageTypes.CheckUsername, new CheckUsernamePayload(username), 15_000);

    // ---------------- bạn bè
    public async Task<FriendListPayload> GetFriendsAsync()
    {
        var r = await RequestAsync(MessageTypes.FriendList);
        return r.ReadPayload<FriendListPayload>()
            ?? new FriendListPayload(new List<FriendEntryPayload>(), new List<FriendRequestEntryPayload>(), new List<FriendRequestEntryPayload>());
    }

    public async Task<string> AddFriendAsync(string username)
    {
        var r = await RequestAsync(MessageTypes.FriendAdd, new FriendAddPayload(username));
        return r.ReadPayload<AuthAckPayload>()?.Message ?? "Đã gửi lời mời kết bạn.";
    }

    public Task RespondFriendAsync(string accountId, bool accept) =>
        RequestAsync(MessageTypes.FriendRespond, new FriendRespondPayload(accountId, accept));

    public Task RemoveFriendAsync(string accountId) =>
        RequestAsync(MessageTypes.FriendRemove, new FriendTargetPayload(accountId));

    public async Task<FriendHistoryPayload> GetFriendHistoryAsync(string accountId)
    {
        var r = await RequestAsync(MessageTypes.FriendHistory, new FriendTargetPayload(accountId));
        return r.ReadPayload<FriendHistoryPayload>()
            ?? throw new ServerErrorException("BAD_PAYLOAD", "Server trả dữ liệu lịch sử không hợp lệ.");
    }
    public Task SendFriendChatAsync(string accountId, string text) =>
    RequestAsync(MessageTypes.FriendChat, new FriendChatPayload(accountId, text));
    public Task InviteFriendAsync(string accountId) =>
        RequestAsync(MessageTypes.FriendInvite, new FriendTargetPayload(accountId));

    public async Task ResumeAsync(string host, int port, string resumeToken)
    {
        CaptureUiContext();
        _host = host;
        _port = port;
        ResumeToken = resumeToken;
        await OpenAsync();
        ApplyWelcome(await RequestAsync(MessageTypes.Hello, new HelloPayload(_playerName, resumeToken, GetClientMapVersion())));
    }

    public async Task LogoutAsync()
    {
        try { await RequestAsync(MessageTypes.AuthLogout); }
        catch { }
        finally
        {
            PlayerId = null;
            PlayerName = null;
            ResumeToken = null;
            TokenExpiresUtc = null;
            ResetLocalState();
            Close();
        }
    }

    WelcomePayload ApplyWelcome(Message reply)
    {
        var w = reply.ReadPayload<WelcomePayload>() ?? throw new InvalidDataException("Phản hồi đăng nhập không hợp lệ");
        PlayerId = w.PlayerId;
        ResumeToken = w.ResumeToken;
        PlayerName = w.PlayerName ?? _playerName;
        _playerName = PlayerName;
        TokenExpiresUtc = w.ExpiresInSeconds is int s ? DateTime.UtcNow.AddSeconds(s) : null;
        return w;
    }

    public async Task ReconnectAsync()
    {
        CaptureUiContext();
        if (string.IsNullOrWhiteSpace(_host) || string.IsNullOrWhiteSpace(ResumeToken))
            throw new InvalidOperationException("Chưa từng kết nối thành công hoặc thiếu ResumeToken");
        await OpenAsync();
        ApplyWelcome(await RequestAsync(MessageTypes.Hello, new HelloPayload(_playerName, ResumeToken, GetClientMapVersion())));
    }

    public async Task DisconnectAsync()
    {
        try { await SendAsync(MessageTypes.Bye); } catch { }
        Close();
    }

    public void Dispose() => Close();

    void ResetLocalState()
    {
        CurrentRoom = null;
        LatestGameSnapshot = null;
        CurrentStateVersion = 0;
    }

    async Task OpenAsync()
    {
        CaptureUiContext();
        Close();
        int ver = Interlocked.Increment(ref _connVersion);
        var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(_host!, _port);

        if (ver != Volatile.Read(ref _connVersion))
        {
            try { tcp.Close(); } catch { }
            return;
        }

        var stream = tcp.GetStream();
        var cts = new CancellationTokenSource();

        _tcp = tcp;
        _stream = stream;
        _cts = cts;

        _ = ReceiveLoopAsync(stream, ver, cts.Token);
        _ = HeartbeatLoopAsync(ver, cts.Token);
    }

    void Close()
    {
        Interlocked.Increment(ref _connVersion);
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        try { _tcp?.Close(); } catch { }
        _tcp = null;
        _stream = null;
    }

    public Task SendAsync(string type, object? payload = null)
    {
        CaptureUiContext();
        return WriteAsync(Message.Create(type, payload));
    }

    public async Task<Message> RequestAsync(string type, object? payload = null, int timeoutMs = 10_000)
    {
        CaptureUiContext();
        var reqId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reqId] = tcs;
        try
        {
            await WriteAsync(Message.Create(type, payload, reqId));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (done != tcs.Task) throw new TimeoutException($"Server không phản hồi {type}");

            var reply = await tcs.Task;
            if (reply.Type == MessageTypes.Error)
            {
                var e = reply.ReadPayload<ErrorPayload>();
                throw new ServerErrorException(e?.Code ?? "UNKNOWN", e?.Message ?? "Lỗi không rõ");
            }
            return reply;
        }
        finally
        {
            _pending.TryRemove(reqId, out _);
        }
    }

    async Task WriteAsync(Message m)
    {
        var stream = _stream ?? throw new InvalidOperationException("Chưa kết nối");
        await _writeLock.WaitAsync();
        try { await Framing.WriteAsync(stream, m.ToJson()); }
        finally { _writeLock.Release(); }
    }

    public async Task<ProfileStatsPayload> GetProfileStatsAsync()
    {
        var reply = await RequestAsync(MessageTypes.GetProfile, timeoutMs: 10_000);
        return reply.ReadPayload<ProfileStatsPayload>() ?? throw new InvalidDataException("Dữ liệu hồ sơ không hợp lệ.");
    }

    public async Task<string> CreateRoomAsync()
    {
        ResetLocalState();
        var r = await RequestAsync(MessageTypes.CreateRoom);
        return r.ReadPayload<AckPayload>()?.RoomCode ?? throw new InvalidDataException("ACK không có roomCode");
    }

    public Task JoinRoomAsync(string roomCode)
    {
        ResetLocalState();
        return RequestAsync(MessageTypes.JoinRoom, new JoinRoomPayload(roomCode));
    }

    public Task SetReadyAsync(bool ready) => RequestAsync(MessageTypes.SetReady, new SetReadyPayload(ready));
    public Task StartGameAsync() => RequestAsync(MessageTypes.StartGame);

    public async Task LeaveRoomAsync()
    {
        await RequestAsync(MessageTypes.LeaveRoom);
        ResetLocalState();
    }

    public Task FindMatchAsync(bool isRanked) => RequestAsync(MessageTypes.FindMatch, new FindMatchPayload(isRanked));
    public Task CancelMatchAsync() => RequestAsync(MessageTypes.CancelMatch);
    public Task RequestSyncAsync(long stateVersion) => SendAsync(MessageTypes.SyncRequest, new SyncRequestPayload(stateVersion));
    public Task ConfirmRecoveryAsync() => RequestAsync(MessageTypes.RecoveryConfirm);

    public Task DrawDeckCardAsync() => RequestAsync(MessageTypes.DrawCard, new DrawCardPayload("DECK"));
    public Task DrawFaceUpCardAsync(int index) => RequestAsync(MessageTypes.DrawCard, new DrawCardPayload("FACE_UP", index));
    public Task ClaimRouteAsync(string routeCode, IEnumerable<Guid> cardIds) =>
        RequestAsync(MessageTypes.ClaimRoute, new ClaimRoutePayload(routeCode, cardIds.ToList()));
    public Task DrawTicketsAsync() => RequestAsync(MessageTypes.DrawTickets);
    public Task SendChatAsync(string text) => SendAsync(MessageTypes.Chat, new ChatPayload(text));
    public Task KeepTicketsAsync(IEnumerable<string> ticketCodes) =>
        RequestAsync(MessageTypes.KeepTickets, new KeepTicketsPayload(ticketCodes.ToList()));

    async Task ReceiveLoopAsync(NetworkStream stream, int version, CancellationToken ct)
    {
        string reason = "Server đã đóng kết nối";
        try
        {
            while (!ct.IsCancellationRequested && version == Volatile.Read(ref _connVersion))
            {
                var json = await Framing.ReadAsync(stream, ct);
                if (json == null) break;

                var msg = Message.Parse(json);
                if (msg == null) continue;

                if (msg.ReqId != null && _pending.TryRemove(msg.ReqId, out var tcs))
                {
                    tcs.TrySetResult(msg);
                    continue;
                }

                HandleStateTracking(msg);
                Raise(() => MessageReceived?.Invoke(msg));
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { reason = ex.Message; }

        if (version != Volatile.Read(ref _connVersion) || !ReferenceEquals(stream, _stream)) return;
        foreach (var p in _pending.Values) p.TrySetException(new IOException("Mất kết nối"));
        Raise(() => Disconnected?.Invoke(reason));
    }

    void HandleStateTracking(Message msg)
    {
        switch (msg.Type)
        {
            case MessageTypes.RoomUpdated:
                {
                    var room = msg.ReadPayload<RoomUpdatedPayload>();
                    if (room != null)
                    {
                        CurrentRoom = room;
                        Raise(() => RoomUpdated?.Invoke(room));
                    }
                    break;
                }
            case MessageTypes.GameSnapshot:
                {
                    if (msg.Payload is JsonElement snap && snap.ValueKind == JsonValueKind.Object)
                    {
                        LatestGameSnapshot = snap.Clone();
                        if (snap.TryGetProperty("stateVersion", out var verEl) && verEl.TryGetInt64(out var ver))
                            CurrentStateVersion = ver;
                        Raise(() => GameSnapshotUpdated?.Invoke(LatestGameSnapshot.Value));
                    }
                    break;
                }
            case MessageTypes.StateUpdate:
                {
                    if (msg.Payload is JsonElement delta && delta.ValueKind == JsonValueKind.Object)
                    {
                        if (delta.TryGetProperty("stateVersion", out var verEl) && verEl.TryGetInt64(out var nextVer))
                        {
                            if (CurrentStateVersion > 0 && nextVer > CurrentStateVersion + 1)
                            {
                                _ = SafeRequestSyncAsync(CurrentStateVersion);
                                return;
                            }
                            CurrentStateVersion = nextVer;
                        }
                    }
                    break;
                }
            case MessageTypes.GameEnded:
                {
                    var payloadClone = msg.Payload?.Clone();
                    Raise(() => GameEnded?.Invoke(payloadClone));
                    break;
                }
        }
    }

    async Task SafeRequestSyncAsync(long stateVersion)
    {
        try { await RequestSyncAsync(stateVersion); }
        catch { }
    }

    async Task HeartbeatLoopAsync(int version, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Protocol.HeartbeatSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (version != Volatile.Read(ref _connVersion)) return;
                await RequestAsync(MessageTypes.Ping);
            }
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            if (version == Volatile.Read(ref _connVersion))
                try { _tcp?.Close(); } catch { }
        }
        catch (Exception) { }
    }

    void Raise(Action a)
    {
        if (_ui != null) _ui.Post(_ => a(), null);
        else a();
    }
}