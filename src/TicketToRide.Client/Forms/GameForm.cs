using System.Drawing.Drawing2D;
using System.Text.Json;
using TicketToRide.ClientCore;
using TicketToRide.Shared.GameLogic;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;

namespace TicketToRide.Client.Forms;

public sealed partial class GameForm : Form
{
    readonly GameClient? _client;
    readonly bool _isOffline;
    readonly MapData _map;

    GameState? _offlineState;
    Guid _offlineHumanId;
    readonly Random _rng = new();
    JsonElement? _onlineSnapshot;

    string? _selectedRouteCode;
    readonly HashSet<Guid> _selectedCardIds = new();
    bool _ticketDialogShowing;
    bool _endedDialogShowing;
    bool _botLoopRunning;

    // Đếm ngược thời gian lượt đi
    readonly System.Windows.Forms.Timer _turnCountdownTimer = new() { Interval = 1000 };
    int _turnSecondsLeft = Protocol.TurnSeconds;
    string _lastTurnKey = "";

    readonly Panel _mapCanvas;
    readonly FlowLayoutPanel _faceUpPanel;
    readonly FlowLayoutPanel _handPanel;
    readonly ListBox _playersList;
    readonly ListBox _ticketsList;
    readonly Label _lblStatus;
    readonly Label _lblTurnInfo;
    readonly Label _lblTurnTimer;
    readonly Button _btnDrawDeck;
    readonly Button _btnDrawTickets;
    readonly Button _btnClaimRoute;
    readonly Button _btnLeave;

