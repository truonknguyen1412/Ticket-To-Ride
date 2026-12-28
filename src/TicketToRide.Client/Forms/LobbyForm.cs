using TicketToRide.Client.Controls;
using TicketToRide.Client.Services;
using TicketToRide.Client.Utils;
using TicketToRide.ClientCore;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;
using NetMessage = TicketToRide.Shared.Net.Message;

namespace TicketToRide.Client.Forms;

public partial class LobbyForm : Form
{
    private readonly FirebaseAuthService _firebaseAuth = new();
    private GameClient? _client;
    private readonly ToolTip _tip = new();

    // Bảng màu Ticket to Ride Vietnam
    private readonly Color _bgCream = Theme.Cream;
    private readonly Color _paper = Theme.Paper;
    private readonly Color _paperDark = Theme.PaperDark;
    private readonly Color _navy = Theme.Navy;
    private readonly Color _red = Theme.Red;
    private readonly Color _gold = Theme.Gold;
    private readonly Color _goldLight = Theme.GoldLight;
    private readonly Color _forestGreen = Color.ForestGreen;

    // Header label để cập nhật điểm Rank
    private Label _lblRank = null!;

    // Khu vực ngoài phòng (Tạo / Tham gia phòng)
    private Panel _entryPanel = null!;
    private Button _btnCreateRoom = null!;
    private TextBox _txtRoomCode = null!;
    private Button _btnJoinRoom = null!;

    // Khu vực trong phòng chờ
    private Panel _roomPanel = null!;
    private RichTextBox _roomChatLog = null!;
    private RichTextBox _friendChatLog = null!;
    private TextBox _friendChatInput = null!;
    private Label _lblFriendChatTitle = null!;
    private Panel _friendChatPanel = null!;
    private ListBox _friendSuggest = null!;
    private List<string> _friendNames = new();
    private Panel _toast = null!;
    private Label _toastTitle = null!;
    private Label _toastBody = null!;
    private readonly System.Windows.Forms.Timer _toastTimer = new() { Interval = 15 };
    private const int ToastY = 12;      // vị trí dừng của thông báo (tính từ mép trên)
    private int _toastDir;              // 1 = đang trượt xuống, 0 = đứng yên, -1 = đang rút lên
    private int _toastHold;             // số nhịp còn lại để đứng yên (khoảng 3 giây)
    private string _toastFrom = "";
    private TextBox _roomChatInput = null!;
    private Label _lblRoomCodeValue = null!;
    private Button _btnCopyCode = null!;
    private Label _lblRoomHint = null!;
    private ListView _lvMembers = null!;
    private Button _btnReady = null!;
    private Button _btnStartGame = null!;
    private Button _btnLeaveRoom = null!;
    private Button _btnInvite = null!;
    private Button _btnFriends = null!;
    private FriendsForm? _friendsForm;

