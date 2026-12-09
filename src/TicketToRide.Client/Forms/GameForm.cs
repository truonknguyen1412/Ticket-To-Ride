using System.Drawing.Drawing2D;
using System.Text.Json;
using TicketToRide.Client.Utils;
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
    RichTextBox _chatLog = null!;
    TextBox _chatInput = null!;
    Font _chatBold = null!;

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
    readonly CardControl _btnDrawDeck;
    readonly CardControl _btnDrawTickets;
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
    static readonly Dictionary<string, string> ColorNamesVi = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RED"] = "Đỏ",
        ["BLUE"] = "Xanh dương",
        ["GREEN"] = "Xanh lá",
        ["YELLOW"] = "Vàng",
        ["BLACK"] = "Đen",
        ["WHITE"] = "Trắng",
        ["ORANGE"] = "Cam",
        ["PINK"] = "Hồng",
        ["LOCOMOTIVE"] = "Đầu máy",
        ["GRAY"] = "Xám"
    };
    const float CityRadius = 13f;
    const float RouteThickness = 13f;
    const float TwinOffset = 8.5f;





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

        Label MakeTitle(string text) => new Label
        {
            Text = text,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            TextAlign = ContentAlignment.BottomLeft,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        };
        var lblPlayers = MakeTitle("NGƯỜI CHƠI & ĐIỂM TUYẾN");
        var lblFaceUp = MakeTitle("5 THẺ BÀI MỞ (Bấm để rút)");
        var lblTickets = MakeTitle("VÉ NHIỆM VỤ CỦA BẠN");

        _playersList = new ListBox
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            IntegralHeight = false,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 60,
            SelectionMode = SelectionMode.None,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(236, 230, 206)
        };
        _playersList.DrawItem += DrawPlayerRow;
        _ticketsList = new ListBox { Dock = DockStyle.Fill, Margin = Padding.Empty, IntegralHeight = false, Font = new Font("Segoe UI", 9.5f) };

        _faceUpPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            AutoScroll = true,
            BackColor = Color.FromArgb(226, 214, 194)
        };

        var actionPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(0, 6, 0, 0) };

        _btnDrawDeck = new CardControl
        {
            Width = 112,
            Height = 96,
            Margin = new Padding(0, 0, 12, 6),
            Caption = "Chồng rút",
            CardColor = Color.FromArgb(46, 98, 148),
            TextColor = Color.White,
            IsDeck = true
        };
        _btnDrawTickets = new CardControl
        {
            Width = 112,
            Height = 96,
            Margin = new Padding(0, 0, 12, 6),
            Caption = "Chồng vé",
            CardColor = Color.FromArgb(128, 86, 42),
            TextColor = Color.White,
            IsDeck = true
        };
        var deckTips = new ToolTip();
        deckTips.SetToolTip(_btnDrawDeck, "Rút bài úp từ chồng rút");
        deckTips.SetToolTip(_btnDrawTickets, "Rút thêm Vé nhiệm vụ");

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

        _btnDrawDeck.Click += async (_, _) => { if (_btnDrawDeck.Enabled) await DrawFromDeckAsync(); };
        _btnDrawTickets.Click += async (_, _) => { if (_btnDrawTickets.Enabled) await DrawTicketsAsync(); };
        _btnClaimRoute.Click += async (_, _) => await ClaimSelectedRouteAsync();

        actionPanel.Controls.Add(_btnDrawDeck);
        actionPanel.Controls.Add(_btnDrawTickets);
        actionPanel.Controls.Add(_btnClaimRoute);

        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Font = new Font("Segoe UI", 9f, FontStyle.Italic),
            ForeColor = Color.FromArgb(72, 58, 46),
            Text = "Mẹo: Bấm vào một tuyến đường trên bản đồ và chọn đủ số thẻ bài bên dưới để chiếm tuyến."
        };

        // Cột phải: danh sách người chơi co giãn (kéo dài xuống), ô Vé nhiệm vụ nằm dưới cùng
        // ---- Khung trò chuyện ----
        var lblChat = MakeTitle("TRÒ CHUYỆN");
        _chatLog = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            Font = new Font("Segoe UI", 9.5f),
            DetectUrls = false,
            HideSelection = false,
            ScrollBars = RichTextBoxScrollBars.Vertical,
        };
        _chatBold = new Font(_chatLog.Font, FontStyle.Bold);
        _chatInput = new TextBox
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 10f),
            MaxLength = Protocol.MaxChatLength
        };
        var btnChatSend = new Button
        {
            Text = "Gửi",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            BackColor = Color.FromArgb(42, 132, 74),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        var chatInputRow = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 30,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        chatInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        chatInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64f));
        chatInputRow.Controls.Add(_chatInput, 0, 0);
        chatInputRow.Controls.Add(btnChatSend, 1, 0);

        var chatPanel = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        chatPanel.Controls.Add(_chatLog);       // khung điền đầy thêm trước
        chatPanel.Controls.Add(chatInputRow);   // khung dưới thêm sau

        _chatInput.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SendChatAsync();
        };
        btnChatSend.Click += async (_, _) => await SendChatAsync();
        AppendChat("Hệ thống",
            _isOffline ? "Chơi offline: chỉ bạn thấy tin nhắn trong khung này." : "Bạn có thể trò chuyện với người chơi trong trận.",
            Color.DimGray);

        // ---- Bố cục cột phải ----
        var rightLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 10,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        rightLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22f));    // 0 tiêu đề người chơi
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // 1 danh sách người chơi (giãn)
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));    // 2 tiêu đề chat
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 120f));   // 3 khung chat (nhỏ gọn)
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));    // 4 tiêu đề thẻ mở
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 100f));   // 5 5 thẻ mở
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 148f));   // 6 2 lá bài + nút chiếm tuyến
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));    // 7 mẹo
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));    // 8 tiêu đề vé
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 100f));   // 9 danh sách vé
        rightLayout.Controls.Add(lblPlayers, 0, 0);
        rightLayout.Controls.Add(_playersList, 0, 1);
        rightLayout.Controls.Add(lblChat, 0, 2);
        rightLayout.Controls.Add(chatPanel, 0, 3);
        rightLayout.Controls.Add(lblFaceUp, 0, 4);
        rightLayout.Controls.Add(_faceUpPanel, 0, 5);
        rightLayout.Controls.Add(actionPanel, 0, 6);
        rightLayout.Controls.Add(_lblStatus, 0, 7);
        rightLayout.Controls.Add(lblTickets, 0, 8);
        rightLayout.Controls.Add(_ticketsList, 0, 9);
        rightPanel.Controls.Add(rightLayout);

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
            BackColor = Color.FromArgb(236, 230, 206) // Nền bản đồ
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
            _client.MessageReceived += OnClientMessageReceived;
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
            _client.MessageReceived -= OnClientMessageReceived;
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

        // Đầu ván: ai còn vé chờ chọn (người thật) thì hỏi người đó, không phụ thuộc đang tới lượt ai
        Player? pendingPlayer = gs.IsSetupPhase
            ? gs.Players.Where((p, i) => p.PendingTickets.Count > 0 && (!_isBotMode || i == 0)).FirstOrDefault()
            : (activePlayer.PendingTickets.Count > 0 && !(_isBotMode && curIdx > 0) ? activePlayer : null);

        var viewerPlayer = _isBotMode ? gs.Players[0] : (pendingPlayer ?? activePlayer);
        bool activeIsBot = _isBotMode && curIdx > 0;
        bool canAct = !gs.IsSetupPhase && !gs.IsGameEnded() && !activeIsBot;

        _lblTurnInfo.Text = gs.IsGameEnded()
            ? "TRẬN ĐẤU ĐÃ KẾT THÚC!"
            : gs.IsSetupPhase
                ? $"Giai đoạn chuẩn bị: {GetOfflinePlayerName(pendingPlayer != null ? gs.Players.IndexOf(pendingPlayer) : curIdx)} chọn Vé nhiệm vụ ban đầu!"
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
            _playersList.Items.Add(new PlayerRow(
                GetOfflinePlayerName(i), p.TrainColor, p.RouteScore, p.RemainingTrains,
                p.HandCards.Count, p.MatchPlayerId == gs.CurrentPlayerId));
        }

        _ticketsList.Items.Clear();
        foreach (var t in viewerPlayer.DestinationTickets)
        {
            bool done = Scoring.IsConnected(gs, viewerPlayer, t.CityACode, t.CityBCode);
            _ticketsList.Items.Add($"{(done ? "[Hoàn thành]" : "[Chưa hoàn thành]")} {t.CityACode} ↔ {t.CityBCode} (+{t.Points})");
        }

        RenderFaceUpCards(gs.FaceUpCards, canAct);
        RenderHandCards(viewerPlayer.HandCards);
        _mapCanvas.Invalidate();

        if (pendingPlayer != null && !_ticketDialogShowing)
        {
            var chooser = pendingPlayer;
            PromptSelectTickets(chooser.PendingTickets, isInitial: gs.IsSetupPhase, codes =>
            {
                var res = TicketRules.KeepTickets(gs, chooser.MatchPlayerId, codes);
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
                _playersList.Items.Add(new PlayerRow(name, color, score, trains, handCnt, pid == curTurnId));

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
            _ticketsList.Items.Add($"• {t.CityACode} ↔ {t.CityBCode} (+{t.Points})");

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
    // THẺ NGƯỜI CHƠI (avatar + điểm + toa + bài)
    // =========================================================================

    sealed record PlayerRow(string Name, string ColorKey, int Score, int Trains, int Cards, bool IsTurn);

    static System.Drawing.Drawing2D.GraphicsPath PlayerCardPath(Rectangle r, int rad)
    {
        int d = rad * 2;
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void DrawPlayerRow(object? sender, DrawItemEventArgs e)
    {
        var g = e.Graphics;
        using (var bg = new SolidBrush(_playersList.BackColor))
            g.FillRectangle(bg, e.Bounds);
        if (e.Index < 0 || _playersList.Items[e.Index] is not PlayerRow row) return;

        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        var baseColor = Palette.GetValueOrDefault(row.ColorKey, Color.Gray);
        var fg = baseColor.GetBrightness() > 0.62f ? Color.FromArgb(40, 32, 26) : Color.White;
        var card = Rectangle.Inflate(e.Bounds, -2, -3);

        using var path = PlayerCardPath(card, 8);
        using (var fill = new SolidBrush(baseColor))
            g.FillPath(fill, path);

        // dải tối ở dưới chứa toa / bài / điểm
        var strip = new Rectangle(card.X + 48, card.Bottom - 19, card.Width - 48, 19);
        g.SetClip(path);
        using (var sb = new SolidBrush(Color.FromArgb(80, 0, 0, 0)))
            g.FillRectangle(sb, strip);
        g.ResetClip();

        using (var border = new Pen(row.IsTurn ? Color.Gold : Color.FromArgb(90, 40, 30, 20), row.IsTurn ? 3f : 1.2f))
            g.DrawPath(border, path);

        // avatar tròn giống ở sảnh
        var av = new Rectangle(card.X + 6, card.Y + 4, 38, 38);
        using (var avFill = new SolidBrush(Theme.Forest))
            g.FillEllipse(avFill, av);
        using (var ring = new Pen(Theme.GoldLight, 2.5f))
            g.DrawEllipse(ring, Rectangle.Inflate(av, -1, -1));
        string initial = string.IsNullOrWhiteSpace(row.Name) ? "?" : char.ToUpper(row.Name.Trim()[0]).ToString();
        using (var f = new Font("Segoe UI", 14f, FontStyle.Bold))
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            g.DrawString(initial, f, Brushes.White, av, sf);

        using var fgBrush = new SolidBrush(fg);
        using var left = new StringFormat
        {
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };

        // tên: chỉ vẽ MỘT lần
        using (var f = new Font("Segoe UI", 10.5f, FontStyle.Bold))
            g.DrawString(row.Name, f, fgBrush, new RectangleF(card.X + 50, card.Y + 3, card.Width - 58, 24), left);

        // toa / bài / điểm / lượt
        string stats = $"Toa {row.Trains}   Bài {row.Cards}   Điểm {row.Score}" + (row.IsTurn ? "   ▶ ĐANG ĐI" : "");
        using (var f = new Font("Segoe UI", 8.5f, FontStyle.Bold))
            g.DrawString(stats, f, Brushes.White, new RectangleF(strip.X + 6, strip.Y, strip.Width - 8, strip.Height), left);
    }
    // =========================================================================
    // TRÒ CHUYỆN
    // =========================================================================

    void AppendChat(string name, string text, Color nameColor)
    {
        if (IsDisposed) return;
        _chatLog.SelectionStart = _chatLog.TextLength;
        _chatLog.SelectionLength = 0;
        _chatLog.SelectionColor = nameColor;
        _chatLog.SelectionFont = _chatBold;
        _chatLog.AppendText($"{name}: ");
        _chatLog.SelectionColor = Color.FromArgb(40, 32, 26);
        _chatLog.SelectionFont = _chatLog.Font;
        _chatLog.AppendText(text + Environment.NewLine);
        _chatLog.ScrollToCaret();
    }

    void OnClientMessageReceived(TicketToRide.Shared.Net.Message msg)
    {
        if (IsDisposed || msg.Type != MessageTypes.ChatMessage) return;
        var p = msg.ReadPayload<ChatMessagePayload>();
        if (p == null) return;
        bool mine = p.PlayerId == _client?.PlayerId;
        AppendChat(mine ? "Bạn" : p.Name, p.Text,
            mine ? Color.FromArgb(34, 100, 60) : Color.FromArgb(46, 108, 178));
    }

    async Task SendChatAsync()
    {
        string text = _chatInput.Text.Trim();
        if (text.Length == 0) return;
        _chatInput.Clear();

        if (_isOffline || _client == null)
        {
            AppendChat("Bạn", text, Color.FromArgb(34, 100, 60));
            return;
        }
        try { await _client.SendChatAsync(text); }
        catch (Exception ex) { AppendChat("Hệ thống", $"Không gửi được tin nhắn: {ex.Message}", Color.Firebrick); }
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

    

    static string CardCode(TrainCard c) => c.IsLocomotive ? "LOCOMOTIVE" : (c.ColorCode ?? "GRAY");
    static string CardCaption(string code) => ColorNamesVi.GetValueOrDefault(code, code);
    static Color CardTextColor(string code) => code is "WHITE" or "YELLOW" or "PINK" ? Color.FromArgb(34, 26, 20) : Color.White;

    void RenderFaceUpCards(List<TrainCard> cards, bool canClick)
    {
        _faceUpPanel.SuspendLayout();
        foreach (Control old in _faceUpPanel.Controls) old.Dispose();
        _faceUpPanel.Controls.Clear();
        for (int i = 0; i < cards.Count; i++)
        {
            int idx = i;
            string code = CardCode(cards[i]);
            var card = new CardControl
            {
                Width = 64,
                Height = 92,
                Margin = new Padding(3),
                Caption = CardCaption(code),
                CardColor = Palette.GetValueOrDefault(code, Color.Gray),
                TextColor = CardTextColor(code),
                Enabled = canClick
            };
            card.Click += async (_, _) => { if (card.Enabled) await DrawFaceUpAsync(idx); };
            _faceUpPanel.Controls.Add(card);
        }
        _faceUpPanel.ResumeLayout();
    }

    void RenderHandCards(List<TrainCard> cards)
    {
        var validIds = cards.Select(c => c.CardId).ToHashSet();
        _selectedCardIds.RemoveWhere(id => !validIds.Contains(id));

        _handPanel.SuspendLayout();
        foreach (Control old in _handPanel.Controls) old.Dispose();
        _handPanel.Controls.Clear();
        foreach (var c in cards)
        {
            string code = CardCode(c);
            bool selected = _selectedCardIds.Contains(c.CardId);
            var card = new CardControl
            {
                Width = 74,
                Height = 80,
                Margin = new Padding(4, selected ? 0 : 10, 4, 2),
                Caption = CardCaption(code),
                CardColor = Palette.GetValueOrDefault(code, Color.Gray),
                TextColor = CardTextColor(code),
                Selected = selected
            };
            card.Click += (_, _) =>
            {
                if (!_selectedCardIds.Add(c.CardId)) _selectedCardIds.Remove(c.CardId);
                RenderHandCards(cards);
            };
            _handPanel.Controls.Add(card);
        }
        _handPanel.ResumeLayout();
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

        // Chừa chỗ cho tên thành phố ở rìa và chú giải màu ở đáy
        float padLeft = 55f;
        float padRight = 60f;
        float padTop = 40f;
        float padBottom = 76f;

        float availW = Math.Max(140f, _mapCanvas.Width - padLeft - padRight);
        float availH = Math.Max(140f, _mapCanvas.Height - padTop - padBottom);

        // Tỷ lệ đồng đều để bản đồ không bị méo
        float scale = Math.Min(availW / worldW, availH / worldH);

        float offX = padLeft + (availW - worldW * scale) / 2f;
        float offY = padTop + (availH - worldH * scale) / 2f;
        return (scale, scale, offX, offY, minX, minY, worldW, worldH);
    }

    PointF CityToScreen(City c, (float ScaleX, float ScaleY, float OffX, float OffY, float MinX, float MinY, float WorldW, float WorldH) vp)
        => new(vp.OffX + (c.X - vp.MinX) * vp.ScaleX, vp.OffY + (c.Y - vp.MinY) * vp.ScaleY);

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
            float shift = r.ParallelIndex == 2 ? TwinOffset : -TwinOffset;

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

        

        var cityLookup = _map.Cities.ToDictionary(c => c.CityCode, c => c);
        var doublePairs = BuildDoubleRoutePairs();
        DrawMapBackdrop(g);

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

        // 1. Vẽ các tuyến đường: mỗi toa là một khối chữ nhật, số khối = độ dài tuyến
        foreach (var r in _map.Routes)
        {
            if (!cityLookup.TryGetValue(r.CityACode, out var ca) || !cityLookup.TryGetValue(r.CityBCode, out var cb))
                continue;

            bool hasTwin = doublePairs.Contains(GetRoutePairKey(r));
            var (p1, p2, _) = GetRouteSegment(r, ca, cb, hasTwin, vp);

            string colorKey = string.IsNullOrEmpty(r.ColorCode) ? "GRAY" : r.ColorCode;
            var baseColor = Palette.GetValueOrDefault(colorKey, Color.Gray);
            bool isSelected = r.RouteCode == _selectedRouteCode;
            bool isOwned = routeOwners.TryGetValue(r.RouteCode, out var ownerId) && !string.IsNullOrEmpty(ownerId);
            var ownerColor = isOwned && ownerId != null && playerColors.TryGetValue(ownerId, out var pc) ? pc : Color.DarkRed;

            float dx = p2.X - p1.X;
            float dy = p2.Y - p1.Y;
            float totalLen = MathF.Sqrt(dx * dx + dy * dy);
            if (totalLen < 1f) continue;
            float ux = dx / totalLen, uy = dy / totalLen;
            float nx = -uy, ny = ux;

            // Chừa chỗ cho vòng tròn thành phố ở hai đầu
            float margin = CityRadius + 3f;
            float usable = Math.Max(8f, totalLen - 2f * margin);
            int segs = Math.Max(1, (int)r.RouteLength);
            float pitch = usable / segs;
            float gap = Math.Min(3.5f, pitch * 0.2f);
            float half = RouteThickness / 2f;

            if (isSelected)
            {
                using var glowPen = new Pen(Color.Gold, RouteThickness + 9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(glowPen, p1.X + ux * (margin - 2f), p1.Y + uy * (margin - 2f),
                                    p2.X - ux * (margin - 2f), p2.Y - uy * (margin - 2f));
            }

            using var blockBrush = new SolidBrush(isOwned ? ownerColor : baseColor);
            using var blockPen = new Pen(isOwned ? Color.FromArgb(20, 16, 12) : Color.FromArgb(150, 40, 32, 26), isOwned ? 2.2f : 1.3f);

            for (int i = 0; i < segs; i++)
            {
                float s0 = margin + i * pitch + gap / 2f;
                float s1 = margin + (i + 1) * pitch - gap / 2f;
                var q = new[]
                {
                    new PointF(p1.X + ux * s0 + nx * half, p1.Y + uy * s0 + ny * half),
                    new PointF(p1.X + ux * s1 + nx * half, p1.Y + uy * s1 + ny * half),
                    new PointF(p1.X + ux * s1 - nx * half, p1.Y + uy * s1 - ny * half),
                    new PointF(p1.X + ux * s0 - nx * half, p1.Y + uy * s0 - ny * half)
                };
                g.FillPolygon(blockBrush, q);
                g.DrawPolygon(blockPen, q);

                if (isOwned)
                {
                    // chấm trắng giữa khối: phân biệt tuyến đã chiếm với tuyến cùng màu
                    float cm = (s0 + s1) / 2f;
                    g.FillEllipse(Brushes.White, p1.X + ux * cm - 2.5f, p1.Y + uy * cm - 2.5f, 5f, 5f);
                }
            }
        }

        // 2. Vẽ thành phố (vòng tròn trắng viền đậm) và tên bên dưới
        using var cityFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        using var labelBg = new SolidBrush(Color.FromArgb(215, 240, 234, 214));
        using var cityTextBrush = new SolidBrush(Color.FromArgb(24, 18, 14));
        using var cityOutline = new Pen(Color.FromArgb(30, 24, 20), 2.4f);

        foreach (var c in _map.Cities)
        {
            var pt = CityToScreen(c, vp);
            var circle = new RectangleF(pt.X - CityRadius, pt.Y - CityRadius, CityRadius * 2f, CityRadius * 2f);
            g.FillEllipse(Brushes.White, circle);
            g.DrawEllipse(cityOutline, circle);
        }

        foreach (var c in _map.Cities)
        {
            var pt = CityToScreen(c, vp);
            var textSize = g.MeasureString(c.Name, cityFont);
            float tx = Math.Clamp(pt.X - textSize.Width / 2f, 4f, Math.Max(4f, _mapCanvas.Width - textSize.Width - 4f));
            float ty = Math.Clamp(pt.Y + CityRadius - 1f, 4f, Math.Max(4f, _mapCanvas.Height - textSize.Height - 4f));
            g.FillRectangle(labelBg, tx - 2f, ty, textSize.Width + 4f, textSize.Height);
            g.DrawString(c.Name, cityFont, cityTextBrush, tx, ty);
        }

        DrawLegend(g);
    }
    // Nền bản đồ: khung viền bo góc + biển + vùng đất bo quanh các thành phố
    void DrawMapBackdrop(Graphics g)
    {
        if (_map.Cities.Count < 3) return;

        var frame = new Rectangle(5, 5, _mapCanvas.Width - 11, _mapCanvas.Height - 11);
        if (frame.Width < 80 || frame.Height < 80) return;

        var vp = GetMapViewport();
        using var framePath = PlayerCardPath(frame, 14);

        // biển
        using (var sea = new SolidBrush(Color.FromArgb(196, 223, 229)))
            g.FillPath(sea, framePath);

        // vùng đất = bao lồi của các thành phố, bo tròn bằng nét vẽ dày
        var hull = ConvexHull(_map.Cities.Select(c => CityToScreen(c, vp)).ToList());
        if (hull.Count >= 3)
        {
            g.SetClip(framePath);
            const float landR = 28f, coast = 4f;
            foreach (var (extra, color) in new[]
            {
            (coast, Color.FromArgb(150, 122, 84)),   // bờ biển (đậm, vẽ trước)
            (0f,    Color.FromArgb(245, 237, 212))   // đất liền (kem, vẽ sau)
        })
            {
                using var br = new SolidBrush(color);
                using var pen = new Pen(color, (landR + extra) * 2f)
                {
                    LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
                    StartCap = System.Drawing.Drawing2D.LineCap.Round,
                    EndCap = System.Drawing.Drawing2D.LineCap.Round
                };
                var poly = hull.ToArray();
                g.FillPolygon(br, poly);
                g.DrawPolygon(pen, poly);
            }
            g.ResetClip();
        }

        // khung viền: nét nâu đậm + nét vàng mảnh bên trong
        using (var outer = new Pen(Color.FromArgb(92, 64, 38), 3f))
            g.DrawPath(outer, framePath);
        var inner = Rectangle.Inflate(frame, -5, -5);
        using (var innerPath = PlayerCardPath(inner, 10))
        using (var gold = new Pen(Color.FromArgb(150, 201, 162, 60), 1.2f))
            g.DrawPath(gold, innerPath);
    }

    // Bao lồi (monotone chain)
    static List<PointF> ConvexHull(List<PointF> pts)
    {
        var s = pts.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (s.Count < 3) return s;
        static float Cross(PointF o, PointF a, PointF b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<PointF>();
        foreach (var p in s)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0) lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }
        var upper = new List<PointF>();
        for (int i = s.Count - 1; i >= 0; i--)
        {
            var p = s[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0) upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }
        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    // Chú giải màu tuyến ở góc dưới bản đồ
    void DrawLegend(Graphics g)
    {
        string[] keys = ["RED", "BLUE", "GREEN", "YELLOW", "BLACK", "WHITE", "ORANGE", "PINK", "GRAY"];
        using var font = new Font("Segoe UI", 9f, FontStyle.Bold);
        using var textBrush = new SolidBrush(Color.FromArgb(24, 18, 14));
        using var pen = new Pen(Color.FromArgb(120, 40, 32, 26), 1.2f);

        float x = 16f;
        float y = _mapCanvas.Height - 30f;
        foreach (var k in keys)
        {
            string name = ColorNamesVi.GetValueOrDefault(k, k);
            using var br = new SolidBrush(Palette.GetValueOrDefault(k, Color.Gray));
            g.FillRectangle(br, x, y, 22f, 16f);
            g.DrawRectangle(pen, x, y, 22f, 16f);
            var sz = g.MeasureString(name, font);
            g.DrawString(name, font, textBrush, x + 26f, y + (16f - sz.Height) / 2f);
            x += 26f + sz.Width + 14f;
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
    /// Lá bài tự vẽ: chữ luôn nằm gọn trong lá bài, không bao giờ bị cắt ngang một từ.
    sealed class CardControl : Control
    {
        bool _hover, _pressed;
        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Color CardColor { get; set; } = Color.Gray;

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Color TextColor { get; set; } = Color.White;

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string Caption { get; set; } = "";

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int? Count { get; set; }

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Selected { get; set; }

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool IsDeck { get; set; }

        public CardControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable | ControlStyles.StandardClick, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _pressed = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

        static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float d = radius * 2f;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static Color Mix(Color c, Color with, float t) => Color.FromArgb(c.A,
            (int)(c.R + (with.R - c.R) * t), (int)(c.G + (with.G - c.G) * t), (int)(c.B + (with.B - c.B) * t));

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            if (Parent != null) g.Clear(Parent.BackColor);
            if (Width < 12 || Height < 12) return;

            var fill = CardColor;
            if (!Enabled) fill = Mix(fill, Color.FromArgb(214, 206, 192), 0.55f);
            else if (_pressed) fill = Mix(fill, Color.Black, 0.18f);
            else if (_hover) fill = Mix(fill, Color.White, 0.14f);

            var body = new RectangleF(2.5f, 2.5f, Width - 6f, Height - 6f);
            using var path = RoundRect(body, 9f);
            using (var shadow = RoundRect(new RectangleF(body.X + 1.5f, body.Y + 2.5f, body.Width, body.Height), 9f))
            using (var sb = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                g.FillPath(sb, shadow);
            using (var fb = new SolidBrush(fill))
                g.FillPath(fb, path);

            var textColor = Enabled ? TextColor : Mix(TextColor, Color.Gray, 0.5f);

            if (IsDeck)
            {
                var inner = RectangleF.Inflate(body, -6f, -6f);
                using var ip = RoundRect(inner, 6f);
                using var innerPen = new Pen(Color.FromArgb(Enabled ? 150 : 70, 255, 255, 255), 1.5f);
                g.DrawPath(innerPen, ip);
            }

            var borderColor = Selected ? Color.Gold : Color.FromArgb(Enabled ? 90 : 60, 40, 30, 20);
            using (var bp = new Pen(borderColor, Selected ? 3.5f : 1.5f))
                g.DrawPath(bp, path);

            var textArea = RectangleF.Inflate(body, -5f, -4f);
            using var brush = new SolidBrush(textColor);

            if (Count.HasValue)
            {
                var top = new RectangleF(textArea.X, textArea.Y + 4f, textArea.Width, textArea.Height * 0.42f);
                DrawFitted(g, Caption, brush, top, 10.5f, 7f);
                var bottom = new RectangleF(textArea.X, textArea.Y + textArea.Height * 0.42f, textArea.Width, textArea.Height * 0.58f);
                DrawFitted(g, Count.Value.ToString(), brush, bottom, 24f, 12f);
            }
            else
            {
                DrawFitted(g, Caption, brush, textArea, IsDeck ? 14f : 10f, 6.5f);
            }

            if (Selected)
            {
                float cx = body.Right - 14f, cy = body.Y + 12f;
                using var back = new SolidBrush(Color.Gold);
                g.FillEllipse(back, cx - 8f, cy - 8f, 16f, 16f);
                using var tick = new Pen(Color.FromArgb(60, 40, 0), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLines(tick, new[] { new PointF(cx - 4f, cy), new PointF(cx - 1f, cy + 3.5f), new PointF(cx + 4.5f, cy - 3.5f) });
            }
        }

        // Thử 1 dòng và thu nhỏ dần; vẫn tràn thì tách 2 dòng ở khoảng trắng. Không bao giờ ngắt giữa từ.
        void DrawFitted(Graphics g, string text, Brush brush, RectangleF area, float maxPt, float minPt)
        {
            if (string.IsNullOrEmpty(text)) return;
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip
            };
            string single = text.Replace("\n", " ");
            string? two = single.Contains(' ') ? single.Replace(' ', '\n') : null;
            float readable = Math.Max(minPt, Math.Min(maxPt, 8.5f));

            for (float pt = maxPt; pt >= readable; pt -= 0.5f)
            {
                using var f = new Font("Segoe UI", pt, FontStyle.Bold);
                var sz = g.MeasureString(single, f, PointF.Empty, sf);
                if (sz.Width <= area.Width && sz.Height <= area.Height) { g.DrawString(single, f, brush, area, sf); return; }
            }
            if (two != null)
                for (float pt = maxPt; pt >= minPt; pt -= 0.5f)
                {
                    using var f = new Font("Segoe UI", pt, FontStyle.Bold);
                    var sz = g.MeasureString(two, f, PointF.Empty, sf);
                    if (sz.Width <= area.Width && sz.Height <= area.Height) { g.DrawString(two, f, brush, area, sf); return; }
                }
            for (float pt = readable; pt >= minPt; pt -= 0.5f)
            {
                using var f = new Font("Segoe UI", pt, FontStyle.Bold);
                var sz = g.MeasureString(single, f, PointF.Empty, sf);
                if (sz.Width <= area.Width || pt <= minPt) { g.DrawString(single, f, brush, area, sf); return; }
            }
        }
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