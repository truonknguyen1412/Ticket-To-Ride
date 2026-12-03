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
    readonly bool _isBotMode;
    readonly int _offlinePlayerCount;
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

    static readonly string[] TrainColors = ["Red", "Blue", "Green", "Yellow"];

    static readonly Dictionary<string, Color> Palette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RED"] = Color.FromArgb(204, 51, 51),
        ["BLUE"] = Color.FromArgb(46, 108, 178),
        ["GREEN"] = Color.FromArgb(46, 148, 84),
        ["YELLOW"] = Color.FromArgb(228, 184, 44),
        ["BLACK"] = Color.FromArgb(44, 44, 48),
        ["WHITE"] = Color.FromArgb(245, 243, 236),
        ["ORANGE"] = Color.FromArgb(230, 122, 36),
        ["PINK"] = Color.FromArgb(218, 112, 168),
        ["LOCOMOTIVE"] = Color.FromArgb(142, 68, 173),
        ["GRAY"] = Color.FromArgb(142, 148, 156)
    };

    enum LabelAnchor { Right, Left, Top, Bottom, TopLeft, TopRight, BottomRight }

    // Căn chỉnh hướng nhãn riêng từng thành phố để không bao giờ che đường ray hay số toa
    static readonly Dictionary<string, LabelAnchor> CityLabelAnchors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SAPA"] = LabelAnchor.Left,
        ["SP"] = LabelAnchor.Left,
        ["HAGIANG"] = LabelAnchor.Top,
        ["HG"] = LabelAnchor.Top,
        ["CAOBANG"] = LabelAnchor.Right,
        ["CB"] = LabelAnchor.Right,
        ["HALONG"] = LabelAnchor.Right,
        ["HL"] = LabelAnchor.Right,
        ["HAIPHONG"] = LabelAnchor.Right,
        ["HP"] = LabelAnchor.Right,
        ["HANOI"] = LabelAnchor.Right,
        ["HN"] = LabelAnchor.Right,
        ["NINHBINH"] = LabelAnchor.Right,
        ["NB"] = LabelAnchor.Right,
        ["VINH"] = LabelAnchor.Left,
        ["DONGHOI"] = LabelAnchor.Left,
        ["DH"] = LabelAnchor.Left,
        ["HUE"] = LabelAnchor.Left,
        ["DANANG"] = LabelAnchor.Right,
        ["DN"] = LabelAnchor.Right,
        ["QUANGNGAI"] = LabelAnchor.Right,
        ["QN"] = LabelAnchor.Right,
        ["KONTUM"] = LabelAnchor.Left,
        ["KT"] = LabelAnchor.Left,
        ["QUYNHON"] = LabelAnchor.Right,
        ["QNH"] = LabelAnchor.Right,
        ["PLEIKU"] = LabelAnchor.Left,
        ["PK"] = LabelAnchor.Left,
        ["BUONMATHUOT"] = LabelAnchor.Left,
        ["BMT"] = LabelAnchor.Left,
        ["NHATRANG"] = LabelAnchor.Right,
        ["NT"] = LabelAnchor.Right,
        ["DALAT"] = LabelAnchor.Left,
        ["DL"] = LabelAnchor.Left,
        ["PHANTHIET"] = LabelAnchor.Right,
        ["PT"] = LabelAnchor.Right,
        ["TPHCM"] = LabelAnchor.TopLeft,
        ["HCM"] = LabelAnchor.TopLeft,
        ["SG"] = LabelAnchor.TopLeft,
        ["CANTHO"] = LabelAnchor.BottomRight,
        ["CT"] = LabelAnchor.BottomRight,
        ["PHUQUOC"] = LabelAnchor.Left,
        ["PQ"] = LabelAnchor.Left,
        ["CAMAU"] = LabelAnchor.Left,
        ["CM"] = LabelAnchor.Left
    };

    public GameForm(GameClient client) : this(client, isOffline: false, isBotMode: false, offlinePlayerCount: 2) { }
    public GameForm() : this(null, isOffline: true, isBotMode: true, offlinePlayerCount: 3) { }
    public GameForm(bool isBotMode, int offlinePlayerCount)
        : this(null, isOffline: true, isBotMode: isBotMode, offlinePlayerCount: Math.Clamp(offlinePlayerCount, 2, 4)) { }

    GameForm(GameClient? client, bool isOffline, bool isBotMode, int offlinePlayerCount)
    {
        _client = client;
        _isOffline = isOffline;
        _isBotMode = isBotMode;
        _offlinePlayerCount = Math.Clamp(offlinePlayerCount, 2, 4);
        _map = MapData.Load();

        Text = isOffline
            ? (isBotMode
                ? $"Ticket to Ride: Vietnam — Đấu Bot ({_offlinePlayerCount} người)"
                : $"Ticket to Ride: Vietnam — Chung một máy ({_offlinePlayerCount} người)")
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
            BackColor = Color.FromArgb(212, 229, 238) // Màu biển Đông
        };
        _mapCanvas.Paint += OnPaintMap;
        _mapCanvas.MouseClick += OnMapMouseClick;
        _mapCanvas.Resize += (_, _) => _mapCanvas.Invalidate();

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

    string GetOfflinePlayerName(int index)
    {
        if (_isBotMode)
            return index == 0 ? "Bạn" : $"Bot #{index}";
        return $"Người chơi #{index + 1}";
    }

    // =========================================================================
    // ĐỒNG HỒ ĐẾM NGƯỢC LƯỢT ĐI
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
                int curIdx = _offlineState.Players.FindIndex(p => p.MatchPlayerId == _offlineState.CurrentPlayerId);
                bool isHumanTurn = !_isBotMode || curIdx == 0;
                if (isHumanTurn)
                {
                    _lblStatus.Text = $"Hết thời gian lượt! Tự động chuyển lượt sang {GetOfflinePlayerName((curIdx + 1) % _offlineState.Players.Count)}.";
                    _offlineState.EndTurn();
                    RefreshOfflineUi();
                }
            }
        }
    }

    // =========================================================================
    // CHẾ ĐỘ OFFLINE
    // =========================================================================

    void InitOfflineMatch()
    {
        var ids = Enumerable.Range(0, _offlinePlayerCount).Select(_ => Guid.NewGuid()).ToList();
        var colors = Enumerable.Range(0, _offlinePlayerCount).Select(i => TrainColors[i % TrainColors.Length]).ToList();
        _offlineState = GameSetup.Create(_map, ids, colors, _rng);
        _offlineHumanId = _offlineState.Players[0].MatchPlayerId;

        if (_isBotMode)
        {
            for (int i = 1; i < _offlineState.Players.Count; i++)
            {
                var bot = _offlineState.Players[i];
                var keep = bot.PendingTickets.Take(2).Select(t => t.TicketCode).ToList();
                TicketRules.KeepTickets(_offlineState, bot.MatchPlayerId, keep);
            }
        }

        RefreshOfflineUi();
    }

    void RefreshOfflineUi()
    {
        if (_offlineState == null || IsDisposed) return;
        var gs = _offlineState;
        int curIdx = Math.Max(0, gs.Players.FindIndex(p => p.MatchPlayerId == gs.CurrentPlayerId));
        var activePlayer = gs.Players[curIdx];
        var viewerPlayer = _isBotMode ? gs.Players[0] : activePlayer;
        bool activeIsBot = _isBotMode && curIdx > 0;
        bool canAct = !gs.IsSetupPhase && !gs.IsGameEnded() && !activeIsBot;

        _lblTurnInfo.Text = gs.IsGameEnded()
            ? "TRẬN ĐẤU ĐÃ KẾT THÚC!"
            : gs.IsSetupPhase
                ? $"Giai đoạn chuẩn bị: {GetOfflinePlayerName(curIdx)} chọn Vé nhiệm vụ ban đầu!"
                : activeIsBot
                    ? $"Đang chờ {GetOfflinePlayerName(curIdx)} đi (Lượt #{gs.TurnNumber})..."
                    : $"LƯỢT CỦA {GetOfflinePlayerName(curIdx).ToUpperInvariant()} (Lượt #{gs.TurnNumber}) — Đã rút {gs.CardsDrawnThisTurn}/2 thẻ";

        ResetTurnCountdown($"OFF_{gs.TurnNumber}_{gs.CurrentPlayerId}", !gs.IsSetupPhase && !gs.IsGameEnded());

        _btnDrawDeck.Enabled = canAct;
        _btnDrawTickets.Enabled = canAct && gs.CardsDrawnThisTurn == 0;
        _btnClaimRoute.Enabled = canAct && gs.CardsDrawnThisTurn == 0;

        _playersList.Items.Clear();
        for (int i = 0; i < gs.Players.Count; i++)
        {
            var p = gs.Players[i];
            string tag = GetOfflinePlayerName(i);
            string turnMark = p.MatchPlayerId == gs.CurrentPlayerId ? "▶ " : "   ";
            _playersList.Items.Add($"{turnMark}{tag} [{p.TrainColor}] — Điểm: {p.RouteScore} | Toa: {p.RemainingTrains} | Bài: {p.HandCards.Count}");
        }

        _ticketsList.Items.Clear();
        foreach (var t in viewerPlayer.DestinationTickets)
        {
            bool done = Scoring.IsConnected(gs, viewerPlayer, t.CityACode, t.CityBCode);
            _ticketsList.Items.Add($"{(done ? "[XONG]" : "[CHƯA]")} {t.CityACode} ↔ {t.CityBCode} (+{t.Points}đ)");
        }

        RenderFaceUpCards(gs.FaceUpCards, canAct);
        RenderHandCards(viewerPlayer.HandCards);
        _mapCanvas.Invalidate();

        if (activePlayer.PendingTickets.Count > 0 && !activeIsBot && !_ticketDialogShowing)
        {
            PromptSelectTickets(activePlayer.PendingTickets, isInitial: gs.IsSetupPhase, codes =>
            {
                var res = TicketRules.KeepTickets(gs, activePlayer.MatchPlayerId, codes);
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
                string name = pIdx >= 0 ? GetOfflinePlayerName(pIdx) : "Người chơi";
                return $"Hạng {r.Place}: {name} — Tổng {r.Total}đ (Tuyến {r.RouteScore}, Vé +{r.TicketBonus}/-{r.TicketPenalty}, Dài nhất +{r.LongestRouteBonus})";
            });
            MessageBox.Show(string.Join(Environment.NewLine, lines), "Kết quả trận đấu Offline");
            return;
        }

        if (_isBotMode && !gs.IsSetupPhase && !gs.IsGameEnded() && curIdx > 0)
            RunBotsIfNeeded();
    }

    async void RunBotsIfNeeded()
    {
        if (_botLoopRunning || !_isBotMode || _offlineState == null || _offlineState.IsSetupPhase || _offlineState.IsGameEnded())
            return;

        _botLoopRunning = true;
        try
        {
            while (!IsDisposed && _offlineState != null && !_offlineState.IsGameEnded())
            {
                int curIdx = _offlineState.Players.FindIndex(p => p.MatchPlayerId == _offlineState.CurrentPlayerId);
                if (curIdx <= 0) break;

                await Task.Delay(650);
                if (IsDisposed || _offlineState == null || _offlineState.IsGameEnded())
                    break;

                curIdx = _offlineState.Players.FindIndex(p => p.MatchPlayerId == _offlineState.CurrentPlayerId);
                if (curIdx <= 0) break;

                var bot = _offlineState.Players[curIdx];
                string botName = GetOfflinePlayerName(curIdx);

                bool acted = false;
                foreach (var r in _offlineState.Routes.Where(x => !x.IsClaimed()).OrderByDescending(x => x.RouteLength))
                {
                    if (r.RouteLength > bot.RemainingTrains) continue;
                    var cards = PickBotCardsForRoute(bot, r);
                    if (cards != null && RouteRules.TryClaim(_offlineState, bot.MatchPlayerId, r.RouteCode, cards).Ok)
                    {
                        _lblStatus.Text = $"{botName} đã chiếm tuyến {r.CityACode} ↔ {r.CityBCode} ({r.RouteLength} toa).";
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
                    _lblStatus.Text = $"{botName} vừa rút thẻ tàu.";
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
    // CHẾ ĐỘ ONLINE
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
                var r = TrainCardRules.DrawFromDeck(_offlineState, _offlineState.CurrentPlayerId, _rng);
                if (!r.Ok) { _lblStatus.Text = r.Message; return; }
                _lblStatus.Text = "Đã rút 1 thẻ từ chồng rút.";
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
                var r = TrainCardRules.DrawFaceUp(_offlineState, _offlineState.CurrentPlayerId, index, _rng);
                if (!r.Ok) { _lblStatus.Text = r.Message; return; }
                _lblStatus.Text = "Đã rút 1 thẻ mở.";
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
                var r = TicketRules.DrawTickets(_offlineState, _offlineState.CurrentPlayerId, _rng);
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
                var r = RouteRules.TryClaim(_offlineState, _offlineState.CurrentPlayerId, _selectedRouteCode, chosen);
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
    // VẼ THẺ BÀI & BẢN ĐỒ VIỆT NAM HÌNH CHỮ S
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

    (float ScaleX, float ScaleY, float OffX, float OffY, float MinX, float MinY, float WorldW, float WorldH) GetMapViewport()
    {
        if (_map.Cities.Count == 0)
            return (1f, 1f, 0f, 0f, 0f, 0f, 1f, 1f);

        float minX = _map.Cities.Min(c => c.X);
        float maxX = _map.Cities.Max(c => c.X);
        float minY = _map.Cities.Min(c => c.Y);
        float maxY = _map.Cities.Max(c => c.Y);

        float worldW = Math.Max(1f, maxX - minX);
        float worldH = Math.Max(1f, maxY - minY);

        float padLeft = 145f;
        float padRight = 155f;
        float padTop = 44f;
        float padBottom = 42f;

        float availW = Math.Max(140f, _mapCanvas.Width - padLeft - padRight);
        float availH = Math.Max(140f, _mapCanvas.Height - padTop - padBottom);

        // Giữ tỷ lệ chữ S Việt Nam thanh thoát, mở rộng nhẹ chiều ngang để các tuyến miền Bắc/Trung thoáng
        float baseScale = Math.Min(availW / (worldW * 1.16f), availH / worldH);
        float scaleX = baseScale * 1.16f;
        float scaleY = baseScale;

        float offX = padLeft + (availW - worldW * scaleX) / 2f;
        float offY = padTop + (availH - worldH * scaleY) / 2f;
        return (scaleX, scaleY, offX, offY, minX, minY, worldW, worldH);
    }

    PointF NormToScreen(float nx, float ny, (float ScaleX, float ScaleY, float OffX, float OffY, float MinX, float MinY, float WorldW, float WorldH) vp)
        => new(vp.OffX + nx * vp.WorldW * vp.ScaleX, vp.OffY + ny * vp.WorldH * vp.ScaleY);

    PointF CityToScreen(City c, (float ScaleX, float ScaleY, float OffX, float OffY, float MinX, float MinY, float WorldW, float WorldH) vp)
        => new(vp.OffX + (c.X - vp.MinX) * vp.ScaleX, vp.OffY + (c.Y - vp.MinY) * vp.ScaleY);

    void DrawVietnamGeography(Graphics g, (float ScaleX, float ScaleY, float OffX, float OffY, float MinX, float MinY, float WorldW, float WorldH) vp)
    {
        // Lưới kinh tuyến / vĩ tuyến nhẹ trên biển Đông
        using (var gridPen = new Pen(Color.FromArgb(45, 92, 132, 162), 1f) { DashStyle = DashStyle.Dot })
        {
            for (int x = 60; x < _mapCanvas.Width; x += 90)
                g.DrawLine(gridPen, x, 0, x, _mapCanvas.Height);
            for (int y = 60; y < _mapCanvas.Height; y += 90)
                g.DrawLine(gridPen, 0, y, _mapCanvas.Width, y);
        }

        // Đường bao lãnh thổ đất liền Việt Nam hình chữ S (tọa độ chuẩn hóa ôm sát các thành phố)
        var mainlandNorm = new (float X, float Y)[]
        {
            (-0.14f, -0.02f), // Tây Bắc (Điện Biên / Lai Châu)
            ( 0.04f, -0.06f), // Lào Cai / Sa Pa
            ( 0.34f, -0.09f), // Cực Bắc Lũng Cú - Hà Giang
            ( 0.66f, -0.07f), // Cao Bằng
            ( 0.88f, -0.01f), // Móng Cái / Lạng Sơn
            ( 0.94f,  0.08f), // Vịnh Hạ Long
            ( 0.72f,  0.14f), // Hải Phòng - Đồ Sơn
            ( 0.56f,  0.19f), // Nam Định / Ninh Bình
            ( 0.51f,  0.27f), // Thanh Hóa / Vinh
            ( 0.67f,  0.35f), // Hà Tĩnh / Đồng Hới
            ( 0.81f,  0.42f), // Quảng Trị / Huế
            ( 0.93f,  0.47f), // Đà Nẵng / Hội An
            ( 1.00f,  0.55f), // Quảng Ngãi
            ( 1.03f,  0.64f), // Quy Nhơn / Phú Yên
            ( 1.02f,  0.75f), // Nha Trang / Cam Ranh
            ( 0.96f,  0.86f), // Phan Rang / Phan Thiết
            ( 0.72f,  0.90f), // Vũng Tàu / cửa sông Cửu Long
            ( 0.45f,  0.97f), // Bạc Liêu / Sóc Trăng
            ( 0.28f,  1.05f), // Mũi Cà Mau
            ( 0.21f,  1.01f), // Năm Căn
            ( 0.22f,  0.92f), // Rạch Giá / Kiên Giang
            ( 0.31f,  0.86f), // Hà Tiên / Châu Đốc
            ( 0.45f,  0.82f), // Tây Ninh / Bình Phước
            ( 0.54f,  0.72f), // Đắk Nông / Buôn Ma Thuột
            ( 0.55f,  0.62f), // Gia Lai / Pleiku
            ( 0.56f,  0.52f), // Kon Tum / Ngọc Linh
            ( 0.72f,  0.45f), // Tây Quảng Nam
            ( 0.61f,  0.39f), // Tây Quảng Bình
            ( 0.44f,  0.31f), // Tây Nghệ An
            ( 0.35f,  0.22f), // Tây Thanh Hóa / Hòa Bình
            ( 0.14f,  0.14f), // Sơn La
            (-0.08f,  0.07f)  // Sông Đà
        };

        var mainlandPts = mainlandNorm.Select(p => NormToScreen(p.X, p.Y, vp)).ToArray();

        using var mainlandPath = new GraphicsPath();
        mainlandPath.AddClosedCurve(mainlandPts, 0.32f);

        // Đổ bóng bờ biển (thềm lục địa xanh ngọc nhạt)
        using (var shelfPen = new Pen(Color.FromArgb(115, 132, 188, 212), 18f) { LineJoin = LineJoin.Round })
            g.DrawPath(shelfPen, mainlandPath);

        // Nền đất liền hình chữ S màu ngà ấm
        using (var landBrush = new SolidBrush(Color.FromArgb(245, 238, 220)))
            g.FillPath(landBrush, mainlandPath);

        // Đường viền bờ biển & biên giới mảnh sắc nét
        using (var coastPen = new Pen(Color.FromArgb(148, 134, 108), 2.2f))
            g.DrawPath(coastPen, mainlandPath);

        // Đảo Phú Quốc
        var pqCenter = NormToScreen(0.06f, 0.90f, vp);
        var pqRect = new RectangleF(pqCenter.X - 16f, pqCenter.Y - 22f, 24f, 38f);
        using (var landBrush = new SolidBrush(Color.FromArgb(245, 238, 220)))
        using (var coastPen = new Pen(Color.FromArgb(148, 134, 108), 1.8f))
        {
            g.FillEllipse(landBrush, pqRect);
            g.DrawEllipse(coastPen, pqRect);
        }

        // Quần đảo Hoàng Sa & Trường Sa + nhãn Biển Đông
        using var seaFont = new Font("Segoe UI", 9.5f, FontStyle.Italic);
        using var islandFont = new Font("Segoe UI", 7.8f, FontStyle.Italic);
        using var seaBrush = new SolidBrush(Color.FromArgb(62, 106, 138));

        var hsPt = NormToScreen(1.24f, 0.44f, vp);
        g.FillEllipse(seaBrush, hsPt.X - 3, hsPt.Y - 3, 5, 5);
        g.FillEllipse(seaBrush, hsPt.X + 7, hsPt.Y + 2, 4, 4);
        g.DrawString("Quần đảo Hoàng Sa\n(Việt Nam)", islandFont, seaBrush, hsPt.X - 18, hsPt.Y + 8);

        var bdPt = NormToScreen(1.22f, 0.62f, vp);
        g.DrawString("BIỂN ĐÔNG", seaFont, seaBrush, bdPt.X - 12, bdPt.Y);

        var tsPt = NormToScreen(1.24f, 0.80f, vp);
        g.FillEllipse(seaBrush, tsPt.X - 4, tsPt.Y - 2, 5, 5);
        g.FillEllipse(seaBrush, tsPt.X + 6, tsPt.Y + 4, 4, 4);
        g.FillEllipse(seaBrush, tsPt.X + 1, tsPt.Y - 8, 4, 4);
        g.DrawString("Quần đảo Trường Sa\n(Việt Nam)", islandFont, seaBrush, tsPt.X - 18, tsPt.Y + 10);
    }

    (PointF P1, PointF P2, PointF Mid) GetRouteSegment(
        Route r, City ca, City cb, bool hasTwin,
        (float ScaleX, float ScaleY, float OffX, float OffY, float MinX, float MinY, float WorldW, float WorldH) vp)
    {
        var p1 = CityToScreen(ca, vp);
        var p2 = CityToScreen(cb, vp);

        if (hasTwin)
        {
            var a = p1;
            var b = p2;
            if (a.X > b.X || (Math.Abs(a.X - b.X) < 0.01f && a.Y > b.Y))
                (a, b) = (b, a);

            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float len = Math.Max(1f, MathF.Sqrt(dx * dx + dy * dy));
            float nx = -dy / len;
            float ny = dx / len;
            float shift = r.ParallelIndex == 2 ? 6.5f : -6.5f;

            p1 = new PointF(p1.X + nx * shift, p1.Y + ny * shift);
            p2 = new PointF(p2.X + nx * shift, p2.Y + ny * shift);
        }

        var mid = new PointF((p1.X + p2.X) / 2f, (p1.Y + p2.Y) / 2f);
        return (p1, p2, mid);
    }

    HashSet<string> BuildDoubleRoutePairs()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _map.Routes)
        {
            string key = GetRoutePairKey(r);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    static string GetRoutePairKey(Route r) =>
        string.Compare(r.CityACode, r.CityBCode, StringComparison.OrdinalIgnoreCase) <= 0
            ? $"{r.CityACode}|{r.CityBCode}"
            : $"{r.CityBCode}|{r.CityACode}";

    void OnPaintMap(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var vp = GetMapViewport();

        // 0. Vẽ nền bản đồ địa lý Việt Nam hình chữ S
        DrawVietnamGeography(g, vp);

        var cityLookup = _map.Cities.ToDictionary(c => c.CityCode, c => c);
        var doublePairs = BuildDoubleRoutePairs();

        var routeOwners = new Dictionary<string, string?>();
        var playerColors = new Dictionary<string, Color>();

        if (_isOffline && _offlineState != null)
        {
            foreach (var p in _offlineState.Players)
                playerColors[p.MatchPlayerId.ToString()] = Palette.GetValueOrDefault(p.TrainColor, Color.DarkRed);
            foreach (var r in _offlineState.Routes)
                routeOwners[r.RouteCode] = r.OwnerMatchPlayerId?.ToString();
        }
        else if (_onlineSnapshot is JsonElement snap)
        {
            if (snap.TryGetProperty("players", out var pArr))
            {
                foreach (var p in pArr.EnumerateArray())
                {
                    string pid = p.GetProperty("playerId").GetString() ?? "";
                    string col = p.GetProperty("trainColor").GetString() ?? "RED";
                    playerColors[pid] = Palette.GetValueOrDefault(col, Color.DarkRed);
                }
            }
            if (snap.TryGetProperty("routes", out var rArr))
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
        }

        // 1. Vẽ các tuyến đường & từng đốt toa tàu
        using var badgeFont = new Font("Segoe UI", 8f, FontStyle.Bold);
        using var sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        foreach (var r in _map.Routes)
        {
            if (!cityLookup.TryGetValue(r.CityACode, out var ca) || !cityLookup.TryGetValue(r.CityBCode, out var cb))
                continue;

            bool hasTwin = doublePairs.Contains(GetRoutePairKey(r));
            var (p1, p2, mid) = GetRouteSegment(r, ca, cb, hasTwin, vp);

            string colorKey = string.IsNullOrEmpty(r.ColorCode) ? "GRAY" : r.ColorCode;
            var baseColor = Palette.GetValueOrDefault(colorKey, Color.Gray);
            bool isSelected = r.RouteCode == _selectedRouteCode;
            bool isOwned = routeOwners.TryGetValue(r.RouteCode, out var ownerId) && !string.IsNullOrEmpty(ownerId);
            var ownerColor = isOwned && ownerId != null && playerColors.TryGetValue(ownerId, out var pc) ? pc : Color.DarkRed;

            if (isSelected)
            {
                using var glowPen = new Pen(Color.Gold, 10f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(glowPen, p1, p2);
            }

            int segs = Math.Max(1, (int)r.RouteLength);
            float dx = p2.X - p1.X;
            float dy = p2.Y - p1.Y;
            float totalLen = MathF.Sqrt(dx * dx + dy * dy);
            float gap = Math.Min(4f, totalLen / (segs * 4f));

            using var segPen = new Pen(isOwned ? ownerColor : baseColor, isOwned ? 6.5f : 5f)
            {
                StartCap = LineCap.Flat,
                EndCap = LineCap.Flat
            };
            using var borderPen = new Pen(Color.FromArgb(65, 50, 40), isOwned ? 8.2f : 6.6f);

            for (int i = 0; i < segs; i++)
            {
                float t0 = (float)i / segs;
                float t1 = (float)(i + 1) / segs;
                float padT = totalLen > 1f ? (gap * 0.5f) / totalLen : 0f;
                if (t1 - t0 > padT * 2.2f)
                {
                    t0 += padT;
                    t1 -= padT;
                }
                var a = new PointF(p1.X + dx * t0, p1.Y + dy * t0);
                var b = new PointF(p1.X + dx * t1, p1.Y + dy * t1);
                g.DrawLine(borderPen, a, b);
                g.DrawLine(segPen, a, b);
            }

            using var badgeBrush = new SolidBrush(isOwned ? ownerColor : Color.FromArgb(255, 252, 244));
            g.FillEllipse(badgeBrush, mid.X - 9, mid.Y - 9, 18, 18);
            g.DrawEllipse(isSelected ? Pens.DarkGoldenrod : Pens.DimGray, mid.X - 9, mid.Y - 9, 18, 18);
            g.DrawString(r.RouteLength.ToString(), badgeFont, isOwned ? Brushes.White : Brushes.Black, mid, sfCenter);
        }

        // 2. Vẽ các thành phố & nhãn tên tránh đè đường ray
        using var cityFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        using var labelBg = new SolidBrush(Color.FromArgb(228, 248, 242, 228));
        using var labelBorder = new Pen(Color.FromArgb(140, 160, 145, 120), 1f);
        using var cityTextBrush = new SolidBrush(Color.FromArgb(36, 28, 22));

        foreach (var c in _map.Cities)
        {
            var pt = CityToScreen(c, vp);
            g.FillEllipse(Brushes.DarkRed, pt.X - 5.5f, pt.Y - 5.5f, 11f, 11f);
            g.DrawEllipse(Pens.White, pt.X - 5.5f, pt.Y - 5.5f, 11f, 11f);

            var textSize = g.MeasureString(c.Name, cityFont);
            var anchor = CityLabelAnchors.GetValueOrDefault(c.CityCode, LabelAnchor.Right);

            float tx = pt.X + 8f;
            float ty = pt.Y - textSize.Height / 2f;

            switch (anchor)
            {
                case LabelAnchor.Left:
                    tx = pt.X - textSize.Width - 8f;
                    break;
                case LabelAnchor.Top:
                    tx = pt.X - textSize.Width / 2f;
                    ty = pt.Y - textSize.Height - 7f;
                    break;
                case LabelAnchor.Bottom:
                    tx = pt.X - textSize.Width / 2f;
                    ty = pt.Y + 7f;
                    break;
                case LabelAnchor.TopLeft:
                    tx = pt.X - textSize.Width - 5f;
                    ty = pt.Y - textSize.Height - 4f;
                    break;
                case LabelAnchor.TopRight:
                    tx = pt.X + 6f;
                    ty = pt.Y - textSize.Height - 4f;
                    break;
                case LabelAnchor.BottomRight:
                    tx = pt.X + 7f;
                    ty = pt.Y + 5f;
                    break;
            }

            tx = Math.Clamp(tx, 4f, Math.Max(4f, _mapCanvas.Width - textSize.Width - 4f));
            ty = Math.Clamp(ty, 4f, Math.Max(4f, _mapCanvas.Height - textSize.Height - 4f));

            var rect = new RectangleF(tx - 2f, ty, textSize.Width + 4f, textSize.Height);
            g.FillRectangle(labelBg, rect);
            g.DrawRectangle(labelBorder, rect.X, rect.Y, rect.Width, rect.Height);
            g.DrawString(c.Name, cityFont, cityTextBrush, tx, ty);
        }
    }

    void OnMapMouseClick(object? sender, MouseEventArgs e)
    {
        var vp = GetMapViewport();
        var cityLookup = _map.Cities.ToDictionary(c => c.CityCode, c => c);
        var doublePairs = BuildDoubleRoutePairs();

        Route? nearest = null;
        double bestDist = 20.0;

        foreach (var r in _map.Routes)
        {
            if (!cityLookup.TryGetValue(r.CityACode, out var ca) || !cityLookup.TryGetValue(r.CityBCode, out var cb))
                continue;

            bool hasTwin = doublePairs.Contains(GetRoutePairKey(r));
            var (p1, p2, mid) = GetRouteSegment(r, ca, cb, hasTwin, vp);

            double midDist = Math.Sqrt((e.X - mid.X) * (e.X - mid.X) + (e.Y - mid.Y) * (e.Y - mid.Y));
            double d = Math.Min(DistanceToSegment(e.Location, p1, p2), midDist);
            if (d < bestDist)
            {
                bestDist = d;
                nearest = r;
            }
        }

        if (nearest != null)
        {
            _selectedRouteCode = nearest.RouteCode;
            string colName = string.IsNullOrEmpty(nearest.ColorCode) ? "MÀU BẤT KỲ (XÁM)" : nearest.ColorCode;
            _lblStatus.Text = $"Đã chọn tuyến {nearest.RouteCode}: {nearest.CityACode} ↔ {nearest.CityBCode} | Cần {nearest.RouteLength} thẻ {colName}.";
            _mapCanvas.Invalidate();
        }
    }

    static double DistanceToSegment(Point p, PointF a, PointF b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        float lenSq = dx * dx + dy * dy;
        if (lenSq < 0.001f)
            return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));

        float t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0f, 1f);
        float projX = a.X + t * dx;
        float projY = a.Y + t * dy;
        return Math.Sqrt((p.X - projX) * (p.X - projX) + (p.Y - projY) * (p.Y - projY));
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

    private void GameForm_Load_1(object sender, EventArgs e)
    {

    }
}