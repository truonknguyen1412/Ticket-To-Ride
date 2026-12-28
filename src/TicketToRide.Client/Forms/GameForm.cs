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
    GameSnapshotDto? _onlineSnapshot;
    bool _actionInFlight;

    string? _selectedRouteCode;
    readonly HashSet<Guid> _selectedCardIds = new();
    bool _ticketDialogShowing;
    bool _endedDialogShowing;
    bool _botLoopRunning;
    bool _voluntaryLeftMatch;
    bool _leavingMatch;
    bool _disconnectedClosing;
    bool _sessionReplaced;
    public bool ExitApplicationForReconnect { get; private set; }
    public bool LeftMatchVoluntarily => _voluntaryLeftMatch;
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
    readonly TicketStack _ticketStack;
    float _glowPhase;
    List<TrainCard> _lastFaceUp = new();
    bool _lastCanClick;
    readonly System.Windows.Forms.Timer _glowTimer = new() { Interval = 90 };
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
    // Bảng màu theo bộ thẻ bài
    static readonly Color CreamBg = Color.FromArgb(241, 229, 201); // #F1E5C9 nền lá bài
    static readonly Color PanelBg = Color.FromArgb(232, 219, 188); // nền cột phải
    static readonly Color PaperLight = Color.FromArgb(251, 243, 220); // giấy sáng (ô nhập, vé)
    static readonly Color ForestGreen = Color.FromArgb(36, 89, 75);   // #24594B
    static readonly Color BrownDark = Color.FromArgb(107, 58, 34);   // #6B3A22
    static readonly Color GoldAccent = Color.FromArgb(201, 162, 60);  // #C9A23C
    static readonly Color InkBrown = Color.FromArgb(58, 36, 24);    // chữ
    static readonly Color HandBg = Color.FromArgb(205, 184, 146);     // #CDB892 giấy kraft, không trùng màu lá bài nào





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
        BackColor = CreamBg;

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 48,
            BackColor = ForestGreen,
            Padding = new Padding(12, 6, 12, 6)
        };
        _lblTurnInfo = new Label
        {
            Dock = DockStyle.Left,
            Width = 650,
            ForeColor = CreamBg,
            Font = new Font("Cambria", 12f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Đang khởi tạo bàn cờ..."
        };

        _lblTurnTimer = new Label
        {
            Dock = DockStyle.Left,
            Width = 175,
            BackColor = BrownDark,
            ForeColor = Color.FromArgb(248, 226, 168),
            Font = new Font("Consolas", 12f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            BorderStyle = BorderStyle.None,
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
        _btnLeave.FlatAppearance.BorderColor = GoldAccent;
        _btnLeave.Click += async (_, _) => await LeaveMatchAsync();

        topBar.Controls.Add(_lblTurnTimer);
        topBar.Controls.Add(_lblTurnInfo);
        topBar.Controls.Add(_btnLeave);

        var rightPanel = new Panel
        {
            Dock = DockStyle.Right,
            Width = 380,
            BackColor = PanelBg,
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
            BackColor = PanelBg
        };
        _playersList.DrawItem += DrawPlayerRow;
        _ticketStack = new TicketStack
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            BackColor = PanelBg
        };
        _ticketStack.CurrentChanged += (_, _) => _mapCanvas.Invalidate();
        _faceUpPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            AutoScroll = true,
            BackColor = Color.FromArgb(222, 207, 170)
        };

        var actionPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(0, 6, 0, 0) };
        _faceUpPanel.SizeChanged += (_, _) => { if (_lastFaceUp.Count > 0) RenderFaceUpCards(_lastFaceUp, _lastCanClick); };

        _btnDrawDeck = new CardControl
        {
            Width = 84,
            Height = 118,
            Margin = new Padding(0, 0, 12, 6),
            Face = CardImages.Get("BACK")
        };
        _btnDrawTickets = new CardControl
        {
            Width = 84,
            Height = 118,
            Margin = new Padding(0, 0, 12, 6),
            Caption = "Chồng vé",
            Face = CardImages.Get("TICKET")
        };
        var deckTips = new ToolTip();
        deckTips.SetToolTip(_btnDrawDeck, "Rút bài úp từ chồng rút");
        deckTips.SetToolTip(_btnDrawTickets, "Rút thêm Vé nhiệm vụ");

        _btnClaimRoute = new Button
        {
            Width = 350,
            Height = 38,
            Text = "Chiếm tuyến đã chọn trên bản đồ",
            BackColor = ForestGreen,
            ForeColor = CreamBg,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Cambria", 10.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnClaimRoute.FlatAppearance.BorderColor = GoldAccent;
        _btnClaimRoute.FlatAppearance.BorderSize = 2;

        _btnDrawDeck.Click += async (_, _) => { if (_btnDrawDeck.Enabled) await DrawFromDeckAsync(); };
        _btnDrawTickets.Click += async (_, _) => { if (_btnDrawTickets.Enabled) await DrawTicketsAsync(); };
        _btnClaimRoute.Click += async (_, _) => await ClaimSelectedRouteAsync();

        actionPanel.Controls.Add(_btnDrawDeck);
        actionPanel.Controls.Add(_btnDrawTickets);
        actionPanel.Controls.Add(_btnClaimRoute);
        actionPanel.SizeChanged += (_, _) => _btnClaimRoute.Width = Math.Max(200, actionPanel.ClientSize.Width - 6);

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
            BackColor = PaperLight,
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
            MaxLength = Protocol.MaxChatLength,
            BackColor = PaperLight,
        };
        var btnChatSend = new Button
        {
            Text = "Gửi",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            BackColor = ForestGreen,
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
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 104f));   // 3 khung chat
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));    // 4 tiêu đề thẻ mở
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 128f));   // 5 thẻ mở
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 176f));   // 6 2 lá bài + nút chiếm tuyến
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));    // 7 mẹo
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));    // 8 tiêu đề vé
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 150f));   // 9 chồng vé nhiệm vụ
        rightLayout.Controls.Add(lblPlayers, 0, 0);
        rightLayout.Controls.Add(_playersList, 0, 1);
        rightLayout.Controls.Add(lblChat, 0, 2);
        rightLayout.Controls.Add(chatPanel, 0, 3);
        rightLayout.Controls.Add(lblFaceUp, 0, 4);
        rightLayout.Controls.Add(_faceUpPanel, 0, 5);
        rightLayout.Controls.Add(actionPanel, 0, 6);
        rightLayout.Controls.Add(_lblStatus, 0, 7);
        rightLayout.Controls.Add(lblTickets, 0, 8);
        rightLayout.Controls.Add(_ticketStack, 0, 9);
        foreach (Control c in rightLayout.Controls)
            if (c is Label l && l != _lblStatus)
            {
                l.Font = new Font("Cambria", 10f, FontStyle.Bold);
                l.ForeColor = BrownDark;
            }
        _lblStatus.ForeColor = InkBrown;
        rightPanel.Controls.Add(rightLayout);

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 146,
            BackColor = HandBg,
            Padding = new Padding(10, 6, 10, 6)
        };
        var lblHand = new Label
        {
            Text = "BÀI TRÊN TAY CỦA BẠN (Bấm chọn/bỏ chọn thẻ để chiếm tuyến)",
            Dock = DockStyle.Top,
            Height = 22,
            ForeColor = InkBrown,
            Font = new Font("Cambria", 10f, FontStyle.Bold)
        };
        _handPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = HandBg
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

        var goldLine = new Panel { Dock = DockStyle.Top, Height = 3, BackColor = GoldAccent };

        Controls.Add(_mapCanvas);
        Controls.Add(bottomPanel);
        Controls.Add(rightPanel);
        Controls.Add(goldLine);   // phải thêm TRƯỚC topBar thì vạch mới nằm ngay dưới thanh
        Controls.Add(topBar);
        void AdjustRightPanelWidth()
        {
            if (ClientSize.Height < 300 || _map.Cities.Count == 0) return;
            float wx = Math.Max(1f, _map.Cities.Max(c => c.X) - _map.Cities.Min(c => c.X));
            float wy = Math.Max(1f, _map.Cities.Max(c => c.Y) - _map.Cities.Min(c => c.Y));
            int mapH = ClientSize.Height - topBar.Height - 3 - bottomPanel.Height;
            // chiều ngang bản đồ cần = chiều cao khả dụng x tỉ lệ + lề nhãn (115) + lề biển (80)
            int wantMapW = (int)((mapH - 116) * (wx / wy)) + 115 + 80;
            rightPanel.Width = Math.Clamp(ClientSize.Width - wantMapW, 380, 580);
        }
        Resize += (_, _) => AdjustRightPanelWidth();
        Shown += (_, _) => AdjustRightPanelWidth();
        _glowTimer.Tick += OnGlowTick;
        _glowTimer.Start();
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

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_leavingMatch && !_sessionReplaced && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            return;
        }

        if (e.CloseReason == CloseReason.UserClosing && !_endedDialogShowing && !_voluntaryLeftMatch && !_disconnectedClosing)
        {
            if (_isOffline)
            {
                if (_offlineState != null && !_offlineState.IsGameEnded())
                {
                    bool leaveOffline = GameDialogs.Confirm(this, "Thoát ván offline",
    "Bạn có chắc muốn thoát ván đấu offline này và quay về sảnh?",
    "Thoát về sảnh", "Ở lại bàn cờ", danger: true);
                    if (!leaveOffline)
                    {
                        e.Cancel = true;
                        return;
                    }
                }
            }
            else
            {
                var choice = GameDialogs.Choose(this, "Đang trong trận đấu",
    "Trận đấu trực tuyến vẫn đang diễn ra!\n\n" +
    "• Thoát tạm thời: thoát ứng dụng nhưng giữ chỗ 60 giây, tự nối lại trận khi mở lại app.\n" +
    "• Rời trận hẳn: chấp nhận xử thua và quay về sảnh.\n" +
    "• Ở lại bàn cờ: tiếp tục chơi.",
    "Thoát tạm thời", "Rời trận hẳn", "Ở lại bàn cờ");

                if (choice == DialogResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }

                if (choice == DialogResult.Yes)
                {
                    ExitApplicationForReconnect = true;
                }
                else if (choice == DialogResult.No)
                {
                    _voluntaryLeftMatch = true;
                    if (_client != null)
                    {
                        e.Cancel = true;
                        _ = FinishLeaveAndCloseAsync();
                        return;
                    }
                }
            }
        }

        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _backdropCache?.Dispose();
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

        _ticketStack.SetTickets(viewerPlayer.DestinationTickets.Select(t =>
        MakeTicketItem(t, Scoring.IsConnected(gs, viewerPlayer, t.CityACode, t.CityBCode))));

        RenderFaceUpCards(gs.FaceUpCards, canAct);
        RenderHandCards(viewerPlayer.HandCards);
        _mapCanvas.Invalidate();

        if (pendingPlayer != null && !_ticketDialogShowing)
        {
            var chooser = pendingPlayer;
            PromptSelectTickets(chooser.PendingTickets, isInitial: gs.IsSetupPhase, codes =>
            {
                var res = TicketRules.KeepTickets(gs, chooser.MatchPlayerId, codes);
                if (!res.Ok) GameDialogs.Alert(this, "Lỗi chọn vé", res.Message);
                RefreshOfflineUi();
            });
            return;
        }

        if (gs.IsGameEnded() && !_endedDialogShowing)
        {
            _endedDialogShowing = true;
            _turnCountdownTimer.Stop();
            var results = GameFlow.GetResults(gs) ?? [];
            ShowResults(results.Select(r =>
            {
                int pIdx = gs.Players.FindIndex(x => x.MatchPlayerId == r.MatchPlayerId);
                string name = pIdx >= 0 ? GetOfflinePlayerName(pIdx) : "Người chơi";
                return new GameDialogs.ResultRow(
                    r.Place, name, r.Total, r.RouteScore, r.TicketBonus, r.TicketPenalty,
                    r.LongestRouteBonus, false, r.MatchPlayerId == _offlineHumanId);
            }).ToList(), "Ván chơi offline đã kết thúc.");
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
        if (_voluntaryLeftMatch || _sessionReplaced || IsDisposed) return;
        if (InvokeRequired)
        {
            var clone = snap.Clone();
            BeginInvoke(() => OnOnlineSnapshotReceived(clone));
            return;
        }

        var dto = snap.Deserialize<GameSnapshotDto>(Json.Options);
        if (dto == null || dto.Players == null) return;
        _onlineSnapshot = dto;
        string myId = _client?.PlayerId ?? "";
        string curTurnId = dto.CurrentTurnPlayerId ?? "";
        bool isSetup = dto.IsSetupPhase;
        int turnNum = dto.TurnNumber;
        int drawn = dto.CardsDrawnThisTurn;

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

        foreach (var p in dto.Players)
        {
            _playersList.Items.Add(new PlayerRow(
                p.Name, p.TrainColor, p.RouteScore, p.RemainingTrains, p.HandCount, p.PlayerId == curTurnId));

            if (p.PlayerId == myId)
            {
                myHand = p.HandCards ?? [];
                myTickets = p.DestinationTickets ?? [];
                myPending = p.PendingTickets ?? [];
            }
        }

        _ticketStack.SetTickets(myTickets.Select(t => MakeTicketItem(t, false)));

        var faceUp = dto.FaceUpCards ?? [];

        RenderFaceUpCards(faceUp, myTurn);
        RenderHandCards(myHand);
        _mapCanvas.Invalidate();

        if (myPending.Count > 0 && !_ticketDialogShowing && _client != null)
        {
            PromptSelectTickets(myPending, isInitial: isSetup, async codes =>
            {
                if (_voluntaryLeftMatch || _sessionReplaced || IsDisposed) return;
                try { await _client.KeepTicketsAsync(codes); }
                catch (Exception ex)
                {
                    if (!_voluntaryLeftMatch && !_sessionReplaced && !IsDisposed)
                        GameDialogs.Alert(this, "Lỗi chọn vé", ex.Message);
                }
            });
        }
    }

    void OnOnlineGameEnded(JsonElement? payload)
    {
        if (_voluntaryLeftMatch || _sessionReplaced) return;
        if (_endedDialogShowing || IsDisposed) return;
        if (InvokeRequired)
        {
            JsonElement? copy = payload?.Clone();
            BeginInvoke(() => OnOnlineGameEnded(copy));
            return;
        }

        _endedDialogShowing = true;
        _turnCountdownTimer.Stop();
        string summary = "Trận đấu đã kết thúc! Hệ thống đã lưu điểm vào hồ sơ.";
        GameEndedPayload? ended = null;
        try
        {
            if (payload is JsonElement el && el.ValueKind == JsonValueKind.Object)
                ended = el.Deserialize<GameEndedPayload>(Json.Options);
        }
        catch (JsonException) { }

        string myId = _client?.PlayerId ?? "";
        var viewRows = (ended?.Results ?? new List<ResultRowDto>())
            .Select(r => new GameDialogs.ResultRow(
                r.Place, r.Name, r.Total, r.RouteScore, r.TicketBonus, r.TicketPenalty,
                r.LongestRouteBonus, r.Forfeited, r.PlayerId == myId))
            .ToList();
        ShowResults(viewRows, summary);
    }

    void OnOnlineDisconnected(string reason)
    {
        if (_voluntaryLeftMatch || _sessionReplaced || IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnOnlineDisconnected(reason));
            return;
        }

        _disconnectedClosing = true;
        _turnCountdownTimer.Stop();
        GameDialogs.Alert(this, "Mất kết nối", $"Mất kết nối tới Server: {reason}");
        Close();
    }
    /// <summary>Phủ màn hình tổng kết lên toàn bộ cửa sổ (không dùng hộp thoại nhỏ).</summary>
    void ShowResults(List<GameDialogs.ResultRow> rows, string subtitle)
    {
        _turnCountdownTimer.Stop();
        _glowTimer.Stop();
        var view = new GameDialogs.ResultsView(rows, subtitle, Close)
        {
            Bounds = ClientRectangle,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        Controls.Add(view);
        view.BringToFront();
        view.Focus();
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
    // Mỗi vé nhiệm vụ = một tấm vé nhỏ: tròn trạng thái + tuyến + thẻ "Hoàn thành / Chưa hoàn thành"

    TicketStack.Item MakeTicketItem(DestinationTicket t, bool done)
    {
        string Name(string code) => _map.Cities.FirstOrDefault(c => c.CityCode == code)?.Name ?? code;
        return new TicketStack.Item(Name(t.CityACode), Name(t.CityBCode), t.CityACode, t.CityBCode, t.Points, done);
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
        if (IsDisposed) return;
        if (msg.Type != MessageTypes.ChatMessage && msg.Type != MessageTypes.Error) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnClientMessageReceived(msg));
            return;
        }

        if (msg.Type == MessageTypes.Error)
        {
            var err = msg.ReadPayload<ErrorPayload>();
            if (err?.Code == ErrorCodes.SessionReplaced)
            {
                _disconnectedClosing = true;
                _sessionReplaced = true;
                _turnCountdownTimer.Stop();
                _glowTimer.Stop();
                Close();
            }
            return;
        }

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
    /// <summary>Gửi một lệnh online; chặn gửi lệnh mới khi lệnh trước chưa có phản hồi.</summary>
    async Task SendOnlineActionAsync(Func<Task> send)
    {
        if (_actionInFlight) return;
        _actionInFlight = true;
        try { await send(); }
        catch (ServerErrorException ex) { _lblStatus.Text = $"Server từ chối: {ex.Message}"; }
        catch (TimeoutException) { _lblStatus.Text = "Server không phản hồi, hãy thử lại."; }
        catch (Exception ex) { _lblStatus.Text = ex.Message; }
        finally { _actionInFlight = false; }
    }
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
                await SendOnlineActionAsync(() => _client.DrawDeckCardAsync());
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
                await SendOnlineActionAsync(() => _client.DrawFaceUpCardAsync(index));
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
                await SendOnlineActionAsync(() => _client.DrawTicketsAsync());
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
                var routeCode = _selectedRouteCode;
                await SendOnlineActionAsync(async () =>
                {
                    await _client.ClaimRouteAsync(routeCode, chosen);
                    _selectedCardIds.Clear();
                    _selectedRouteCode = null;
                    _lblStatus.Text = "Đã chiếm tuyến.";
                });
            }
        }
        catch (Exception ex) { _lblStatus.Text = ex.Message; }
    }

    async Task LeaveMatchAsync()
    {
        if (_leavingMatch || _voluntaryLeftMatch) return;
        if (!GameDialogs.Confirm(this, "Rời trận đấu",
            "Bạn có chắc muốn rời khỏi trận đấu này?\nRời giữa ván sẽ được tính là bỏ cuộc.",
            "Rời trận", "Ở lại bàn cờ", danger: true))
            return;

        _voluntaryLeftMatch = true;
        await FinishLeaveAndCloseAsync();
    }

    async Task FinishLeaveAndCloseAsync()
    {
        if (_leavingMatch || IsDisposed) return;
        _leavingMatch = true;
        _btnLeave.Enabled = false;
        _turnCountdownTimer.Stop();
        _glowTimer.Stop();
        _lblStatus.Text = "Đang rời trận...";

        try
        {
            if (!_isOffline && _client != null)
            {
                try
                {
                    var leaveTask = _client.LeaveRoomAsync();
                    _ = leaveTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    await leaveTask.WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch { }
            }
        }
        finally
        {
            _leavingMatch = false;
        }

        if (!IsDisposed)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }

    // =========================================================================
    // VẼ THẺ BÀI & BẢN ĐỒ VIỆT NAM HÌNH CHỮ S
    // =========================================================================



    static string CardCode(TrainCard c) => c.IsLocomotive ? "LOCOMOTIVE" : (c.ColorCode ?? "GRAY");
    static string CardCaption(string code) => ColorNamesVi.GetValueOrDefault(code, code);
    static Color CardTextColor(string code) => code is "WHITE" or "YELLOW" or "PINK" ? Color.FromArgb(34, 26, 20) : Color.White;

    void RenderFaceUpCards(List<TrainCard> cards, bool canClick)
    {
        _lastFaceUp = cards;
        _lastCanClick = canClick;
        int cardW = Math.Clamp((_faceUpPanel.ClientSize.Width - 5 * 8) / 5, 60, 92);
        int cardH = Math.Min(cardW * 7 / 5, 122);
        _faceUpPanel.SuspendLayout();
        foreach (Control old in _faceUpPanel.Controls) old.Dispose();
        _faceUpPanel.Controls.Clear();
        for (int i = 0; i < cards.Count; i++)
        {
            int idx = i;
            string code = CardCode(cards[i]);
            var card = new CardControl
            {
                Width = cardW,
                Height = cardH,
                Margin = new Padding(4),
                Caption = CardCaption(code),
                CardColor = Palette.GetValueOrDefault(code, Color.Gray),
                TextColor = CardTextColor(code),
                Face = CardImages.Get(code),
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
                Width = 72,
                Height = 101,
                Margin = new Padding(3, selected ? 0 : 10, 3, 2),
                Caption = CardCaption(code),
                CardColor = Palette.GetValueOrDefault(code, Color.Gray),
                TextColor = CardTextColor(code),
                Face = CardImages.Get(code),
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
        float padTop = 66f;
        float padBottom = 80f;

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
        else if (_onlineSnapshot is GameSnapshotDto snap)
        {
            foreach (var p in snap.Players ?? [])
                playerColors[p.PlayerId] = Palette.GetValueOrDefault(p.TrainColor ?? "RED", Color.DarkRed);

            foreach (var r in snap.Routes ?? [])
                routeOwners[r.RouteCode] = r.OwnerPlayerId;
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
            using var blockPen = new Pen(isOwned ? InkBrown : BrownDark, isOwned ? 2.4f : 1.8f) { LineJoin = LineJoin.Round };
            using var rimPen = new Pen(Color.FromArgb(isOwned ? 130 : 105, 255, 255, 255), 1.2f) { LineJoin = LineJoin.Round };
            using var shadowBrush = new SolidBrush(Color.FromArgb(45, 60, 35, 20));
            const float inset = 2.6f;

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
                g.TranslateTransform(1.5f, 2f);
                g.FillPolygon(shadowBrush, q);
                g.ResetTransform();
                g.FillPolygon(blockBrush, q);
                g.DrawPolygon(blockPen, q);
                if (s1 - s0 > inset * 3f)
                {
                    var qi = new[]
                    {
                        new PointF(p1.X + ux * (s0 + inset) + nx * (half - inset), p1.Y + uy * (s0 + inset) + ny * (half - inset)),
                        new PointF(p1.X + ux * (s1 - inset) + nx * (half - inset), p1.Y + uy * (s1 - inset) + ny * (half - inset)),
                        new PointF(p1.X + ux * (s1 - inset) - nx * (half - inset), p1.Y + uy * (s1 - inset) - ny * (half - inset)),
                        new PointF(p1.X + ux * (s0 + inset) - nx * (half - inset), p1.Y + uy * (s0 + inset) - ny * (half - inset))
                    };
                    g.DrawPolygon(rimPen, qi);
                }

                if (isOwned)
                {
                    // chấm trắng giữa khối: phân biệt tuyến đã chiếm với tuyến cùng màu
                    float cm = (s0 + s1) / 2f;
                    g.FillEllipse(Brushes.White, p1.X + ux * cm - 2.5f, p1.Y + uy * cm - 2.5f, 5f, 5f);
                }
            }
        }

        // 2. Thành phố kiểu con dấu + nhãn giấy
        using var cityFont = new Font("Cambria", 9.5f, FontStyle.Bold);
        using var labelBg = new SolidBrush(PaperLight);
        using var labelPen = new Pen(BrownDark, 1.5f);
        using var cityTextBrush = new SolidBrush(InkBrown);
        using var ringPen = new Pen(BrownDark, 2.6f);
        using var goldBrush = new SolidBrush(GoldAccent);
        using var paperBrush = new SolidBrush(PaperLight);
        using var darkBrush = new SolidBrush(BrownDark);

        foreach (var c in _map.Cities)
        {
            var pt = CityToScreen(c, vp);
            float ro = CityRadius + 3f;
            g.FillEllipse(goldBrush, pt.X - ro, pt.Y - ro, ro * 2f, ro * 2f);
            var circle = new RectangleF(pt.X - CityRadius, pt.Y - CityRadius, CityRadius * 2f, CityRadius * 2f);
            g.FillEllipse(paperBrush, circle);
            g.DrawEllipse(ringPen, circle);
            float ri = CityRadius - 5.5f;
            g.FillEllipse(darkBrush, pt.X - ri, pt.Y - ri, ri * 2f, ri * 2f);
            g.FillEllipse(goldBrush, pt.X - 2.6f, pt.Y - 2.6f, 5.2f, 5.2f);
        }

        foreach (var c in _map.Cities)
        {
            var pt = CityToScreen(c, vp);
            var textSize = g.MeasureString(c.Name, cityFont);
            float tx = Math.Clamp(pt.X - textSize.Width / 2f, 10f, Math.Max(10f, _mapCanvas.Width - textSize.Width - 10f));
            float ty = Math.Clamp(pt.Y + CityRadius + 4f, 4f, Math.Max(4f, _mapCanvas.Height - textSize.Height - 8f));
            var box = Rectangle.Round(new RectangleF(tx - 4f, ty, textSize.Width + 8f, textSize.Height));
            using var lp = PlayerCardPath(box, 5);
            g.FillPath(labelBg, lp);
            g.DrawPath(labelPen, lp);
            g.DrawString(c.Name, cityFont, cityTextBrush, tx, ty);
        }
        var activeTicket = _ticketStack.Current;
        if (activeTicket != null)
            foreach (var code in new[] { activeTicket.CodeA, activeTicket.CodeB })
                if (cityLookup.TryGetValue(code, out var glowCity))
                    DrawCityGlow(g, CityToScreen(glowCity, vp));
        DrawLegend(g);
    }
    // Nền bản đồ được vẽ 1 lần vào bitmap rồi dùng lại, chỉ vẽ lại khi đổi kích thước cửa sổ
    Bitmap? _backdropCache;
    Size _backdropCacheSize;

    void DrawMapBackdrop(Graphics g)
    {
        var size = _mapCanvas.ClientSize;
        if (_map.Cities.Count < 3 || size.Width < 300 || size.Height < 260) return;

        if (_backdropCache == null || _backdropCacheSize != size)
        {
            _backdropCache?.Dispose();
            _backdropCache = BuildBackdrop(size);
            _backdropCacheSize = size;
        }
        g.DrawImageUnscaled(_backdropCache, 0, 0);
    }

    Bitmap BuildBackdrop(Size size)
    {
        var bmp = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(_mapCanvas.BackColor);

        var frame = new Rectangle(5, 5, size.Width - 11, size.Height - 11);
        var vp = GetMapViewport();
        using var framePath = PlayerCardPath(frame, 14);

        // 1. biển + sóng
        using (var sea = new SolidBrush(Color.FromArgb(190, 214, 208)))
            g.FillPath(sea, framePath);
        g.SetClip(framePath);
        using (var wave = new Pen(Color.FromArgb(80, 110, 150, 150), 1.3f))
        {
            int row = 0;
            for (int y = frame.Top + 18; y < frame.Bottom - 8; y += 26, row++)
                for (int x = frame.Left + 10 + (row % 2) * 30; x < frame.Right - 30; x += 60)
                    g.DrawArc(wave, x, y, 30, 10, 200, 140);
        }

        // 2. đất liền: bao lồi các thành phố, bo tròn, có nước nông + bờ + bóng + vân giấy
        var hull = ConvexHull(_map.Cities.Select(c => CityToScreen(c, vp)).ToList());
        if (hull.Count >= 3)
        {
            const float landR = 34f, coast = 4f;
            var poly = hull.ToArray();

            void Layer(Color color, float extra, float dy)
            {
                using var br = new SolidBrush(color);
                using var pen = new Pen(color, (landR + extra) * 2f)
                {
                    LineJoin = LineJoin.Round,
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                var pts = dy == 0f ? poly : poly.Select(p => new PointF(p.X, p.Y + dy)).ToArray();
                g.FillPolygon(br, pts);
                g.DrawPolygon(pen, pts);
            }

            Layer(Color.FromArgb(205, 226, 218), coast + 11f, 0f);   // nước nông
            Layer(Color.FromArgb(60, 70, 90, 80), coast, 4f);        // bóng đổ
            Layer(Color.FromArgb(150, 122, 84), coast, 0f);          // bờ biển
            Layer(CreamBg, 0f, 0f);                                  // đất liền

            // vân giấy: chỉ rắc trong vùng đất
            using var fillPath = new GraphicsPath();
            fillPath.AddPolygon(poly);
            using var band = new GraphicsPath();
            band.AddPolygon(poly);
            using (var wp = new Pen(Color.Black, landR * 2f) { LineJoin = LineJoin.Round })
                band.Widen(wp);
            using var landRegion = new Region(fillPath);
            landRegion.Union(band);
            g.SetClip(landRegion, CombineMode.Intersect);

            var rnd = new Random(11);
            using var fleck = new SolidBrush(Color.FromArgb(26, 120, 85, 45));
            using var light = new SolidBrush(Color.FromArgb(40, 255, 255, 245));
            float minX = poly.Min(p => p.X) - landR, maxX = poly.Max(p => p.X) + landR;
            float minY = poly.Min(p => p.Y) - landR, maxY = poly.Max(p => p.Y) + landR;
            int n = (int)((maxX - minX) * (maxY - minY) / 380f);
            for (int i = 0; i < n; i++)
            {
                float x = minX + (float)rnd.NextDouble() * (maxX - minX);
                float y = minY + (float)rnd.NextDouble() * (maxY - minY);
                float s = 1f + (float)rnd.NextDouble() * 1.6f;
                g.FillEllipse(i % 3 == 0 ? light : fleck, x, y, s, s);
            }
            g.SetClip(framePath);
        }
        g.ResetClip();

        // 3. khung đôi nâu + vàng, đinh tán ở 4 góc
        using (var outer = new Pen(BrownDark, 4f))
            g.DrawPath(outer, framePath);
        using (var innerPath = PlayerCardPath(Rectangle.Inflate(frame, -6, -6), 10))
        using (var gold = new Pen(GoldAccent, 1.8f))
            g.DrawPath(gold, innerPath);
        using (var innerPath2 = PlayerCardPath(Rectangle.Inflate(frame, -10, -10), 7))
        using (var thin = new Pen(Color.FromArgb(160, BrownDark), 1f))
            g.DrawPath(thin, innerPath2);

        using (var rivetBrush = new SolidBrush(GoldAccent))
        using (var rivetPen = new Pen(BrownDark, 1.5f))
            foreach (var (rx, ry) in new[]
            {
                (frame.Left + 13, frame.Top + 13), (frame.Right - 13, frame.Top + 13),
                (frame.Left + 13, frame.Bottom - 13), (frame.Right - 13, frame.Bottom - 13)
            })
            {
                g.FillEllipse(rivetBrush, rx - 4.5f, ry - 4.5f, 9f, 9f);
                g.DrawEllipse(rivetPen, rx - 4.5f, ry - 4.5f, 9f, 9f);
            }

        // 4. bảng tên
        using var bannerFont = new Font("Cambria", 12.5f, FontStyle.Bold);
        const string title = "VIỆT NAM  ·  ĐƯỜNG SẮT";
        var ts = g.MeasureString(title, bannerFont);
        var banner = new Rectangle((int)(size.Width / 2f - ts.Width / 2f - 22f), frame.Top + 11, (int)ts.Width + 44, 30);
        using (var bp = PlayerCardPath(banner, 8))
        using (var bb = new SolidBrush(BrownDark))
        using (var bg = new Pen(GoldAccent, 2f))
        {
            g.FillPath(bb, bp);
            g.DrawPath(bg, bp);
        }
        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        using (var tb = new SolidBrush(CreamBg))
            g.DrawString(title, bannerFont, tb, banner, sf);

        // 5. la bàn (chỉ vẽ khi cửa sổ đủ rộng)
        if (size.Width >= 760)
        {
            float cx = frame.Right - 58f, cy = frame.Top + 64f, R = 30f;
            using (var ring = new Pen(BrownDark, 1.6f))
                g.DrawEllipse(ring, cx - R - 7f, cy - R - 7f, (R + 7f) * 2f, (R + 7f) * 2f);
            for (int a = 0; a < 4; a++)
            {
                double th = (a * 90 - 90) * Math.PI / 180.0;
                double l = th - Math.PI / 2, r = th + Math.PI / 2;
                var pts = new[]
                {
                    new PointF(cx + (float)Math.Cos(th) * R, cy + (float)Math.Sin(th) * R),
                    new PointF(cx + (float)Math.Cos(r) * 6f, cy + (float)Math.Sin(r) * 6f),
                    new PointF(cx, cy),
                    new PointF(cx + (float)Math.Cos(l) * 6f, cy + (float)Math.Sin(l) * 6f)
                };
                using var fb = new SolidBrush(a % 2 == 0 ? BrownDark : GoldAccent);
                using var op = new Pen(InkBrown, 1f);
                g.FillPolygon(fb, pts);
                g.DrawPolygon(op, pts);
            }
            using var nf = new Font("Cambria", 9f, FontStyle.Bold);
            using var nb = new SolidBrush(BrownDark);
            using var nsf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("B", nf, nb, cx, cy - R - 17f, nsf);
        }

        return bmp;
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

    // Chú giải màu tuyến: dải giấy bo góc ở đáy bản đồ
    void DrawLegend(Graphics g)
    {
        string[] keys = ["RED", "BLUE", "GREEN", "YELLOW", "BLACK", "WHITE", "ORANGE", "PINK", "GRAY"];
        using var font = new Font("Cambria", 9f, FontStyle.Bold);
        using var textBrush = new SolidBrush(InkBrown);
        using var pen = new Pen(BrownDark, 1.4f) { LineJoin = LineJoin.Round };

        const float sw = 22f, sh = 14f, pad = 12f, bh = 26f;
        var names = keys.Select(k => ColorNamesVi.GetValueOrDefault(k, k)).ToArray();
        var widths = names.Select(n => g.MeasureString(n, font).Width).ToArray();

        float total = pad * 2f;
        for (int i = 0; i < keys.Length; i++)
            total += sw + 4f + widths[i] + (i < keys.Length - 1 ? 14f : 0f);

        var strip = new Rectangle(16, (int)(_mapCanvas.Height - bh - 14f), (int)total, (int)bh);
        using (var sp = PlayerCardPath(strip, 8))
        using (var bg = new SolidBrush(Color.FromArgb(235, PaperLight)))
        using (var bp = new Pen(BrownDark, 1.6f))
        {
            g.FillPath(bg, sp);
            g.DrawPath(bp, sp);
        }

        float x = strip.X + pad;
        float y = strip.Y + (bh - sh) / 2f;
        for (int i = 0; i < keys.Length; i++)
        {
            using var br = new SolidBrush(Palette.GetValueOrDefault(keys[i], Color.Gray));
            g.FillRectangle(br, x, y, sw, sh);
            g.DrawRectangle(pen, x, y, sw, sh);
            var sz = g.MeasureString(names[i], font);
            g.DrawString(names[i], font, textBrush, x + sw + 4f, y + (sh - sz.Height) / 2f);
            x += sw + 4f + widths[i] + 14f;
        }
    }
    // Nhấp nháy nhẹ hai thành phố của vé đang xem (chỉ vẽ lại vùng quanh hai chấm)
    void OnGlowTick(object? sender, EventArgs e)
    {
        _glowPhase += 0.35f;
        var cur = _ticketStack.Current;
        if (cur == null || _map.Cities.Count == 0) return;
        var vp = GetMapViewport();
        foreach (var code in new[] { cur.CodeA, cur.CodeB })
        {
            var c = _map.Cities.FirstOrDefault(x => x.CityCode == code);
            if (c == null) continue;
            var p = CityToScreen(c, vp);
            _mapCanvas.Invalidate(new Rectangle((int)p.X - 40, (int)p.Y - 40, 80, 80));
        }
    }

    void DrawCityGlow(Graphics g, PointF p)
    {
        float t = (float)(0.5 + 0.5 * Math.Sin(_glowPhase));
        float r1 = CityRadius + 6f + 8f * t;
        using (var halo = new SolidBrush(Color.FromArgb((int)(130 - 70 * t), 255, 214, 74)))
            g.FillEllipse(halo, p.X - r1, p.Y - r1, r1 * 2f, r1 * 2f);
        float r2 = CityRadius + 3f;
        using (var ring = new Pen(Color.FromArgb(200, 140, 0), 3.5f))
            g.DrawEllipse(ring, p.X - r2, p.Y - r2, r2 * 2f, r2 * 2f);
        using (var core = new SolidBrush(Color.FromArgb(255, 205, 40)))
            g.FillEllipse(core, p.X - 5.5f, p.Y - 5.5f, 11f, 11f);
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
        if (_voluntaryLeftMatch || _sessionReplaced || IsDisposed) return;
        _ticketDialogShowing = true;
        string CityName(string code) => _map.Cities.FirstOrDefault(c => c.CityCode == code)?.Name ?? code;

        var chosenCodes = GameDialogs.PickTickets(this, pending, CityName, isInitial);
        if (chosenCodes.Count == 0) chosenCodes.Add(pending[0].TicketCode);

        _ticketDialogShowing = false;
        onConfirm(chosenCodes);
    }
    // Kho ảnh thẻ: nạp một lần, dùng lại cho mọi lá bài
    static class CardImages
    {
        static readonly Dictionary<string, Image?> _cache = new(StringComparer.OrdinalIgnoreCase);

        // code: RED, BLUE, GREEN, YELLOW, BLACK, WHITE, ORANGE, PINK, LOCOMOTIVE, BACK, TICKET
        public static Image? Get(string code)
        {
            if (_cache.TryGetValue(code, out var img)) return img;
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Cards", $"card_{code.ToLowerInvariant()}.png");
                img = File.Exists(path) ? Image.FromFile(path) : null;
            }
            catch { img = null; }
            _cache[code] = img;
            return img;
        }
    }
    // Chồng vé nhiệm vụ: lá trên cùng hiện đủ, các lá sau lấp ló bên phải; bấm để lật sang lá kế tiếp
    sealed class TicketStack : Control
    {
        public sealed record Item(string CityA, string CityB, string CodeA, string CodeB, int Points, bool Done);

        readonly List<Item> _items = new();
        public event EventHandler? CurrentChanged;

        [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public Item? Current => _items.Count > 0 ? _items[0] : null;

        public TicketStack()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.StandardClick, true);
            Cursor = Cursors.Hand;
        }

        public void SetTickets(IEnumerable<Item> tickets)
        {
            var list = tickets.ToList();
            var cur = Current;
            if (cur != null)
            {
                // giữ nguyên lá đang xem và thứ tự xoay hiện tại
                int i = list.FindIndex(t => t.CodeA == cur.CodeA && t.CodeB == cur.CodeB);
                if (i > 0) list = list.Skip(i).Concat(list.Take(i)).ToList();
            }
            bool changed = cur == null || list.Count == 0 || list[0].CodeA != cur.CodeA || list[0].CodeB != cur.CodeB;
            _items.Clear();
            _items.AddRange(list);
            Invalidate();
            if (changed) CurrentChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e)
        {
            if (_items.Count > 1)
            {
                // lá trên cùng xuống dưới cùng, lá phía sau lên trước
                var first = _items[0];
                _items.RemoveAt(0);
                _items.Add(first);
                Invalidate();
                CurrentChanged?.Invoke(this, EventArgs.Empty);
            }
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            if (Parent != null) g.Clear(Parent.BackColor);

            if (_items.Count == 0)
            {
                TextRenderer.DrawText(g, "Chưa có vé nhiệm vụ", Font, ClientRectangle, Color.FromArgb(130, 96, 70),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            int ch = Height - 8;
            int cw = (int)(ch * 5f / 7f);
            const int step = 20;
            int behind = Math.Min(_items.Count - 1, 4);

            for (int i = behind; i >= 0; i--)
                DrawTicket(g, _items[i], new Rectangle(4 + i * step, 4, cw, ch), i == 0);

            // thông tin bên phải chồng vé
            int tx = 4 + behind * step + cw + 14;
            int tw = Width - tx - 6;
            if (tw < 70) return;

            var cur = _items[0];
            int y = 6;
            void Line(string text, Font f, Color c, int gap = 4)
            {
                var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
                var size = TextRenderer.MeasureText(g, text, f, new Size(tw, 0), flags);
                TextRenderer.DrawText(g, text, f, new Rectangle(tx, y, tw, size.Height), c, flags);
                y += size.Height + gap;
            }

            using (var f1 = new Font("Cambria", 11f, FontStyle.Bold))
                Line($"Vé {1}/{_items.Count}", f1, BrownDark);
            using (var f2 = new Font("Cambria", 10f, FontStyle.Bold))
                Line($"{cur.CityA} ↔ {cur.CityB}", f2, InkBrown);
            using (var f3 = new Font("Cambria", 9.5f, cur.Done ? FontStyle.Bold : FontStyle.Italic))
                Line(cur.Done ? "Hoàn thành" : "Chưa hoàn thành", f3, cur.Done ? ForestGreen : Color.FromArgb(130, 96, 70));
            if (_items.Count > 1)
                using (var f4 = new Font("Cambria", 8.5f, FontStyle.Italic))
                    Line("Bấm vào lá vé để xem vé tiếp theo", f4, Color.FromArgb(110, 84, 62));
        }

        static void DrawTicket(Graphics g, Item t, Rectangle r, bool top)
        {
            using (var shadow = PlayerCardPath(new Rectangle(r.X + 2, r.Y + 3, r.Width, r.Height), 9))
            using (var sb = new SolidBrush(Color.FromArgb(50, 0, 0, 0)))
                g.FillPath(sb, shadow);

            using (var body = PlayerCardPath(r, 9))
            using (var bb = new SolidBrush(BrownDark))
                g.FillPath(bb, body);

            var inner = Rectangle.Inflate(r, -4, -4);
            using (var ip = PlayerCardPath(inner, 6))
            using (var ib = new SolidBrush(top ? PaperLight : Color.FromArgb(226, 212, 178)))
                g.FillPath(ib, ip);

            if (!top) return;

            var frame = Rectangle.Inflate(inner, -4, -4);
            using (var fp = PlayerCardPath(frame, 4))
            using (var gp = new Pen(GoldAccent, 1.2f))
                g.DrawPath(gp, fp);

            float cx = r.X + r.Width / 2f;

            // điểm của vé (số to ở giữa)
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var ink = new SolidBrush(BrownDark))
            {
                using (var pf = new Font("Cambria", Math.Max(13f, r.Width * 0.21f), FontStyle.Bold))
                    g.DrawString(t.Points.ToString(), pf, ink,
                        new RectangleF(frame.X + 20, frame.Y + 8, frame.Width - 40, frame.Height * 0.32f), sf);
                using (var lf = new Font("Cambria", 7f, FontStyle.Bold))
                    g.DrawString("ĐIỂM", lf, ink,
                        new RectangleF(frame.X + 20, frame.Y + 8 + frame.Height * 0.30f, frame.Width - 40, 14), sf);
            }

            // tuyến đường thu nhỏ giữa hai chấm
            float my = frame.Y + frame.Height * 0.66f;
            var p1 = new PointF(cx - frame.Width * 0.18f, my + 14);
            var p2 = new PointF(cx + frame.Width * 0.18f, my - 14);
            using (var lp = new Pen(BrownDark, 2f) { DashStyle = DashStyle.Dash })
                g.DrawLine(lp, p1, p2);
            foreach (var p in new[] { p1, p2 })
            {
                g.FillEllipse(Brushes.White, p.X - 4.5f, p.Y - 4.5f, 9f, 9f);
                using var op = new Pen(BrownDark, 1.8f);
                g.DrawEllipse(op, p.X - 4.5f, p.Y - 4.5f, 9f, 9f);
            }

            // tên hai thành phố viết dọc hai bên lá bài
            DrawVertical(g, t.CityA, new PointF(frame.X + 10, r.Y + r.Height / 2f), -90f, frame.Height - 12);
            DrawVertical(g, t.CityB, new PointF(frame.Right - 10, r.Y + r.Height / 2f), 90f, frame.Height - 12);

            // dấu hoàn thành
            if (t.Done)
            {
                float bx = frame.Right - 22, by = frame.Y + 16;
                using (var gb = new SolidBrush(ForestGreen))
                    g.FillEllipse(gb, bx - 9, by - 9, 18, 18);
                using var tick = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLines(tick, new[] { new PointF(bx - 4.5f, by), new PointF(bx - 1f, by + 3.5f), new PointF(bx + 4.5f, by - 3.5f) });
            }
        }

        static void DrawVertical(Graphics g, string text, PointF center, float angle, float maxLen)
        {
            var state = g.Save();
            g.TranslateTransform(center.X, center.Y);
            g.RotateTransform(angle);

            Font? f = null;
            for (float size = 9f; size >= 6f; size -= 0.5f)
            {
                f?.Dispose();
                f = new Font("Cambria", size, FontStyle.Bold);
                if (g.MeasureString(text, f).Width <= maxLen) break;
            }
            using (f)
            using (var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter
            })
            using (var br = new SolidBrush(InkBrown))
                g.DrawString(text, f!, br, new RectangleF(-maxLen / 2f, -9f, maxLen, 18f), sf);

            g.Restore(state);
        }
    }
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
        public Image? Face { get; set; }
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
            if (Face != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                var dest = new Rectangle(1, 1, Width - 3, Height - 3);

                // bóng đổ nhẹ
                using (var shadow = RoundRect(new RectangleF(dest.X + 1.5f, dest.Y + 2.5f, dest.Width, dest.Height), 8f))
                using (var sb = new SolidBrush(Color.FromArgb(45, 0, 0, 0)))
                    g.FillPath(sb, shadow);

                float lift = _pressed ? 1.5f : 0f;
                var rect = new Rectangle(dest.X, dest.Y + (int)lift, dest.Width, dest.Height);
                if (Enabled)
                    g.DrawImage(Face, rect);
                else
                {
                    // thẻ không bấm được: làm mờ nhẹ
                    using var ia = new System.Drawing.Imaging.ImageAttributes();
                    var cm = new System.Drawing.Imaging.ColorMatrix { Matrix33 = 0.55f };
                    ia.SetColorMatrix(cm);
                    g.DrawImage(Face, rect, 0, 0, Face.Width, Face.Height, GraphicsUnit.Pixel, ia);
                }

                if (_hover && Enabled)
                    using (var hp = RoundRect(new RectangleF(rect.X, rect.Y, rect.Width, rect.Height), 8f))
                    using (var hover = new Pen(Color.FromArgb(200, 255, 255, 255), 2f))
                        g.DrawPath(hover, hp);

                if (Selected)
                {
                    using var sp = RoundRect(new RectangleF(rect.X + 1, rect.Y + 1, rect.Width - 2, rect.Height - 2), 8f);
                    using var gold = new Pen(Color.Gold, 4f);
                    g.DrawPath(gold, sp);
                }
                return;
            }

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