    static readonly Dictionary<string, Color> Palette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RED"] = Color.FromArgb(204, 51, 51),
        ["BLUE"] = Color.FromArgb(46, 108, 178),
        ["GREEN"] = Color.FromArgb(46, 148, 84),
        ["YELLOW"] = Color.FromArgb(228, 184, 44),
        ["BLACK"] = Color.FromArgb(44, 44, 48),
        ["WHITE"] = Color.FromArgb(242, 240, 232),
        ["ORANGE"] = Color.FromArgb(230, 122, 36),
        ["PINK"] = Color.FromArgb(218, 112, 168),
        ["LOCOMOTIVE"] = Color.FromArgb(142, 68, 173),
        ["GRAY"] = Color.FromArgb(148, 152, 158)
    };

    public GameForm(GameClient client) : this(client, isOffline: false) { }
    public GameForm() : this(null, isOffline: true) { }

    GameForm(GameClient? client, bool isOffline)
    {
        _client = client;
        _isOffline = isOffline;
        _map = MapData.Load();

        Text = isOffline
            ? "Ticket to Ride: Vietnam — Luyện tập Offline (Đấu Bot)"
            : $"Ticket to Ride: Vietnam — Trận đấu Online ({client?.PlayerName})";
        Size = new Size(1340, 840);
        MinimumSize = new Size(1160, 740);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(244, 237, 224);

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 48,
            BackColor = Color.FromArgb(52, 38, 28),
            Padding = new Padding(12, 6, 12, 6)
        };
        _lblTurnInfo = new Label
        {
            Dock = DockStyle.Left,
            Width = 650,
            ForeColor = Color.FromArgb(248, 226, 168),
            Font = new Font("Segoe UI", 11f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Đang khởi tạo bàn cờ..."
        };

        _lblTurnTimer = new Label
        {
            Dock = DockStyle.Left,
            Width = 175,
            BackColor = Color.FromArgb(34, 58, 84),
            ForeColor = Color.White,
            Font = new Font("Consolas", 12f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            BorderStyle = BorderStyle.FixedSingle,
            Text = $"⏱ {Protocol.TurnSeconds}s"
        };

        _btnLeave = new Button
        {
            Dock = DockStyle.Right,
            Width = 130,
            Text = "Rời trận đấu",
            BackColor = Color.FromArgb(172, 48, 38),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnLeave.Click += async (_, _) => await LeaveMatchAsync();

        topBar.Controls.Add(_lblTurnTimer);
        topBar.Controls.Add(_lblTurnInfo);
        topBar.Controls.Add(_btnLeave);

        var rightPanel = new Panel
        {
            Dock = DockStyle.Right,
            Width = 380,
            BackColor = Color.FromArgb(236, 226, 208),
            Padding = new Padding(10)
        };

        var lblPlayers = new Label
        {
            Text = "NGƯỜI CHƠI & ĐIỂM TUYẾN",
            Dock = DockStyle.Top,
            Height = 22,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        _playersList = new ListBox
        {
            Dock = DockStyle.Top,
            Height = 105,
            Font = new Font("Segoe UI", 9.5f)
        };

        var lblTickets = new Label
        {
            Text = "VÉ NHIỆM VỤ CỦA BẠN",
            Dock = DockStyle.Top,
            Height = 24,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        _ticketsList = new ListBox
        {
            Dock = DockStyle.Top,
            Height = 115,
            Font = new Font("Segoe UI", 9.5f)
        };

        var lblFaceUp = new Label
        {
            Text = "5 THẺ BÀI MỞ (Bấm để rút)",
            Dock = DockStyle.Top,
            Height = 24,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        _faceUpPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 118,
            AutoScroll = true,
            BackColor = Color.FromArgb(226, 214, 194)
        };

        var actionPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 86,
            Padding = new Padding(0, 6, 0, 0)
        };
        _btnDrawDeck = new Button
        {
            Width = 172,
            Height = 36,
            Text = "Rút bài úp (Chồng rút)",
            BackColor = Color.FromArgb(46, 98, 148),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _btnDrawTickets = new Button
        {
            Width = 172,
            Height = 36,
            Text = "Rút thêm Vé nhiệm vụ",
            BackColor = Color.FromArgb(128, 86, 42),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _btnClaimRoute = new Button
        {
            Width = 350,
            Height = 38,
            Text = "Chiếm tuyến đã chọn trên bản đồ",
            BackColor = Color.FromArgb(42, 132, 74),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };

        _btnDrawDeck.Click += async (_, _) => await DrawFromDeckAsync();
        _btnDrawTickets.Click += async (_, _) => await DrawTicketsAsync();
        _btnClaimRoute.Click += async (_, _) => await ClaimSelectedRouteAsync();

        actionPanel.Controls.Add(_btnDrawDeck);
        actionPanel.Controls.Add(_btnDrawTickets);
        actionPanel.Controls.Add(_btnClaimRoute);

        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 9f, FontStyle.Italic),
            ForeColor = Color.FromArgb(72, 58, 46),
            Text = "Mẹo: Bấm vào một tuyến đường trên bản đồ và chọn đủ số thẻ bài bên dưới để chiếm tuyến."
        };

        rightPanel.Controls.Add(_lblStatus);
        rightPanel.Controls.Add(actionPanel);
        rightPanel.Controls.Add(_faceUpPanel);
        rightPanel.Controls.Add(lblFaceUp);
        rightPanel.Controls.Add(_ticketsList);
        rightPanel.Controls.Add(lblTickets);
        rightPanel.Controls.Add(_playersList);
        rightPanel.Controls.Add(lblPlayers);

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 128,
            BackColor = Color.FromArgb(228, 216, 196),
            Padding = new Padding(10, 6, 10, 6)
        };
        var lblHand = new Label
        {
            Text = "BÀI TRÊN TAY CỦA BẠN (Bấm chọn/bỏ chọn thẻ để chiếm tuyến)",
            Dock = DockStyle.Top,
            Height = 22,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        _handPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true
        };
        bottomPanel.Controls.Add(_handPanel);
        bottomPanel.Controls.Add(lblHand);

        _mapCanvas = new DoubleBufferedPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(234, 228, 212)
        };
        _mapCanvas.Paint += OnPaintMap;
        _mapCanvas.MouseClick += OnMapMouseClick;

        Controls.Add(_mapCanvas);
        Controls.Add(bottomPanel);
        Controls.Add(rightPanel);
        Controls.Add(topBar);

        _turnCountdownTimer.Tick += OnTurnCountdownTick;

        if (_isOffline)
        {
            Shown += (_, _) => InitOfflineMatch();
        }
        else if (_client != null)
        {
            _client.GameSnapshotUpdated += OnOnlineSnapshotReceived;
            _client.GameEnded += OnOnlineGameEnded;
            _client.Disconnected += OnOnlineDisconnected;

            if (_client.LatestGameSnapshot.HasValue)
                OnOnlineSnapshotReceived(_client.LatestGameSnapshot.Value);
            else
                _ = _client.RequestSyncAsync(0);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _turnCountdownTimer.Stop();
        _turnCountdownTimer.Dispose();
        if (_client != null)
        {
            _client.GameSnapshotUpdated -= OnOnlineSnapshotReceived;
            _client.GameEnded -= OnOnlineGameEnded;
            _client.Disconnected -= OnOnlineDisconnected;
        }
        base.OnFormClosed(e);
    }

    // =========================================================================
    // ĐỒNG HỒ ĐẾM NGƯỢC LƯỢT ĐI (VỀ 0s)
    // =========================================================================

    void ResetTurnCountdown(string turnKey, bool active)
    {
        if (!active)
        {
            _turnCountdownTimer.Stop();
            _lblTurnTimer.Text = "⏱ --";
            _lblTurnTimer.BackColor = Color.FromArgb(64, 64, 68);
            _lblTurnTimer.ForeColor = Color.LightGray;
            return;
        }

        if (_lastTurnKey != turnKey)
        {
            _lastTurnKey = turnKey;
            _turnSecondsLeft = Protocol.TurnSeconds;
        }

        RenderTurnTimerBadge();
        if (!_turnCountdownTimer.Enabled)
            _turnCountdownTimer.Start();
    }

    void RenderTurnTimerBadge()
    {
        _lblTurnTimer.Text = $"⏱ Còn {_turnSecondsLeft}s";
        if (_turnSecondsLeft <= 5)
        {
            _lblTurnTimer.BackColor = Color.FromArgb(185, 36, 36);
            _lblTurnTimer.ForeColor = Color.White;
        }
        else if (_turnSecondsLeft <= 10)
        {
            _lblTurnTimer.BackColor = Color.FromArgb(204, 118, 24);
            _lblTurnTimer.ForeColor = Color.White;
        }
        else
        {
            _lblTurnTimer.BackColor = Color.FromArgb(34, 78, 54);
            _lblTurnTimer.ForeColor = Color.FromArgb(248, 236, 188);
        }
    }

    void OnTurnCountdownTick(object? sender, EventArgs e)
    {
        if (IsDisposed || _ticketDialogShowing || _endedDialogShowing) return;

        if (_turnSecondsLeft > 0)
        {
            _turnSecondsLeft--;
            RenderTurnTimerBadge();
        }

        if (_turnSecondsLeft == 0)
        {
            _turnCountdownTimer.Stop();
            if (_isOffline && _offlineState != null && !_offlineState.IsSetupPhase && !_offlineState.IsGameEnded())
            {
                if (_offlineState.CurrentPlayerId == _offlineHumanId)
                {
                    _lblStatus.Text = "Hết thời gian lượt! Hệ thống tự động chuyển lượt sang Bot.";
                    _offlineState.EndTurn();
                    RefreshOfflineUi();
                }
            }
        }
    }

    // =========================================================================
    // CHẾ ĐỘ OFFLINE (ĐẤU VỚI BOT AI)
    // =========================================================================

    void InitOfflineMatch()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        _offlineState = GameSetup.Create(_map, ids, ["Red", "Blue", "Green"], _rng);
        _offlineHumanId = _offlineState.Players[0].MatchPlayerId;

        for (int i = 1; i < _offlineState.Players.Count; i++)
        {
            var bot = _offlineState.Players[i];
            var keep = bot.PendingTickets.Take(2).Select(t => t.TicketCode).ToList();
            TicketRules.KeepTickets(_offlineState, bot.MatchPlayerId, keep);
        }

        RefreshOfflineUi();
    }

    void RefreshOfflineUi()
    {
        if (_offlineState == null || IsDisposed) return;
        var gs = _offlineState;
        var me = gs.Players.First(p => p.MatchPlayerId == _offlineHumanId);
        bool myTurn = !gs.IsSetupPhase && gs.CurrentPlayerId == _offlineHumanId;

        _lblTurnInfo.Text = gs.IsGameEnded()
            ? "TRẬN ĐẤU ĐÃ KẾT THÚC!"
            : gs.IsSetupPhase
                ? "Giai đoạn chuẩn bị: Hãy chọn Vé nhiệm vụ ban đầu!"
                : myTurn
                    ? $"LƯỢT CỦA BẠN (Lượt #{gs.TurnNumber}) — Đã rút {gs.CardsDrawnThisTurn}/2 thẻ"
                    : $"Đang chờ Bot đi (Lượt #{gs.TurnNumber})...";

        ResetTurnCountdown($"OFF_{gs.TurnNumber}_{gs.CurrentPlayerId}", !gs.IsSetupPhase && !gs.IsGameEnded());

        _btnDrawDeck.Enabled = myTurn && !gs.IsGameEnded();
        _btnDrawTickets.Enabled = myTurn && gs.CardsDrawnThisTurn == 0 && !gs.IsGameEnded();
        _btnClaimRoute.Enabled = myTurn && gs.CardsDrawnThisTurn == 0 && !gs.IsGameEnded();

        _playersList.Items.Clear();
        for (int i = 0; i < gs.Players.Count; i++)
        {
            var p = gs.Players[i];
            string tag = p.MatchPlayerId == _offlineHumanId ? "Bạn" : $"Bot #{i}";
            string turnMark = p.MatchPlayerId == gs.CurrentPlayerId ? "▶ " : "   ";
            _playersList.Items.Add($"{turnMark}{tag} [{p.TrainColor}] — Điểm: {p.RouteScore} | Toa: {p.RemainingTrains} | Bài: {p.HandCards.Count}");
        }

        _ticketsList.Items.Clear();
        foreach (var t in me.DestinationTickets)
        {
            bool done = Scoring.IsConnected(gs, me, t.CityACode, t.CityBCode);
            _ticketsList.Items.Add($"{(done ? "[XONG]" : "[CHƯA]")} {t.CityACode} ↔ {t.CityBCode} (+{t.Points}đ)");
        }

        RenderFaceUpCards(gs.FaceUpCards, myTurn && !gs.IsGameEnded());
        RenderHandCards(me.HandCards);
        _mapCanvas.Invalidate();

        if (me.PendingTickets.Count > 0 && !_ticketDialogShowing)
        {
            PromptSelectTickets(me.PendingTickets, isInitial: gs.IsSetupPhase, codes =>
            {
                var res = TicketRules.KeepTickets(gs, _offlineHumanId, codes);
                if (!res.Ok) MessageBox.Show(res.Message, "Lỗi chọn vé");
                RefreshOfflineUi();
            });
            return;
        }

        if (gs.IsGameEnded() && !_endedDialogShowing)
        {
            _endedDialogShowing = true;
            _turnCountdownTimer.Stop();
            var results = GameFlow.GetResults(gs) ?? [];
            var lines = results.Select(r =>
            {
                int pIdx = gs.Players.FindIndex(x => x.MatchPlayerId == r.MatchPlayerId);
                string name = pIdx == 0 ? "Bạn" : $"Bot #{pIdx}";
                return $"Hạng {r.Place}: {name} — Tổng {r.Total}đ (Tuyến {r.RouteScore}, Vé +{r.TicketBonus}/-{r.TicketPenalty}, Dài nhất +{r.LongestRouteBonus})";
            });
            MessageBox.Show(string.Join(Environment.NewLine, lines), "Kết quả trận đấu Offline");
            return;
        }

        if (!gs.IsSetupPhase && !gs.IsGameEnded() && gs.CurrentPlayerId != _offlineHumanId)
            RunBotsIfNeeded();
    }

    async void RunBotsIfNeeded()
    {
        if (_botLoopRunning || _offlineState == null || _offlineState.IsSetupPhase || _offlineState.IsGameEnded())
            return;

        _botLoopRunning = true;
        try
        {
            while (!IsDisposed && _offlineState != null && !_offlineState.IsGameEnded() && _offlineState.CurrentPlayerId != _offlineHumanId)
            {
                await Task.Delay(650);
                if (IsDisposed || _offlineState == null || _offlineState.IsGameEnded() || _offlineState.CurrentPlayerId == _offlineHumanId)
                    break;

                var bot = _offlineState.GetCurrentPlayer();
                if (bot.MatchPlayerId == _offlineHumanId)
                    break;

                bool acted = false;
                foreach (var r in _offlineState.Routes.Where(x => !x.IsClaimed()).OrderByDescending(x => x.RouteLength))
                {
                    if (r.RouteLength > bot.RemainingTrains) continue;
                    var cards = PickBotCardsForRoute(bot, r);
                    if (cards != null && RouteRules.TryClaim(_offlineState, bot.MatchPlayerId, r.RouteCode, cards).Ok)
                    {
                        _lblStatus.Text = $"Bot đã chiếm tuyến {r.CityACode} ↔ {r.CityBCode} ({r.RouteLength} toa).";
                        acted = true;
                        break;
                    }
                }

                if (!acted)
                {
                    for (int k = 0; k < 2 && _offlineState.CurrentPlayerId == bot.MatchPlayerId; k++)
                    {
                        var d = TrainCardRules.DrawFromDeck(_offlineState, bot.MatchPlayerId, _rng);
                        if (!d.Ok)
                        {
                            int idx = _offlineState.FaceUpCards.FindIndex(c => !c.IsLocomotive);
                            if (idx >= 0) d = TrainCardRules.DrawFaceUp(_offlineState, bot.MatchPlayerId, idx, _rng);
                        }
                        if (!d.Ok || d.TurnEnded) break;
                    }
                    if (_offlineState.CurrentPlayerId == bot.MatchPlayerId)
                        _offlineState.EndTurn();
                    _lblStatus.Text = "Bot vừa rút thẻ tàu.";
                }

                RefreshOfflineUi();
            }
        }
        finally
        {
            _botLoopRunning = false;
        }
    }

    static List<Guid>? PickBotCardsForRoute(Player bot, Route route)
    {
        var locos = bot.HandCards.Where(c => c.IsLocomotive).Select(c => c.CardId).ToList();
        IEnumerable<string> colors = route.IsGrayRoute()
            ? bot.HandCards.Where(c => !c.IsLocomotive).Select(c => c.ColorCode!).Distinct()
            : [route.ColorCode!];

        foreach (var col in colors)
        {
            var same = bot.HandCards.Where(c => !c.IsLocomotive && c.ColorCode == col).Select(c => c.CardId).ToList();
            if (same.Count + locos.Count >= route.RouteLength)
                return same.Take(route.RouteLength).Concat(locos.Take(Math.Max(0, route.RouteLength - same.Count))).ToList();
        }
        return null;
    }

    // =========================================================================
    // CHẾ ĐỘ ONLINE (ĐỌC DỮ LIỆU TỪ GAME_SNAPSHOT)
    // =========================================================================

    void OnOnlineSnapshotReceived(JsonElement snap)
    {
        if (IsDisposed) return;
        _onlineSnapshot = snap.Clone();
        string myId = _client?.PlayerId ?? "";
        string curTurnId = snap.TryGetProperty("currentTurnPlayerId", out var ct) ? ct.GetString() ?? "" : "";
        bool isSetup = snap.TryGetProperty("isSetupPhase", out var sp) && sp.GetBoolean();
        int turnNum = snap.TryGetProperty("turnNumber", out var tn) ? tn.GetInt32() : 1;
        int drawn = snap.TryGetProperty("cardsDrawnThisTurn", out var cd) ? cd.GetInt32() : 0;

        bool myTurn = !isSetup && curTurnId == myId;
        _lblTurnInfo.Text = isSetup
            ? "Giai đoạn chuẩn bị: Hãy chọn Vé nhiệm vụ ban đầu!"
            : myTurn
                ? $"LƯỢT CỦA BẠN (Lượt #{turnNum}) — Đã rút {drawn}/2 thẻ"
                : $"Đang chờ đối thủ đi (Lượt #{turnNum})...";

        ResetTurnCountdown($"ON_{turnNum}_{curTurnId}", !isSetup);

        _btnDrawDeck.Enabled = myTurn;
        _btnDrawTickets.Enabled = myTurn && drawn == 0;
        _btnClaimRoute.Enabled = myTurn && drawn == 0;

        _playersList.Items.Clear();
        List<TrainCard> myHand = [];
        List<DestinationTicket> myTickets = [];
        List<DestinationTicket> myPending = [];

        if (snap.TryGetProperty("players", out var playersEl) && playersEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in playersEl.EnumerateArray())
            {
                string pid = p.GetProperty("playerId").GetString() ?? "";
                string name = p.GetProperty("name").GetString() ?? "Player";
                string color = p.GetProperty("trainColor").GetString() ?? "";
                int score = p.GetProperty("routeScore").GetInt32();
                int trains = p.GetProperty("remainingTrains").GetInt32();
                int handCnt = p.GetProperty("handCount").GetInt32();
                string prefix = pid == curTurnId ? "▶ " : "   ";
                _playersList.Items.Add($"{prefix}{name} [{color}] — {score}đ | Toa: {trains} | Bài: {handCnt}");

                if (pid == myId)
                {
                    if (p.TryGetProperty("handCards", out var hc))
                        myHand = hc.Deserialize<List<TrainCard>>(Json.Options) ?? [];
                    if (p.TryGetProperty("destinationTickets", out var dt))
                        myTickets = dt.Deserialize<List<DestinationTicket>>(Json.Options) ?? [];
                    if (p.TryGetProperty("pendingTickets", out var pt))
                        myPending = pt.Deserialize<List<DestinationTicket>>(Json.Options) ?? [];
                }
            }
        }

        _ticketsList.Items.Clear();
        foreach (var t in myTickets)
            _ticketsList.Items.Add($"• {t.CityACode} ↔ {t.CityBCode} (+{t.Points}đ)");

        var faceUp = snap.TryGetProperty("faceUpCards", out var fu)
            ? fu.Deserialize<List<TrainCard>>(Json.Options) ?? []
            : [];

        RenderFaceUpCards(faceUp, myTurn);
        RenderHandCards(myHand);
        _mapCanvas.Invalidate();

        if (myPending.Count > 0 && !_ticketDialogShowing && _client != null)
        {
            PromptSelectTickets(myPending, isInitial: isSetup, async codes =>
            {
                try { await _client.KeepTicketsAsync(codes); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Lỗi chọn vé"); }
            });
        }
    }

    void OnOnlineGameEnded(JsonElement? payload)
    {
        if (_endedDialogShowing || IsDisposed) return;
        _endedDialogShowing = true;
        _turnCountdownTimer.Stop();
        string summary = "Trận đấu đã kết thúc! Hệ thống đã lưu điểm vào hồ sơ.";
        if (payload is JsonElement el && el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty("results", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
        {
            var lines = resEl.EnumerateArray().Select(r =>
                $"Hạng {r.GetProperty("place").GetInt32()}: {r.GetProperty("name").GetString()} — {r.GetProperty("total").GetInt32()}đ");
            summary = string.Join(Environment.NewLine, lines);
        }
        MessageBox.Show(summary, "Kết quả trận đấu");
        Close();
    }

    void OnOnlineDisconnected(string reason)
    {
        if (IsDisposed) return;
        _turnCountdownTimer.Stop();
        MessageBox.Show($"Mất kết nối tới Server: {reason}", "Mất kết nối");
        Close();
    }

    // =========================================================================
    // HÀNH ĐỘNG CỦA NGƯỜI CHƠI
    // =========================================================================

    async Task DrawFromDeckAsync()
    {
        try
        {
            if (_isOffline && _offlineState != null)
            {
                var r = TrainCardRules.DrawFromDeck(_offlineState, _offlineHumanId, _rng);
                if (!r.Ok) { _lblStatus.Text = r.Message; return; }
                _lblStatus.Text = "Bạn vừa rút 1 thẻ từ chồng rút.";
                RefreshOfflineUi();
            }
            else if (_client != null)
            {
                await _client.DrawDeckCardAsync();
            }
        }
        catch (Exception ex) { _lblStatus.Text = ex.Message; }
    }

    async Task DrawFaceUpAsync(int index)
    {
        try
        {
            if (_isOffline && _offlineState != null)
            {
                var r = TrainCardRules.DrawFaceUp(_offlineState, _offlineHumanId, index, _rng);
                if (!r.Ok) { _lblStatus.Text = r.Message; return; }
                _lblStatus.Text = "Bạn vừa rút 1 thẻ mở.";
                RefreshOfflineUi();
            }
            else if (_client != null)
            {
                await _client.DrawFaceUpCardAsync(index);
            }
        }
        catch (Exception ex) { _lblStatus.Text = ex.Message; }
    }

    async Task DrawTicketsAsync()
    {
        try
        {
            if (_isOffline && _offlineState != null)
            {
                var r = TicketRules.DrawTickets(_offlineState, _offlineHumanId, _rng);
                if (!r.Ok) { _lblStatus.Text = r.Message; return; }
                RefreshOfflineUi();
            }
            else if (_client != null)
            {
                await _client.DrawTicketsAsync();
            }
        }
        catch (Exception ex) { _lblStatus.Text = ex.Message; }
    }

    async Task ClaimSelectedRouteAsync()
    {
        if (string.IsNullOrEmpty(_selectedRouteCode))
        {
            _lblStatus.Text = "Hãy bấm chọn một tuyến đường trên bản đồ trước.";
            return;
        }
        if (_selectedCardIds.Count == 0)
        {
            _lblStatus.Text = "Hãy bấm chọn các thẻ bài trên tay ở thanh bên dưới để trả phí chiếm tuyến.";
            return;
        }

        try
        {
            var chosen = _selectedCardIds.ToList();
            if (_isOffline && _offlineState != null)
            {
                var r = RouteRules.TryClaim(_offlineState, _offlineHumanId, _selectedRouteCode, chosen);
                if (!r.Ok) { _lblStatus.Text = r.Message; return; }
                _selectedCardIds.Clear();
                _selectedRouteCode = null;
                _lblStatus.Text = "Chiếm tuyến thành công!";
                RefreshOfflineUi();
            }
            else if (_client != null)
            {
                await _client.ClaimRouteAsync(_selectedRouteCode, chosen);
                _selectedCardIds.Clear();
                _selectedRouteCode = null;
            }
        }
        catch (Exception ex) { _lblStatus.Text = ex.Message; }
    }

    async Task LeaveMatchAsync()
    {
        if (MessageBox.Show("Bạn có chắc muốn rời khỏi trận đấu này?", "Xác nhận", MessageBoxButtons.YesNo) != DialogResult.Yes)
            return;

        if (!_isOffline && _client != null)
        {
            try { await _client.LeaveRoomAsync(); } catch { }
        }
        Close();
    }

    // =========================================================================
    // VẼ THẺ BÀI & BẢN ĐỒ VIỆT NAM
    // =========================================================================

    void RenderFaceUpCards(List<TrainCard> cards, bool canClick)
    {
        _faceUpPanel.Controls.Clear();
        for (int i = 0; i < cards.Count; i++)
        {
            int idx = i;
            var c = cards[i];
            string code = c.IsLocomotive ? "LOCOMOTIVE" : (c.ColorCode ?? "GRAY");
            var btn = new Button
            {
                Width = 66,
                Height = 96,
                Text = c.IsLocomotive ? "ĐẦU\nMÁY" : code,
                BackColor = Palette.GetValueOrDefault(code, Color.Gray),
                ForeColor = code is "WHITE" or "YELLOW" ? Color.Black : Color.White,
                Font = new Font("Segoe UI", 8f, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Enabled = canClick,
                Cursor = canClick ? Cursors.Hand : Cursors.Default
            };
            btn.Click += async (_, _) => await DrawFaceUpAsync(idx);
            _faceUpPanel.Controls.Add(btn);
        }
    }

    void RenderHandCards(List<TrainCard> cards)
    {
        var validIds = cards.Select(c => c.CardId).ToHashSet();
        _selectedCardIds.RemoveWhere(id => !validIds.Contains(id));

        _handPanel.Controls.Clear();
        foreach (var c in cards)
        {
            string code = c.IsLocomotive ? "LOCOMOTIVE" : (c.ColorCode ?? "GRAY");
            bool selected = _selectedCardIds.Contains(c.CardId);
            var btn = new Button
            {
                Width = 74,
                Height = 84,
                Text = (selected ? "✔ " : "") + (c.IsLocomotive ? "ĐẦU\nMÁY" : code),
                BackColor = Palette.GetValueOrDefault(code, Color.Gray),
                ForeColor = code is "WHITE" or "YELLOW" ? Color.Black : Color.White,
                Font = new Font("Segoe UI", 8f, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(4, selected ? 0 : 10, 4, 2),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = selected ? 3 : 1;
            btn.FlatAppearance.BorderColor = selected ? Color.Gold : Color.DimGray;
            btn.Click += (_, _) =>
            {
                if (!_selectedCardIds.Add(c.CardId)) _selectedCardIds.Remove(c.CardId);
                RenderHandCards(cards);
            };
            _handPanel.Controls.Add(btn);
        }
    }

    void OnPaintMap(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float scaleX = (_mapCanvas.Width - 80f) / 1000f;
        float scaleY = (_mapCanvas.Height - 60f) / 1200f;
        float scale = Math.Min(scaleX, scaleY);
        float offX = (_mapCanvas.Width - 1000f * scale) / 2f;
        float offY = (_mapCanvas.Height - 1200f * scale) / 2f;

        PointF ToScreen(City c) => new(offX + c.X * scale, offY + c.Y * scale);
        var cityLookup = _map.Cities.ToDictionary(c => c.CityCode, c => c);

        var routeOwners = new Dictionary<string, string?>();
        if (_isOffline && _offlineState != null)
        {
            foreach (var r in _offlineState.Routes)
                routeOwners[r.RouteCode] = r.OwnerMatchPlayerId?.ToString();
        }
        else if (_onlineSnapshot is JsonElement snap && snap.TryGetProperty("routes", out var rArr))
        {
            foreach (var r in rArr.EnumerateArray())
            {
                string rc = r.GetProperty("routeCode").GetString() ?? "";
                string? owner = r.TryGetProperty("ownerPlayerId", out var op) && op.ValueKind == JsonValueKind.String
                    ? op.GetString()
                    : null;
                routeOwners[rc] = owner;
            }
        }

        foreach (var r in _map.Routes)
        {
            if (!cityLookup.TryGetValue(r.CityACode, out var ca) || !cityLookup.TryGetValue(r.CityBCode, out var cb))
                continue;

            var p1 = ToScreen(ca);
            var p2 = ToScreen(cb);
            if (r.ParallelIndex == 2)
            {
                p1 = new PointF(p1.X + 5, p1.Y + 4);
                p2 = new PointF(p2.X + 5, p2.Y + 4);
            }

            string colorKey = string.IsNullOrEmpty(r.ColorCode) ? "GRAY" : r.ColorCode;
            var lineColor = Palette.GetValueOrDefault(colorKey, Color.Gray);
            bool isSelected = r.RouteCode == _selectedRouteCode;
            bool isOwned = routeOwners.TryGetValue(r.RouteCode, out var ownerId) && !string.IsNullOrEmpty(ownerId);

            using var pen = new Pen(isSelected ? Color.Gold : lineColor, isSelected ? 6f : (isOwned ? 5.5f : 3f));
            if (!isOwned) pen.DashStyle = DashStyle.Dash;
            g.DrawLine(pen, p1, p2);

            var mid = new PointF((p1.X + p2.X) / 2f, (p1.Y + p2.Y) / 2f);
            using var badgeBrush = new SolidBrush(isOwned ? Color.DarkRed : Color.FromArgb(245, 240, 228));
            g.FillEllipse(badgeBrush, mid.X - 9, mid.Y - 9, 18, 18);
            g.DrawEllipse(Pens.DimGray, mid.X - 9, mid.Y - 9, 18, 18);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(r.RouteLength.ToString(), Font, isOwned ? Brushes.White : Brushes.Black, mid, sf);
        }

        using var cityFont = new Font("Segoe UI", 8f, FontStyle.Bold);
        foreach (var c in _map.Cities)
        {
            var pt = ToScreen(c);
            g.FillEllipse(Brushes.DarkRed, pt.X - 5, pt.Y - 5, 10, 10);
            g.DrawEllipse(Pens.White, pt.X - 5, pt.Y - 5, 10, 10);
            g.DrawString(c.Name, cityFont, Brushes.Black, pt.X + 6, pt.Y - 6);
        }
    }

    void OnMapMouseClick(object? sender, MouseEventArgs e)
    {
        float scaleX = (_mapCanvas.Width - 80f) / 1000f;
        float scaleY = (_mapCanvas.Height - 60f) / 1200f;
        float scale = Math.Min(scaleX, scaleY);
        float offX = (_mapCanvas.Width - 1000f * scale) / 2f;
        float offY = (_mapCanvas.Height - 1200f * scale) / 2f;

        var cityLookup = _map.Cities.ToDictionary(c => c.CityCode, c => c);
        Route? nearest = null;
        double bestDist = 18.0;

        foreach (var r in _map.Routes)
        {
            if (!cityLookup.TryGetValue(r.CityACode, out var ca) || !cityLookup.TryGetValue(r.CityBCode, out var cb))
                continue;
            float mx = offX + ((ca.X + cb.X) / 2f) * scale + (r.ParallelIndex == 2 ? 5 : 0);
            float my = offY + ((ca.Y + cb.Y) / 2f) * scale + (r.ParallelIndex == 2 ? 4 : 0);
            double dx = e.X - mx;
            double dy = e.Y - my;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d < bestDist) { bestDist = d; nearest = r; }
        }

        if (nearest != null)
        {
            _selectedRouteCode = nearest.RouteCode;
            string colName = string.IsNullOrEmpty(nearest.ColorCode) ? "MÀU BẤT KỲ (XÁM)" : nearest.ColorCode;
            _lblStatus.Text = $"Đã chọn tuyến {nearest.RouteCode}: {nearest.CityACode} ↔ {nearest.CityBCode} | Cần {nearest.RouteLength} thẻ {colName}.";
            _mapCanvas.Invalidate();
        }
    }

    void PromptSelectTickets(List<DestinationTicket> pending, bool isInitial, Action<List<string>> onConfirm)
    {
        _ticketDialogShowing = true;
        using var dlg = new Form
        {
            Text = isInitial ? "Chọn Vé nhiệm vụ ban đầu (Giữ ít nhất 1 vé)" : "Chọn Vé nhiệm vụ rút thêm (Giữ ít nhất 1 vé)",
            Size = new Size(440, 280),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };

        var clb = new CheckedListBox
        {
            Dock = DockStyle.Top,
            Height = 175,
            CheckOnClick = true,
            Font = new Font("Segoe UI", 10f)
        };
        foreach (var t in pending)
            clb.Items.Add($"{t.TicketCode}: {t.CityACode} ↔ {t.CityBCode} ({t.Points} điểm)", true);

        var btnOk = new Button
        {
            Text = "Xác nhận giữ vé đã chọn",
            Dock = DockStyle.Bottom,
            Height = 40,
            BackColor = Color.FromArgb(42, 132, 74),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnOk.Click += (_, _) =>
        {
            if (clb.CheckedIndices.Count == 0)
            {
                MessageBox.Show("Bạn phải giữ lại ít nhất 1 vé nhiệm vụ!");
                return;
            }
            dlg.DialogResult = DialogResult.OK;
            dlg.Close();
        };

        dlg.Controls.Add(clb);
        dlg.Controls.Add(btnOk);
        dlg.ShowDialog(this);

        var chosenCodes = clb.CheckedIndices.Cast<int>().Select(i => pending[i].TicketCode).ToList();
        if (chosenCodes.Count == 0) chosenCodes.Add(pending[0].TicketCode);

        _ticketDialogShowing = false;
        onConfirm(chosenCodes);
    }

    sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel() => DoubleBuffered = true;
    }

    private void GameForm_Load(object sender, EventArgs e)
    {

    }
}