    // Thanh trạng thái, timer & nút nối lại
    private Label _lblStatus = null!;
    private Panel _footerPanel = null!;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 4000 };
    private readonly System.Windows.Forms.Timer _matchTimer = new() { Interval = 1000 };
    private Button _btnReconnect = null!;

    // Trạng thái phòng & ghép trận
    private string? _currentRoomCode;
    private readonly string? _initialRoomCode;
    private readonly string? _initialRoomStatus;
    private bool _isReady;
    private bool _isReadyCheckRoom;
    private int _readyCheckRemaining;
    private bool _isSearchingMatch;
    private bool _searchIsRanked = true;
    private int _queuedCount = 1;
    private int _neededPlayers = Protocol.MinPlayers;
    private int _matchElapsedSeconds;
    private bool _kickedByOtherDevice;
    private string? _kickedMessage;
    private bool _voluntaryLogout;
    private bool _isClosingForKick;
    private bool _gameFormOpened;
    private bool _initialGameLaunched;
    private DateTime _suppressAutoOpenUntilUtc;

    // Trạng thái tab / chế độ
    private Panel _onlineStage = null!;
    private Panel _offlineStage = null!;
    private Button _tabOnline = null!;
    private Button _tabOffline = null!;
    private Panel _cardRanked = null!;
    private Panel _cardCasual = null!;
    private Button _btnFindMatch = null!;
    private Label _lblFindHint = null!;
    private bool _isOnlineTab = true;
    private bool _isRanked = true;

    private Panel _cardBot = null!;
    private Panel _cardLocal = null!;
    private Button[] _playerCountButtons = null!;
    private bool _isBotMode = true;
    private int _offlinePlayers = 2;

    public bool WasKickedByOtherDevice => _kickedByOtherDevice;
    public string? KickedMessage => _kickedMessage;

    public LobbyForm(string? activeRoomCode = null, string? activeRoomStatus = null)
    {
        _initialRoomCode = activeRoomCode;
        _initialRoomStatus = activeRoomStatus;

        InitializeComponent();
        SetupCustomUi();
        Theme.FixTextRendering(this);

        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            if (!_btnReconnect.Visible && !_isSearchingMatch && !_isReadyCheckRoom)
                _footerPanel.Visible = false;
        };

        _matchTimer.Tick += (_, _) =>
        {
            if (!_isSearchingMatch)
            {
                _matchTimer.Stop();
                return;
            }
            _matchElapsedSeconds++;
            RenderMatchSearchingText();
        };

        BindClientEvents();
        ApplyInitialRoomState();

        Shown += async (_, _) =>
        {
            await RefreshRankHeaderAsync();
            if (!_initialGameLaunched &&
                !string.IsNullOrWhiteSpace(_initialRoomCode) &&
                string.Equals(_initialRoomStatus, WireStatus.InGame, StringComparison.OrdinalIgnoreCase) &&
                !_gameFormOpened &&
                !_kickedByOtherDevice)
            {
                _initialGameLaunched = true;
                OpenOnlineGameBoard();
            }
        };
    }

    private void ApplyInitialRoomState()
    {
        if (!string.IsNullOrWhiteSpace(_initialRoomCode))
        {
            _currentRoomCode = _initialRoomCode;
            _isReadyCheckRoom = false;
            ShowRoomView(_initialRoomCode);
            if (string.Equals(_initialRoomStatus, WireStatus.InGame, StringComparison.OrdinalIgnoreCase))
            {
                _lblRoomHint.Text = "Đang khôi phục tiến trình ván đấu...";
                SetStatus($"Đã kế thừa phòng {_initialRoomCode} (đang trong trận). Đang đồng bộ trạng thái...", false);
            }
            else
            {
                _lblRoomHint.Text = "Đã khôi phục phòng chờ...";
                SetStatus($"Đã kế thừa phòng chờ {_initialRoomCode}.", false);
            }
        }
        else
        {
            ShowEntryView();
        }
    }

    private void ApplyLeaveButtonVisibility()
    {
        bool hideLeave = !string.IsNullOrEmpty(_currentRoomCode) && _isReadyCheckRoom;
        _btnLeaveRoom.Visible = !hideLeave;
        _btnLeaveRoom.Enabled = !hideLeave;
    }

    private void SetupCustomUi()
    {
        Text = "Ticket to Ride Vietnam - Sảnh Chờ";
        Size = new Size(1280, 820);
        MinimumSize = new Size(1000, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = _bgCream;
        Font = new Font("Segoe UI", 10F);

        Color gold = Color.FromArgb(232, 187, 55);
        Color cream = Color.FromArgb(245, 235, 211);
        Color navy = Color.FromArgb(27, 45, 69);

        // ================= HEADER =================
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 142,
            BackColor = navy,
            Padding = new Padding(36, 12, 36, 10)
        };

        var headerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent
        };
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58F));
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42F));

        var titlePanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };

        var lblGameTitle = new Label
        {
            Text = "TICKET TO RIDE VIỆT NAM",
            Font = Theme.Title(25F),
            ForeColor = Color.White,
            Dock = DockStyle.Top,
            Height = 62,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };

        var colorStrip = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 34,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 2, 0, 0)
        };

        Color[] trainColors =
        {
            Color.FromArgb(190, 54, 48),
            Color.FromArgb(48, 105, 166),
            Color.FromArgb(43, 119, 82),
            Color.FromArgb(232, 187, 55),
            Color.FromArgb(53, 39, 29),
            Color.FromArgb(255, 250, 238),
            Color.FromArgb(224, 119, 43),
            Color.FromArgb(204, 133, 164)
        };

        foreach (Color trainColor in trainColors)
        {
            colorStrip.Controls.Add(new Panel
            {
                Size = new Size(55, 25),
                BackColor = trainColor,
                Margin = new Padding(0, 0, 12, 0),
                BorderStyle = BorderStyle.FixedSingle
            });
        }

        titlePanel.Controls.Add(colorStrip);
        titlePanel.Controls.Add(lblGameTitle);

        var userPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent
        };
        userPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        userPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74F));
        userPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160F));

        string username = SessionManager.DisplayName ?? SessionManager.Client?.PlayerName ?? "Người chơi";

        var userInfoLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 14, 8, 10)
        };
        userInfoLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
        userInfoLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var lblUsername = new Label
        {
            Text = username,
            Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            ForeColor = Color.White,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true
        };

        _lblRank = new Label
        {
            Text = "Hạng: Chưa xếp hạng",
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = gold,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopRight
        };

        userInfoLayout.Controls.Add(lblUsername, 0, 0);
        userInfoLayout.Controls.Add(_lblRank, 0, 1);

        var avatar = new CircleAvatar
        {
            Initial = username,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0)
        };
        _tip.SetToolTip(avatar, "Hồ sơ, lịch sử trận đấu, hạng và uy tín");
        avatar.Click += (_, _) => OpenProfile();

        var btnLogout = new Button
        {
            Text = "Đăng xuất",
            BackColor = navy,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 11F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            Cursor = Cursors.Hand,
            Margin = new Padding(8, 26, 4, 26)
        };
        btnLogout.FlatAppearance.BorderColor = Color.White;
        btnLogout.FlatAppearance.BorderSize = 2;
        btnLogout.Click += async (_, _) => await HandleLogoutAsync(btnLogout);

        userPanel.Controls.Add(userInfoLayout, 0, 0);
        userPanel.Controls.Add(avatar, 1, 0);
        userPanel.Controls.Add(btnLogout, 2, 0);

        headerLayout.Controls.Add(titlePanel, 0, 0);
        headerLayout.Controls.Add(userPanel, 1, 0);

        var headerAccent = new Panel { Dock = DockStyle.Bottom, Height = 5, BackColor = gold };

        headerPanel.Controls.Add(headerLayout);
        headerPanel.Controls.Add(headerAccent);

        // ================= FOOTER =================
        var footerPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 54,
            BackColor = navy,
            Padding = new Padding(28, 6, 28, 6)
        };

        _lblStatus = new Label
        {
            Text = "",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10F),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };

        _btnReconnect = new Button
        {
            Text = "Kết nối lại",
            BackColor = gold,
            ForeColor = navy,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Dock = DockStyle.Right,
            Width = 120,
            Visible = false,
            Cursor = Cursors.Hand
        };
        _btnReconnect.FlatAppearance.BorderSize = 0;
        _btnReconnect.Click += async (_, _) => await HandleReconnectAsync();

        footerPanel.Controls.Add(_lblStatus);
        footerPanel.Controls.Add(_btnReconnect);

        // ================= BODY =================
        var bodyWrapper = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(28, 24, 28, 18),
            BackColor = cream
        };

        BuildEntryPanel();
        BuildRoomPanel();

        bodyWrapper.Controls.Add(_entryPanel);
        bodyWrapper.Controls.Add(_roomPanel);

        Controls.Add(bodyWrapper);
        Controls.Add(footerPanel);
        Controls.Add(headerPanel);
        _footerPanel = footerPanel;
        _footerPanel.Visible = false;
    }

    private void OpenProfile()
    {
        using var dlg = new ProfileForm(_client);
        dlg.ShowDialog(this);
        _ = RefreshRankHeaderAsync();
    }

    private async Task RefreshRankHeaderAsync()
    {
        if (IsDisposed || _client == null || string.IsNullOrEmpty(_client.PlayerId)) return;
        try
        {
            var stats = await _client.GetProfileStatsAsync();
            if (IsDisposed) return;
            string tier = RankRules.GetTierName(stats.RankPoints);
            _lblRank.Text = $"Hạng: {tier} ({stats.RankPoints}đ) · Uy tín: {stats.Reputation}%";
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                SetStatus($"Không tải được hồ sơ từ Server: {ex.Message}", true);
        }
    }

    private void BuildEntryPanel()
    {
        _entryPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = _bgCream,
            Padding = new Padding(12)
        };

        var tabBar = new Panel { Dock = DockStyle.Top, Height = 56 };
        _tabOffline = MakeTab("CHƠI OFFLINE", () => SelectTab(false));
        _tabOnline = MakeTab("CHƠI VỚI NGƯỜI", () => SelectTab(true));
        tabBar.Controls.Add(_tabOffline);
        tabBar.Controls.Add(_tabOnline);

        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 104,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent
        };
        bottomBar.RowStyles.Add(new RowStyle(SizeType.Absolute, 72F));
        bottomBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        _btnFindMatch = new Button
        {
            Text = "TÌM TRẬN",
            Size = new Size(380, 56),
            Anchor = AnchorStyles.None
        };
        Theme.StyleButton(_btnFindMatch, Theme.GoldLight, Theme.Ink);
        _btnFindMatch.Font = Theme.Title(18F);
        _btnFindMatch.Click += async (_, _) => await HandleFindOrCancelMatchAsync();

        _lblFindHint = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopCenter,
            Font = Theme.Body(9.5F),
            ForeColor = Theme.Muted
        };

        bottomBar.Controls.Add(_btnFindMatch, 0, 0);
        bottomBar.Controls.Add(_lblFindHint, 0, 1);

        var stageHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 14, 0, 0) };

        _onlineStage = new Panel { Dock = DockStyle.Fill };
        var cols = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 320,
            ColumnCount = 2,
            RowCount = 1
        };
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 68F));
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32F));

        var cards = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1
        };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

        _cardRanked = BuildModeCard(
            "XẾP HẠNG",
            "Đấu rank với người chơi khác. Kết quả trận ảnh hưởng đến điểm hạng và uy tín.",
            "Tính điểm hạng · Tính uy tín",
            () => { _isRanked = true; ApplyModeSelection(); });

        _cardCasual = BuildModeCard(
            "ĐẤU THƯỜNG",
            "Chơi thoải mái cùng bạn bè hoặc người lạ, không áp lực thứ hạng.",
            "Không tính điểm hạng",
            () => { _isRanked = false; ApplyModeSelection(); });

        cards.Controls.Add(_cardRanked, 0, 0);
        cards.Controls.Add(_cardCasual, 1, 0);
        cols.Controls.Add(cards, 0, 0);
        cols.Controls.Add(BuildFriendsPanel(), 1, 0);
        _onlineStage.Controls.Add(cols);

        _offlineStage = BuildOfflineStage();

        stageHost.Controls.Add(_onlineStage);
        stageHost.Controls.Add(_offlineStage);

        _entryPanel.Controls.Add(stageHost);
        _entryPanel.Controls.Add(bottomBar);
        _entryPanel.Controls.Add(tabBar);
        var friendChat = BuildFriendChatPanel();
        _entryPanel.Controls.Add(friendChat);
        _entryPanel.Resize += (_, _) => PlaceFriendChat();
        Shown += (_, _) => PlaceFriendChat();

        ApplyModeSelection();
        SelectTab(true);
    }

    private Panel BuildOfflineStage()
    {
        var stage = new Panel { Dock = DockStyle.Fill, Visible = false };

        var cols = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 320,
            ColumnCount = 2,
            RowCount = 1
        };
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 68F));
        cols.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32F));

        var cards = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1
        };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

        _cardBot = BuildModeCard(
            "CHƠI VỚI MÁY",
            "Đấu với bot ngay trên máy của bạn, không cần kết nối mạng.",
            "Không tính điểm hạng và uy tín",
            () => { _isBotMode = true; ApplyOfflineSelection(); });

        _cardLocal = BuildModeCard(
            "CHUNG MỘT MÁY",
            "Nhiều người luân phiên chơi trên cùng một máy tính.",
            "Không tính điểm hạng",
            () => { _isBotMode = false; ApplyOfflineSelection(); });

        cards.Controls.Add(_cardBot, 0, 0);
        cards.Controls.Add(_cardLocal, 1, 0);
        cols.Controls.Add(cards, 0, 0);
        cols.Controls.Add(BuildOfflineSetupPanel(), 1, 0);
        stage.Controls.Add(cols);

        ApplyOfflineSelection();
        return stage;
    }

    private Panel BuildOfflineSetupPanel()
    {
        var outer = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(8),
            Padding = new Padding(2),
            BackColor = Theme.Ink
        };
        var inner = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Paper,
            Padding = new Padding(18)
        };

        var lblTitle = new Label
        {
            Text = "THIẾT LẬP VÁN CHƠI",
            Dock = DockStyle.Top,
            Height = 40,
            Font = Theme.Title(13F),
            ForeColor = Theme.Ink,
            TextAlign = ContentAlignment.MiddleLeft
        };

        var lblCount = new Label
        {
            Text = "Số người chơi",
            Dock = DockStyle.Top,
            Height = 34,
            Font = Theme.Body(9.5F),
            ForeColor = Theme.Muted,
            TextAlign = ContentAlignment.BottomLeft
        };

        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 48,
            ColumnCount = 3,
            RowCount = 1
        };
        for (int i = 0; i < 3; i++)
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));

        _playerCountButtons = new Button[3];
        for (int i = 0; i < 3; i++)
        {
            int count = i + 2;
            var b = new Button
            {
                Text = count.ToString(),
                Dock = DockStyle.Fill,
                Margin = new Padding(i == 0 ? 0 : 4, 0, i == 2 ? 0 : 4, 0),
                FlatStyle = FlatStyle.Flat,
                Font = Theme.Title(13F),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 2;
            b.FlatAppearance.BorderColor = Theme.Ink;
            b.Click += (_, _) => { _offlinePlayers = count; ApplyOfflineSelection(); };
            _playerCountButtons[i] = b;
            row.Controls.Add(b, i, 0);
        }

        var spacer = new Panel { Dock = DockStyle.Top, Height = 14 };

        var lblNote = new Label
        {
            Text = "Ván chơi offline chạy ngay trên máy này và không đồng bộ lên máy chủ.",
            Dock = DockStyle.Top,
            Height = 70,
            Font = Theme.Body(9.5F),
            ForeColor = Theme.Muted
        };

        inner.Controls.Add(lblNote);
        inner.Controls.Add(spacer);
        inner.Controls.Add(row);
        inner.Controls.Add(lblCount);
        inner.Controls.Add(lblTitle);

        outer.Controls.Add(inner);
        return outer;
    }

    private void ApplyOfflineSelection()
    {
        StyleCard(_cardBot, _isBotMode, Theme.Forest);
        StyleCard(_cardLocal, !_isBotMode, Theme.Navy);

        for (int i = 0; i < _playerCountButtons.Length; i++)
        {
            bool selected = _offlinePlayers == i + 2;
            var b = _playerCountButtons[i];
            b.BackColor = selected ? Theme.Navy : Color.White;
            b.ForeColor = selected ? Theme.GoldLight : Theme.Ink;
            b.FlatAppearance.MouseOverBackColor = b.BackColor;
            b.FlatAppearance.MouseDownBackColor = b.BackColor;
        }
        UpdateHint();
    }

    private Button MakeTab(string text, Action onClick)
    {
        var b = new Button
        {
            Text = text,
            Dock = DockStyle.Left,
            Width = 260,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.Title(12F),
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderSize = 2;
        b.FlatAppearance.BorderColor = Theme.Ink;
        b.Click += (_, _) => onClick();
        return b;
    }

    private static void StyleTab(Button b, bool selected)
    {
        b.BackColor = selected ? Theme.Navy : Theme.PaperDark;
        b.ForeColor = selected ? Theme.GoldLight : Theme.Ink;
        b.FlatAppearance.MouseOverBackColor = b.BackColor;
        b.FlatAppearance.MouseDownBackColor = b.BackColor;
    }

    private void SelectTab(bool online)
    {
        _isOnlineTab = online;
        _onlineStage.Visible = online;
        _offlineStage.Visible = !online;
        StyleTab(_tabOnline, online);
        StyleTab(_tabOffline, !online);
        _btnFindMatch.Text = online ? (_isSearchingMatch ? "HỦY TÌM TRẬN" : "TÌM TRẬN") : "BẮT ĐẦU";
        UpdateHint();
    }

    private void ApplyModeSelection()
    {
        StyleCard(_cardRanked, _isRanked, Theme.Red);
        StyleCard(_cardCasual, !_isRanked, Theme.Forest);
        UpdateHint();
    }

    private void UpdateHint()
    {
        _lblFindHint.Text = _isOnlineTab
            ? (_isRanked ? "Xếp hạng" : "Đấu thường") + " · 2–4 người"
            : $"Chơi offline · {_offlinePlayers} người · không tính điểm hạng";
    }

    private static void StyleCard(Panel outer, bool selected, Color accent)
    {
        var inner = (Panel)outer.Controls[0];
        outer.BackColor = selected ? accent : Theme.Ink;
        outer.Padding = new Padding(selected ? 4 : 2);
        inner.BackColor = selected ? Theme.Paper : Theme.PaperDark;

        var badge = inner.Controls.OfType<Label>().First(l => l.Name == "badge");
        badge.BackColor = accent;
        badge.Visible = selected;
    }

    private Panel BuildModeCard(string title, string desc, string note, Action onSelect)
    {
        var outer = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(8),
            Padding = new Padding(2),
            BackColor = Theme.Ink
        };
        var inner = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.PaperDark,
            Padding = new Padding(20, 0, 20, 12)
        };

        var lblDesc = new Label
        {
            Text = desc,
            Dock = DockStyle.Fill,
            Font = Theme.Body(10.5F),
            ForeColor = Theme.Muted,
            TextAlign = ContentAlignment.TopLeft
        };
        var lblNote = new Label
        {
            Text = note,
            Dock = DockStyle.Bottom,
            Height = 36,
            Font = Theme.Body(9.5F, FontStyle.Bold),
            ForeColor = Theme.Ink,
            TextAlign = ContentAlignment.MiddleLeft
        };
        var lblTitle = new Label
        {
            Text = title,
            Dock = DockStyle.Top,
            Height = 64,
            Font = Theme.Title(18F),
            ForeColor = Theme.Ink,
            TextAlign = ContentAlignment.MiddleLeft
        };
        var badge = new Label
        {
            Name = "badge",
            Text = "ĐANG CHỌN",
            Dock = DockStyle.Top,
            Height = 30,
            Font = Theme.Body(9F, FontStyle.Bold),
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleCenter,
            Visible = false
        };

        inner.Controls.Add(lblDesc);
        inner.Controls.Add(lblNote);
        inner.Controls.Add(lblTitle);
        inner.Controls.Add(badge);
        outer.Controls.Add(inner);

        Hook(outer, onSelect);
        return outer;
    }

    private static void Hook(Control c, Action onSelect)
    {
        c.Cursor = Cursors.Hand;
        c.Click += (_, _) => onSelect();
        foreach (Control child in c.Controls) Hook(child, onSelect);
    }

    private Panel BuildFriendsPanel()
    {
        var outer = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(8),
            Padding = new Padding(2),
            BackColor = Theme.Ink
        };
        var inner = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Paper,
            Padding = new Padding(18)
        };

        var lblTitle = new Label
        {
            Text = "CHƠI VỚI BẠN BÈ",
            Dock = DockStyle.Top,
            Height = 40,
            Font = Theme.Title(13F),
            ForeColor = Theme.Ink,
            TextAlign = ContentAlignment.MiddleLeft
        };

        _btnCreateRoom = new Button { Text = "+ TẠO PHÒNG", Dock = DockStyle.Top, Height = 44 };
        Theme.StyleButton(_btnCreateRoom, Theme.Forest);
        _btnCreateRoom.Click += async (_, _) => await HandleCreateRoomAsync();

        var lblCode = new Label
        {
            Text = "Mã phòng 6 chữ số",
            Dock = DockStyle.Top,
            Height = 34,
            Font = Theme.Body(9.5F),
            ForeColor = Theme.Muted,
            TextAlign = ContentAlignment.BottomLeft
        };

        _txtRoomCode = new TextBox
        {
            Font = new Font("Consolas", 16F, FontStyle.Bold),
            MaxLength = 6,
            TextAlign = HorizontalAlignment.Center,
            Dock = DockStyle.Top,
            PlaceholderText = "000000"
        };
        Theme.StyleTextBox(_txtRoomCode);
        _txtRoomCode.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await HandleJoinRoomAsync();
            }
        };

        _btnJoinRoom = new Button { Text = "VÀO PHÒNG", Dock = DockStyle.Top, Height = 44 };
        Theme.StyleButton(_btnJoinRoom, Theme.Navy);
        _btnJoinRoom.Click += async (_, _) => await HandleJoinRoomAsync();

        var spacer1 = new Panel { Dock = DockStyle.Top, Height = 8 };
        var spacer2 = new Panel { Dock = DockStyle.Top, Height = 8 };

        _btnFriends = new Button { Text = "DANH SÁCH BẠN BÈ", Dock = DockStyle.Bottom, Height = 38 };
        Theme.StyleButton(_btnFriends, Theme.Gold, Theme.Ink);
        _btnFriends.Click += (_, _) => OpenFriends();
        Shown += async (_, _) => await RefreshFriendBadgeAsync();

        inner.Controls.Add(_btnFriends);
        inner.Controls.Add(_btnJoinRoom);
        inner.Controls.Add(spacer2);
        inner.Controls.Add(_txtRoomCode);
        inner.Controls.Add(lblCode);
        inner.Controls.Add(spacer1);
        inner.Controls.Add(_btnCreateRoom);
        inner.Controls.Add(lblTitle);

        outer.Controls.Add(inner);
        return outer;
    }

    private void BuildRoomPanel()
    {
        _roomPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Visible = false,
            BackColor = _bgCream,
            Padding = new Padding(12)
        };

        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 56,
            BackColor = _navy,
            Padding = new Padding(14, 8, 14, 8)
        };

        var lblCodeCaption = new Label
        {
            Text = "MÃ PHÒNG:",
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            ForeColor = _goldLight,
            AutoSize = true,
            Dock = DockStyle.Left,
            TextAlign = ContentAlignment.MiddleLeft
        };

        _lblRoomCodeValue = new Label
        {
            Text = "------",
            Font = new Font("Consolas", 16F, FontStyle.Bold),
            ForeColor = _red,
            AutoSize = true,
            Dock = DockStyle.Left,
            Padding = new Padding(8, 0, 14, 0),
            TextAlign = ContentAlignment.MiddleLeft
        };

        _btnCopyCode = new Button
        {
            Text = "Sao chép mã",
            BackColor = Color.White,
            ForeColor = _navy,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            AutoSize = true,
            Dock = DockStyle.Left,
            Cursor = Cursors.Hand
        };
        _btnCopyCode.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_currentRoomCode))
            {
                Clipboard.SetText(_currentRoomCode);
                SetStatus($"Đã sao chép mã phòng {_currentRoomCode} vào bộ nhớ tạm.", false);
            }
        };

        _lblRoomHint = new Label
        {
            Text = "Đang chờ người chơi...",
            Font = new Font("Segoe UI", 9.5F, FontStyle.Italic),
            ForeColor = _paper,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight
        };

        topBar.Controls.Add(_lblRoomHint);
        topBar.Controls.Add(_btnCopyCode);
        topBar.Controls.Add(_lblRoomCodeValue);
        topBar.Controls.Add(lblCodeCaption);

        _lvMembers = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            Font = new Font("Segoe UI", 10.5F),
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            BackColor = _paper,
            ForeColor = _navy,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _lvMembers.Columns.Add("STT", 60, HorizontalAlignment.Center);
        _lvMembers.Columns.Add("Tên người chơi", 280, HorizontalAlignment.Left);
        _lvMembers.Columns.Add("Vai trò", 150, HorizontalAlignment.Center);
        _lvMembers.Columns.Add("Trạng thái", 180, HorizontalAlignment.Center);
        _lvMembers.Columns.Add("Kết nối", 140, HorizontalAlignment.Center);

        var actionBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            Padding = new Padding(0, 12, 0, 0),
            BackColor = _bgCream,
        };

        _btnLeaveRoom = new Button
        {
            Text = "Rời phòng",
            BackColor = Color.DimGray,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            Width = 130,
            Dock = DockStyle.Left,
            Cursor = Cursors.Hand
        };
        _btnLeaveRoom.FlatAppearance.BorderSize = 0;
        _btnLeaveRoom.Click += async (_, _) => await HandleLeaveRoomAsync();

        _btnStartGame = new Button
        {
            Text = "Bắt đầu ván đấu",
            BackColor = _navy,
            ForeColor = _goldLight,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            Width = 190,
            Dock = DockStyle.Right,
            Visible = false,
            Cursor = Cursors.Hand
        };
        _btnStartGame.FlatAppearance.BorderSize = 0;
        _btnStartGame.Click += async (_, _) => await HandleStartGameAsync();

        _btnReady = new Button
        {
            Text = "Sẵn sàng",
            BackColor = _forestGreen,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            Width = 170,
            Dock = DockStyle.Right,
            Visible = false,
            Cursor = Cursors.Hand
        };
        _btnReady.FlatAppearance.BorderSize = 0;
        _btnReady.Click += async (_, _) => await HandleToggleReadyAsync();

        _btnInvite = new Button { Text = "Mời bạn bè", Width = 170, Dock = DockStyle.Left, Visible = false, Margin = new Padding(10, 0, 0, 0) };
        Theme.StyleButton(_btnInvite, Theme.Gold, Theme.Ink);
        _btnInvite.Click += (_, _) => OpenFriends();

        actionBar.Controls.Add(_btnInvite);     // thêm TRƯỚC để nằm cạnh nút "Rời phòng"
        actionBar.Controls.Add(_btnLeaveRoom);
        actionBar.Controls.Add(_btnStartGame);
        actionBar.Controls.Add(_btnReady);

        _roomPanel.Controls.Add(_lvMembers);

        _roomChatLog = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = _paper,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5F),
            DetectUrls = false,
            HideSelection = false,
            ScrollBars = RichTextBoxScrollBars.Vertical
        };
        _roomChatInput = new TextBox
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 10F),
            MaxLength = Protocol.MaxChatLength,
            PlaceholderText = "Nhập tin nhắn rồi nhấn Enter..."
        };
        var btnRoomChat = new Button
        {
            Text = "Gửi",
            Dock = DockStyle.Right,
            Width = 70,
            BackColor = _forestGreen,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnRoomChat.FlatAppearance.BorderSize = 0;
        var chatInputRow = new Panel { Dock = DockStyle.Bottom, Height = 30 };
        chatInputRow.Controls.Add(_roomChatInput);
        chatInputRow.Controls.Add(btnRoomChat);
        var chatPanel = new Panel { Dock = DockStyle.Bottom, Height = 170, Padding = new Padding(0, 8, 0, 0) };
        chatPanel.Controls.Add(_roomChatLog);
        chatPanel.Controls.Add(chatInputRow);
        btnRoomChat.Click += async (_, _) => await SendRoomChatAsync();
        _roomChatInput.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SendRoomChatAsync();
        };

        _roomPanel.Controls.Add(chatPanel);
        _roomPanel.Controls.Add(actionBar);
        _roomPanel.Controls.Add(topBar);
    }

    // =========================================================================
    // KẾT NỐI SỰ KIỆN MẠNG & MỞ BÀN CỜ GAMEFORM
    // =========================================================================

    private void BindClientEvents()
    {
        _client = SessionManager.Client;
        if (_client == null) return;

        _client.MessageReceived += OnServerMessageReceived;
        _client.Disconnected += OnServerDisconnected;
        _client.RoomUpdated += OnClientRoomUpdated;
        _client.GameSnapshotUpdated += OnClientGameSnapshotUpdated;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        StopMatchSearchUi();
        _statusTimer.Stop();

        // Không tự động gọi LogoutAsync() khi bấm X đóng cửa sổ để giữ ResumeToken cho Auto-Reconnect.
        // Token chỉ bị thu hồi khi người chơi bấm nút "Đăng xuất" (_voluntaryLogout == true).
        if (_client != null)
        {
            _client.MessageReceived -= OnServerMessageReceived;
            _client.Disconnected -= OnServerDisconnected;
            _client.RoomUpdated -= OnClientRoomUpdated;
            _client.GameSnapshotUpdated -= OnClientGameSnapshotUpdated;
        }
        base.OnFormClosing(e);
    }

    private void OnClientRoomUpdated(RoomUpdatedPayload room)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnClientRoomUpdated(room));
            return;
        }

        if (room.Status == WireStatus.InGame && !_gameFormOpened && DateTime.UtcNow < _suppressAutoOpenUntilUtc)
            return;

        ApplyRoomUpdate(room);
        if (room.Status == WireStatus.InGame && !_gameFormOpened && DateTime.UtcNow >= _suppressAutoOpenUntilUtc)
            OpenOnlineGameBoard();
    }

    private void OnClientGameSnapshotUpdated(System.Text.Json.JsonElement _)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnClientGameSnapshotUpdated(_));
            return;
        }

        if (!_gameFormOpened && DateTime.UtcNow >= _suppressAutoOpenUntilUtc)
            OpenOnlineGameBoard();
    }

    private void ClearReadyCheckLine()
    {
        if (_lblStatus.Text.Contains("ghép được phòng", StringComparison.OrdinalIgnoreCase) ||
            _lblStatus.Text.Contains("xác nhận", StringComparison.OrdinalIgnoreCase))
        {
            _lblStatus.Text = "";
            _statusTimer.Stop();
            if (!_isSearchingMatch && !_btnReconnect.Visible)
                _footerPanel.Visible = false;
        }
    }

    private void OpenOnlineGameBoard()
    {
        if (_client == null || _gameFormOpened || IsDisposed) return;
        _gameFormOpened = true;
        _isReadyCheckRoom = false;
        _readyCheckRemaining = 0;
        StopMatchSearchUi();
        ClearReadyCheckLine();
        Hide();
        bool exitForReconnect = false;
        bool leftVoluntarily = false;
        using (var gameForm = new GameForm(_client))
        {
            gameForm.ShowDialog(this);
            exitForReconnect = gameForm.ExitApplicationForReconnect;
            leftVoluntarily = gameForm.LeftMatchVoluntarily;
        }
        _gameFormOpened = false;

        if (leftVoluntarily)
            _suppressAutoOpenUntilUtc = DateTime.UtcNow.AddSeconds(2);

        if (_kickedByOtherDevice)
        {
            if (!IsDisposed && !_isClosingForKick)
            {
                _isClosingForKick = true;
                DialogResult = DialogResult.Abort;
                Close();
            }
            return;
        }

        if (exitForReconnect)
        {
            if (!IsDisposed)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
            return;
        }

        if (!IsDisposed && !_voluntaryLogout)
        {
            Show();
            ShowEntryView();
            _ = RefreshRankHeaderAsync();
        }
    }

    private void OnServerMessageReceived(NetMessage msg)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnServerMessageReceived(msg));
            return;
        }

        switch (msg.Type)
        {
            case MessageTypes.MatchStatus:
                {
                    var st = msg.ReadPayload<MatchStatusPayload>();
                    if (st != null)
                    {
                        _isReadyCheckRoom = false;
                        _readyCheckRemaining = 0;
                        if (_roomPanel.Visible)
                            ShowEntryView();

                        _isSearchingMatch = true;
                        _searchIsRanked = st.IsRanked;
                        _queuedCount = Math.Max(1, st.QueuedCount);
                        _neededPlayers = Math.Max(Protocol.MinPlayers, st.NeededPlayers);
                        _matchElapsedSeconds = Math.Max(0, st.ElapsedSeconds);
                        if (!_matchTimer.Enabled) _matchTimer.Start();
                        if (_isOnlineTab) _btnFindMatch.Text = "HỦY TÌM TRẬN";
                        RenderMatchSearchingText();
                    }
                    break;
                }
            case MessageTypes.MatchFound:
                {
                    var mf = msg.ReadPayload<MatchFoundPayload>();
                    if (mf != null)
                    {
                        _suppressAutoOpenUntilUtc = DateTime.MinValue;
                        StopMatchSearchUi();
                        _isReadyCheckRoom = true;
                        _readyCheckRemaining = Math.Max(0, Protocol.ReadyCheckSeconds);
                        _isReady = false;
                        ShowRoomView(mf.RoomCode);
                        RenderReadyCheckPlayers(mf.Players);
                    }
                    break;
                }
            case MessageTypes.ReadyCheckUpdated:
                {
                    var rc = msg.ReadPayload<ReadyCheckUpdatedPayload>();
                    if (rc != null)
                    {
                        _suppressAutoOpenUntilUtc = DateTime.MinValue;
                        StopMatchSearchUi();
                        _isReadyCheckRoom = true;
                        _readyCheckRemaining = Math.Max(0, rc.RemainingSeconds);
                        ShowRoomView(rc.RoomCode);
                        RenderReadyCheckPlayers(rc.Players);
                    }
                    break;
                }
            case MessageTypes.GameEnded:
                {
                    StopMatchSearchUi();
                    ClearReadyCheckLine();
                    _isReadyCheckRoom = false;
                    _readyCheckRemaining = 0;
                    ShowEntryView();
                    break;
                }
            case MessageTypes.MatchPenalty:
                {
                    var mp = msg.ReadPayload<MatchPenaltyPayload>();
                    StopMatchSearchUi();
                    _isReadyCheckRoom = false;
                    _readyCheckRemaining = 0;
                    ShowEntryView();
                    SetStatus(mp?.Message ?? "Bạn bị phạt do không xác nhận sẵn sàng.", true);
                    break;
                }
            case MessageTypes.FriendChatMessage:
                {
                    var fc = msg.ReadPayload<FriendChatMessagePayload>();
                    if (fc != null && Visible) OnFriendChatReceived(fc);
                    break;
                }
            case MessageTypes.ChatMessage:
                {
                    var cm = msg.ReadPayload<ChatMessagePayload>();
                    if (cm != null && _roomPanel.Visible)
                        AppendRoomChat(cm.PlayerId == _client?.PlayerId ? "Bạn" : cm.Name, cm.Text);
                    break;
                }
            case MessageTypes.FriendUpdate:
                _ = RefreshFriendNamesAsync();
                _ = RefreshFriendBadgeAsync();
                break;
            case MessageTypes.RoomInvite:
                {
                    var inv = msg.ReadPayload<RoomInvitePayload>();
                    if (inv != null) _ = HandleRoomInviteAsync(inv);
                    break;
                }
            case MessageTypes.Error:
                {
                    var err = msg.ReadPayload<ErrorPayload>();
                    if (err != null)
                    {
                        if (err.Code == ErrorCodes.SessionReplaced)
                        {
                            _kickedByOtherDevice = true;
                            _kickedMessage = err.Message;
                            if (!_gameFormOpened && !_isClosingForKick)
                            {
                                _isClosingForKick = true;
                                DialogResult = DialogResult.Abort;
                                Close();
                            }
                            return;
                        }
                        SetStatus(err.Message, true);
                    }
                    break;
                }
        }
    }
    // =========================================================================
    // BẠN BÈ
    // =========================================================================

    private void OpenFriends()
    {
        if (_client == null)
        {
            SetStatus("Chưa kết nối tới máy chủ.", true);
            return;
        }
        if (_friendsForm != null && !_friendsForm.IsDisposed)
        {
            _friendsForm.Activate();
            return;
        }

        _friendsForm = new FriendsForm(_client, () => _roomPanel.Visible && _btnInvite.Visible);
        _friendsForm.FormClosed += (_, _) =>
        {
            _friendsForm = null;
            _ = RefreshFriendBadgeAsync();
        };
        _friendsForm.Show(this);
    }

    private async Task RefreshFriendBadgeAsync()
    {
        if (_client == null || IsDisposed) return;
        try
        {
            var f = await _client.GetFriendsAsync();
            if (IsDisposed) return;
            int n = f.Incoming.Count;
            _btnFriends.Text = n > 0 ? $"DANH SÁCH BẠN BÈ ({n})" : "DANH SÁCH BẠN BÈ";
        }
        catch
        {
            // tài khoản khách hoặc mất kết nối: bỏ qua
        }
    }

    private async Task HandleRoomInviteAsync(RoomInvitePayload inv)
    {
        if (_client == null || !string.IsNullOrEmpty(_currentRoomCode) || _isSearchingMatch) return;

        IWin32Window owner = _friendsForm != null && !_friendsForm.IsDisposed ? _friendsForm : this;
        bool accepted = GameDialogs.Confirm(owner,
    "Lời mời vào phòng",
    $"{inv.FromName} mời bạn vào phòng {inv.RoomCode}.\nBạn có muốn tham gia không?",
    "Tham gia", "Từ chối");
        if (!accepted) return;
        if (!string.IsNullOrEmpty(_currentRoomCode)) return;   // trong lúc chờ trả lời đã vào phòng khác

        try
        {
            _suppressAutoOpenUntilUtc = DateTime.MinValue;
            await _client.JoinRoomAsync(inv.RoomCode);
            _friendsForm?.Close();
            _isReadyCheckRoom = false;
            _readyCheckRemaining = 0;
            _isReady = false;
            ShowRoomView(inv.RoomCode);
            SetStatus($"Đã vào phòng {inv.RoomCode} của {inv.FromName}.", false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
    }
    private void OnServerDisconnected(string reason)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => OnServerDisconnected(reason));
            return;
        }

        if (_voluntaryLogout || _kickedByOtherDevice) return;
        StopMatchSearchUi();
        _isReadyCheckRoom = false;
        _readyCheckRemaining = 0;
        ApplyLeaveButtonVisibility();
        _btnReconnect.Visible = true;
        SetStatus($"Mất kết nối tới server: {reason}", true);
    }

    // =========================================================================
    // XỬ LÝ NÚT BẤM (OFFLINE & ONLINE)
    // =========================================================================

    private async Task HandleFindOrCancelMatchAsync()
    {
        if (!_isOnlineTab)
        {
            Hide();
            try
            {
                using var gameForm = new GameForm(_isBotMode, _offlinePlayers);
                gameForm.ShowDialog(this);
            }
            finally
            {
                if (!IsDisposed)
                    Show();
            }
            return;
        }

        if (_client == null)
        {
            SetStatus("Chưa kết nối tới máy chủ.", true);
            return;
        }

        try
        {
            _btnFindMatch.Enabled = false;
            if (_isSearchingMatch)
            {
                await _client.CancelMatchAsync();
                StopMatchSearchUi();
                SetStatus("Đã hủy tìm trận.", false);
            }
            else
            {
                _suppressAutoOpenUntilUtc = DateTime.MinValue;
                await _client.FindMatchAsync(_isRanked);
                if (!_isReadyCheckRoom && !_gameFormOpened && string.IsNullOrEmpty(_currentRoomCode))
                {
                    if (!_isSearchingMatch)
                    {
                        _queuedCount = 1;
                        _neededPlayers = Protocol.MinPlayers;
                        _matchElapsedSeconds = 0;
                    }
                    _isSearchingMatch = true;
                    _searchIsRanked = _isRanked;
                    if (!_matchTimer.Enabled) _matchTimer.Start();
                    _btnFindMatch.Text = "HỦY TÌM TRẬN";
                    RenderMatchSearchingText();
                }
            }
        }
        catch (Exception ex)
        {
            StopMatchSearchUi();
            if (!IsDisposed) SetStatus(ex.Message, true);
        }
        finally
        {
            if (!IsDisposed) _btnFindMatch.Enabled = true;
        }
    }

    private async Task HandleCreateRoomAsync()
    {
        if (_client == null) return;
        try
        {
            _btnCreateRoom.Enabled = false;
            _suppressAutoOpenUntilUtc = DateTime.MinValue;
            var code = await _client.CreateRoomAsync();
            _isReadyCheckRoom = false;
            _readyCheckRemaining = 0;
            _isReady = false;
            ShowRoomView(code);
            SetStatus($"Đã tạo phòng {code}. Chia sẻ mã này cho bạn bè để cùng tham gia.", false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            _btnCreateRoom.Enabled = true;
        }
    }

    private async Task HandleJoinRoomAsync()
    {
        if (_client == null) return;
        var code = _txtRoomCode.Text.Trim();
        if (code.Length != 6)
        {
            SetStatus("Vui lòng nhập đúng mã phòng 6 chữ số.", true);
            return;
        }

        try
        {
            _btnJoinRoom.Enabled = false;
            _suppressAutoOpenUntilUtc = DateTime.MinValue;
            await _client.JoinRoomAsync(code);
            _isReadyCheckRoom = false;
            _readyCheckRemaining = 0;
            _isReady = false;
            ShowRoomView(code);
            SetStatus($"Đã vào phòng {code}.", false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            _btnJoinRoom.Enabled = true;
        }
    }

    private async Task HandleToggleReadyAsync()
    {
        if (_client == null) return;
        try
        {
            _btnReady.Enabled = false;
            bool next = !_isReady;
            await _client.SetReadyAsync(next);
            _isReady = next;
            _btnReady.Text = _isReadyCheckRoom
                ? (_isReady ? "Đã xác nhận" : "Xác nhận sẵn sàng")
                : (_isReady ? "Hủy sẵn sàng" : "Sẵn sàng");
            _btnReady.BackColor = _isReady ? Color.DarkGoldenrod : _forestGreen;
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            _btnReady.Enabled = true;
        }
    }

    private async Task HandleStartGameAsync()
    {
        if (_client == null) return;
        try
        {
            _btnStartGame.Enabled = false;
            ClearReadyCheckLine();
            await _client.StartGameAsync();
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
        }
        finally
        {
            _btnStartGame.Enabled = true;
        }
    }

    private async Task HandleLeaveRoomAsync()
    {
        if (_isReadyCheckRoom)
        {
            ApplyLeaveButtonVisibility();
            SetStatus("Đã ghép được phòng, không thể rời phòng khi đang xác nhận sẵn sàng.", true);
            return;
        }

        if (_client == null)
        {
            ShowEntryView();
            return;
        }

        bool stayInRoom = false;
        try
        {
            _btnLeaveRoom.Enabled = false;
            await _client.LeaveRoomAsync();
        }
        catch (ServerErrorException ex) when (ex.Code == ErrorCodes.RoomInGame)
        {
            stayInRoom = true;
            if (!IsDisposed) SetStatus(ex.Message, true);
        }
        catch { }
        finally
        {
            if (!IsDisposed)
            {
                _btnLeaveRoom.Enabled = true;
                if (!stayInRoom)
                {
                    _isReadyCheckRoom = false;
                    _readyCheckRemaining = 0;
                    _isReady = false;
                    ShowEntryView();
                    SetStatus("Đã rời phòng.", false);
                }
            }
        }
    }

    private async Task HandleReconnectAsync()
    {
        if (_client == null) return;
        try
        {
            _btnReconnect.Enabled = false;
            await _client.ReconnectAsync();
            _btnReconnect.Visible = false;
            SetStatus("Đã kết nối lại thành công!", false);
        }
        catch (Exception ex)
        {
            SetStatus($"Kết nối lại thất bại: {ex.Message}", true);
        }
        finally
        {
            _btnReconnect.Enabled = true;
        }
    }

    private async Task HandleLogoutAsync(Button btn)
    {
        _voluntaryLogout = true;
        btn.Enabled = false;
        try
        {
            if (_client != null) await _client.LogoutAsync();
        }
        catch { }
        finally
        {
            SessionManager.Clear();
            DialogResult = DialogResult.Retry;
            Close();
        }
    }

    // =========================================================================
    // CẬP NHẬT GIAO DIỆN PHÒNG CHỜ & THANH TRẠNG THÁI
    // =========================================================================

    private void ShowEntryView()
    {
        _currentRoomCode = null;
        _isReady = false;
        _isReadyCheckRoom = false;
        _readyCheckRemaining = 0;
        _roomPanel.Visible = false;
        _entryPanel.Visible = true;
        ApplyLeaveButtonVisibility();
        ClearReadyCheckLine();
    }
    private Panel BuildFriendChatPanel()
    {
        _friendChatPanel = new Panel
        {
            Size = new Size(340, 175),
            BackColor = Theme.Paper,
            BorderStyle = BorderStyle.FixedSingle,
            Padding = new Padding(6)
        };

        _lblFriendChatTitle = new Label
        {
            Text = "TRÒ CHUYỆN VỚI BẠN BÈ",
            Dock = DockStyle.Top,
            Height = 24,
            Font = Theme.Title(10.5F),
            ForeColor = Theme.Navy
        };
        _friendChatLog = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = Theme.Paper,
            BorderStyle = BorderStyle.None,
            Font = Theme.Body(9.5F),
            DetectUrls = false,
            HideSelection = false,
            ScrollBars = RichTextBoxScrollBars.Vertical
        };
        _friendSuggest = new ListBox
        {
            Dock = DockStyle.Bottom,
            Visible = false,
            IntegralHeight = false,
            Font = Theme.Body(10F),
            BorderStyle = BorderStyle.FixedSingle
        };
        _friendChatInput = new TextBox
        {
            Dock = DockStyle.Bottom,
            Font = Theme.Body(10.5F),
            MaxLength = Protocol.MaxChatLength + 30,
            PlaceholderText = "Gõ @ để chọn bạn bè, rồi nhập nội dung"
        };

        _friendChatInput.Enter += (_, _) => { ClearFriendChatSign(); _ = RefreshFriendNamesAsync(); };
        _friendChatLog.Click += (_, _) => ClearFriendChatSign();
        _friendChatInput.TextChanged += (_, _) => UpdateFriendSuggestions();
        _friendSuggest.Click += (_, _) => PickFriendSuggestion();
        _friendChatInput.KeyDown += async (_, e) =>
        {
            if (_friendSuggest.Visible)
            {
                if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up)
                {
                    int n = _friendSuggest.Items.Count;
                    int i = _friendSuggest.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : -1);
                    _friendSuggest.SelectedIndex = (i + n) % n;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    PickFriendSuggestion();
                    return;
                }
                if (e.KeyCode == Keys.Escape)
                {
                    e.SuppressKeyPress = true;
                    HideFriendSuggest();
                    return;
                }
            }
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SendFriendChatAsync();
        };

        _friendChatPanel.Controls.Add(_friendChatLog);
        _friendChatPanel.Controls.Add(_friendSuggest);
        _friendChatPanel.Controls.Add(_friendChatInput);
        _friendChatPanel.Controls.Add(_lblFriendChatTitle);
        return _friendChatPanel;
    }

    /// <summary>Đặt khung chat ở góc phải dưới của sảnh, nổi lên trên các thành phần khác.</summary>
    private void PlaceFriendChat()
    {
        if (_friendChatPanel == null) return;
        _friendChatPanel.Location = new Point(
            _entryPanel.ClientSize.Width - _friendChatPanel.Width - 16,
            _entryPanel.ClientSize.Height - _friendChatPanel.Height - 12);
        _friendChatPanel.BringToFront();
    }

    /// <summary>Bỏ dấu + chữ thường, để gõ "teo" vẫn lọc ra "Tèo".</summary>
    private static string Fold(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s.Normalize(System.Text.NormalizationForm.FormD))
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        return sb.ToString().Replace('đ', 'd').Replace('Đ', 'D').ToLowerInvariant();
    }

    private async Task RefreshFriendNamesAsync()
    {
        if (_client == null) return;
        try
        {
            _friendNames = (await _client.GetFriendsAsync()).Friends.Select(f => f.Username).ToList();
            UpdateFriendSuggestions();
        }
        catch { /* mất kết nối: giữ danh sách cũ */ }
    }

    private void UpdateFriendSuggestions()
    {
        string t = _friendChatInput.Text;
        if (!t.StartsWith('@')) { HideFriendSuggest(); return; }

        string q = t[1..];
        // đã chọn xong tên (có dấu cách phía sau), đang gõ nội dung → không gợi ý nữa
        if (_friendNames.Any(n => q.StartsWith(n + " ", StringComparison.OrdinalIgnoreCase)))
        {
            HideFriendSuggest();
            return;
        }

        string fq = Fold(q);
        var hits = _friendNames
            .Where(n => Fold(n).Contains(fq))
            .OrderBy(n => Fold(n).StartsWith(fq) ? 0 : 1)
            .ThenBy(n => n)
            .ToList();
        if (hits.Count == 0) { HideFriendSuggest(); return; }

        _friendSuggest.BeginUpdate();
        _friendSuggest.Items.Clear();
        foreach (var n in hits) _friendSuggest.Items.Add(n);
        _friendSuggest.EndUpdate();
        _friendSuggest.SelectedIndex = 0;
        _friendSuggest.Height = Math.Min(hits.Count, 4) * _friendSuggest.ItemHeight + 4;
        _friendSuggest.Visible = true;
    }

    private void HideFriendSuggest() => _friendSuggest.Visible = false;

    private void PickFriendSuggestion()
    {
        if (_friendSuggest.SelectedItem is not string name) return;
        HideFriendSuggest();
        SetFriendChatTarget(name);
        _friendChatInput.Focus();
    }
    private void EnsureToast()
    {
        if (_toast != null) return;

        _toast = new Panel
        {
            Size = new Size(300, 62),
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle,
            Cursor = Cursors.Hand,
            Visible = false
        };
        _toastTitle = new Label
        {
            Location = new Point(14, 7),
            Size = new Size(276, 22),
            Font = Theme.Body(10F, FontStyle.Bold),
            ForeColor = Theme.Navy,
            AutoEllipsis = true
        };
        _toastBody = new Label
        {
            Location = new Point(14, 31),
            Size = new Size(276, 22),
            Font = Theme.Body(9.5F),
            ForeColor = Theme.Ink,
            AutoEllipsis = true
        };
        _toast.Controls.Add(_toastTitle);
        _toast.Controls.Add(_toastBody);
        _toast.Controls.Add(new Panel { Dock = DockStyle.Left, Width = 5, BackColor = Theme.Red });

        EventHandler click = (_, _) => OnToastClicked();
        _toast.Click += click;
        _toastTitle.Click += click;
        _toastBody.Click += click;

        Controls.Add(_toast);
        _toastTimer.Tick += (_, _) => ToastStep();
    }

    private void ShowChatToast(string from, string text)
    {
        EnsureToast();
        bool alreadyShowing = _toast.Visible;
        _toastFrom = from;
        _toastTitle.Text = "● " + from;
        _toastBody.Text = text.Replace('\n', ' ');
        if (!alreadyShowing)
            _toast.Location = new Point(ClientSize.Width - _toast.Width - 16, -_toast.Height);
        _toast.Visible = true;
        _toast.BringToFront();
        _toastDir = 1;
        _toastHold = 220;
        _toastTimer.Start();
    }

    private void ToastStep()
    {
        int x = ClientSize.Width - _toast.Width - 16;
        int y = _toast.Top;

        if (_toastDir == 1)                 // trượt xuống chậm rãi
        {
            y = Math.Min(y + 2, ToastY);
            if (y == ToastY) _toastDir = 0;
        }
        else if (_toastDir == 0)            // đứng yên một lúc
        {
            if (--_toastHold <= 0) _toastDir = -1;
        }
        else                                // rút lên rồi ẩn
        {
            y -= 3;
            if (y <= -_toast.Height)
            {
                _toast.Visible = false;
                _toastTimer.Stop();
                return;
            }
        }
        _toast.Location = new Point(x, y);
    }

    private void OnToastClicked()
    {
        _toastHold = 0;
        _toastDir = -1;                     // rút thông báo lên
        if (_entryPanel.Visible && _friendChatPanel.Visible)
        {
            SetFriendChatTarget(_toastFrom);
            _friendChatInput.Focus();
        }
    }

    private void ClearFriendChatSign()
    {
        _lblFriendChatTitle.Text = "TRÒ CHUYỆN VỚI BẠN BÈ";
        _lblFriendChatTitle.ForeColor = Theme.Navy;
    }

    private void OnFriendChatReceived(FriendChatMessagePayload m)
    {
        bool shownInWindow = FriendChatForm.TryDeliver(m);   // đang mở cửa sổ chat với người này
        AppendFriendChat(m.FromName, m.Text, Theme.Navy);    // luôn lưu vào khung chat ở sảnh
        if (shownInWindow) return;

        _lblFriendChatTitle.Text = "● TIN NHẮN MỚI";
        _lblFriendChatTitle.ForeColor = Theme.Red;
        System.Media.SystemSounds.Asterisk.Play();
        ShowChatToast(m.FromName, m.Text);
        if (_friendChatInput.TextLength == 0) SetFriendChatTarget(m.FromName); // để trả lời nhanh
    }

    private void SetFriendChatTarget(string name)
    {
        _friendChatInput.Text = "@" + name + " ";
        _friendChatInput.SelectionStart = _friendChatInput.TextLength;
    }


    private async Task SendFriendChatAsync()
    {
        string raw = _friendChatInput.Text.Trim();
        if (raw.Length == 0 || _client == null) return;
        if (!raw.StartsWith('@'))
        {
            AppendFriendChat("Hệ thống", "Hãy bắt đầu bằng @tên bạn bè, ví dụ: @Minh xin chào", Theme.Red);
            return;
        }
        try
        {
            var friends = (await _client.GetFriendsAsync()).Friends;
            string body = raw[1..];
            var f = friends
                .Where(x => body.StartsWith(x.Username, StringComparison.OrdinalIgnoreCase)
                            && (body.Length == x.Username.Length || char.IsWhiteSpace(body[x.Username.Length])))
                .OrderByDescending(x => x.Username.Length)
                .FirstOrDefault();
            if (f == null)
            {
                AppendFriendChat("Hệ thống", "Không tìm thấy bạn bè có tên đó. Kiểm tra lại phần sau dấu @.", Theme.Red);
                return;
            }
            string text = body[f.Username.Length..].Trim();
            if (text.Length == 0) return;

            await _client.SendFriendChatAsync(f.AccountId, text);
            AppendFriendChat("Bạn → " + f.Username, text, Theme.Forest);
            SetFriendChatTarget(f.Username);
        }
        catch (Exception ex)
        {
            AppendFriendChat("Hệ thống", "Không gửi được: " + ex.Message, Theme.Red);
        }
    }

    private void AppendFriendChat(string name, string text, Color color)
    {
        _friendChatLog.SelectionStart = _friendChatLog.TextLength;
        _friendChatLog.SelectionFont = Theme.Body(9.5F, FontStyle.Bold);
        _friendChatLog.SelectionColor = color;
        _friendChatLog.AppendText(name + ": ");
        _friendChatLog.SelectionFont = Theme.Body(9.5F);
        _friendChatLog.SelectionColor = Theme.Ink;
        _friendChatLog.AppendText(text + "\n");
        _friendChatLog.ScrollToCaret();
    }
    private void AppendRoomChat(string name, string text)
    {
        _roomChatLog.SelectionStart = _roomChatLog.TextLength;
        _roomChatLog.SelectionFont = new Font(_roomChatLog.Font, FontStyle.Bold);
        _roomChatLog.SelectionColor = name == "Bạn" ? _forestGreen : _navy;
        _roomChatLog.AppendText(name + ": ");
        _roomChatLog.SelectionFont = _roomChatLog.Font;
        _roomChatLog.SelectionColor = _roomChatLog.ForeColor;
        _roomChatLog.AppendText(text + "\n");
        _roomChatLog.ScrollToCaret();
    }

    private async Task SendRoomChatAsync()
    {
        string text = _roomChatInput.Text.Trim();
        if (text.Length == 0 || _client == null) return;
        _roomChatInput.Clear();
        try { await _client.SendChatAsync(text); }
        catch (Exception ex) { AppendRoomChat("Hệ thống", "Không gửi được tin nhắn: " + ex.Message); }
    }
    private void ShowRoomView(string code)
    {
        if (_currentRoomCode != code) _roomChatLog.Clear();
        _currentRoomCode = code;
        _lblRoomCodeValue.Text = code;
        _entryPanel.Visible = false;
        _roomPanel.Visible = true;
        ApplyLeaveButtonVisibility();
    }

    private void ApplyRoomUpdate(RoomUpdatedPayload room)
    {
        string myId = _client?.PlayerId ?? "";
        bool stillInRoom = !string.IsNullOrEmpty(myId) && room.Players.Any(p => p.PlayerId == myId);

        if (room.Status == WireStatus.Ended || !stillInRoom)
        {
            ShowEntryView();
            return;
        }

        _isReadyCheckRoom = false;
        _readyCheckRemaining = 0;
        ClearReadyCheckLine();
        ShowRoomView(room.RoomCode);
        _lvMembers.Items.Clear();

        bool amHost = room.HostId == myId;

        for (int i = 0; i < room.Players.Count; i++)
        {
            var p = room.Players[i];
            if (p.PlayerId == myId) _isReady = p.Ready;

            var item = new ListViewItem((i + 1).ToString());
            item.SubItems.Add(p.Name + (p.PlayerId == myId ? " (Bạn)" : ""));
            item.SubItems.Add(p.IsHost ? "Chủ phòng" : "Thành viên");
            item.SubItems.Add(p.IsHost ? "Chủ phòng" : (p.Ready ? "Sẵn sàng" : "Chưa sẵn sàng"));
            item.SubItems.Add(p.Status == WireStatus.Connected ? "Trực tuyến" : "Mất kết nối");
            _lvMembers.Items.Add(item);
        }

        _btnStartGame.Visible = amHost;
        _btnReady.Visible = !amHost;
        _btnInvite.Visible = amHost && room.Players.Count < Protocol.MaxPlayers;
        _btnReady.Text = _isReady ? "Hủy sẵn sàng" : "Sẵn sàng";
        _btnReady.BackColor = _isReady ? Color.DarkGoldenrod : _forestGreen;

        _lblRoomHint.Text = amHost
            ? $"Có {room.Players.Count}/{Protocol.MaxPlayers} người chơi. Bấm 'Bắt đầu ván đấu' khi mọi người đã sẵn sàng."
            : "Hãy bấm 'Sẵn sàng' và chờ chủ phòng bắt đầu ván đấu.";
    }

    private void RenderReadyCheckPlayers(List<PlayerPublic> players)
    {
        _lvMembers.Items.Clear();
        string myId = _client?.PlayerId ?? "";

        for (int i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (p.PlayerId == myId) _isReady = p.Ready;

            var item = new ListViewItem((i + 1).ToString());
            item.SubItems.Add(p.Name + (p.PlayerId == myId ? " (Bạn)" : ""));
            item.SubItems.Add("Ghép trận");
            item.SubItems.Add(p.Ready ? "Đã xác nhận" : "Chờ xác nhận...");
            item.SubItems.Add(p.Status == WireStatus.Connected ? "Trực tuyến" : "Mất kết nối");
            _lvMembers.Items.Add(item);
        }

        ApplyLeaveButtonVisibility();
        _btnStartGame.Visible = false;
        _btnInvite.Visible = false;
        _btnReady.Visible = true;
        _btnReady.Text = _isReady ? "Đã xác nhận" : "Xác nhận sẵn sàng";
        _btnReady.BackColor = _isReady ? Color.DarkGoldenrod : _forestGreen;

        int sec = Math.Max(0, _readyCheckRemaining);
        _lblRoomHint.Text = $"Đã ghép được phòng! Xác nhận sẵn sàng ({sec}s)...";
        SetStatus($"Đã ghép được phòng! Còn {sec} giây để xác nhận.", false);
    }

    private void RenderMatchSearchingText()
    {
        string mode = _searchIsRanked ? "Xếp hạng" : "Đấu thường";
        SetStatus($"Đang tìm trận {mode}... ({_queuedCount}/{_neededPlayers} người) — {_matchElapsedSeconds}s", false);
    }

    private void StopMatchSearchUi()
    {
        _isSearchingMatch = false;
        _matchTimer.Stop();
        if (_isOnlineTab && _btnFindMatch != null)
            _btnFindMatch.Text = "TÌM TRẬN";
    }

    private void SetStatus(string text, bool isError)
    {
        _lblStatus.Text = text;
        _lblStatus.ForeColor = isError ? Color.FromArgb(255, 196, 188) : Color.White;
        _footerPanel.Visible = true;
        _statusTimer.Stop();
        if (!_isSearchingMatch && !_isReadyCheckRoom && !_btnReconnect.Visible)
            _statusTimer.Start();
    }

    private void LobbyForm_Load(object sender, EventArgs e)
    {

    }
}