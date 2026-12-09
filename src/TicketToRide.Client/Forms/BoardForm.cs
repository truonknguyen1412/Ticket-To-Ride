using TicketToRide.Client.Controls;
using TicketToRide.Shared.GameLogic;
using TicketToRide.Shared.Models;

namespace TicketToRide.Client.Forms;

/// <summary>Màn hình bàn chơi. Hiện đang chạy bằng dữ liệu giả cục bộ, sẽ nối server sau.</summary>
public class BoardForm : Form
{
    readonly MapCanvas _canvas = new() { Dock = DockStyle.Fill };
    readonly CardPanel _cards = new() { Dock = DockStyle.Bottom, Height = 175 };
    readonly Panel _right = new() { Dock = DockStyle.Right, Width = 260 };
    readonly PlayerPanel _players = new() { Dock = DockStyle.Top, Height = 450 };
    readonly TicketPanel _tickets = new() { Dock = DockStyle.Fill };
    readonly Panel _bar = new() { Dock = DockStyle.Top, Height = 48, BackColor = Color.FromArgb(247, 243, 230) };
    readonly Label _lblInfo = new()
    {
        AutoSize = false,
        Left = 10,
        Top = 4,
        Height = 40,
        TextAlign = ContentAlignment.MiddleLeft,
        Font = new Font("Segoe UI", 10f, FontStyle.Bold),
    };
    readonly Button _btnClaim = new() { Text = "Chiếm tuyến", Width = 120, Height = 34, Top = 7 };
    readonly Button _btnDeselect = new() { Text = "Bỏ chọn", Width = 90, Height = 34, Top = 7 };
    readonly Button _btnTickets = new() { Text = "Rút vé nhiệm vụ", Width = 150, Height = 34, Top = 7 };
    readonly Random _rng = new();
    MapData? _map;
    GameState? _gs;
    string? _selected;
    bool _endShown;

    public BoardForm()
    {
        Text = "Ticket to Ride Vietnam - Bàn chơi";
        ClientSize = new Size(1260, 860);
        MinimumSize = new Size(1000, 700);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        _right.Controls.Add(_tickets);   // khung điền đầy thêm trước, khung trên thêm sau
        _right.Controls.Add(_players);

        _bar.Controls.Add(_lblInfo);
        _bar.Controls.Add(_btnClaim);
        _bar.Controls.Add(_btnDeselect);
        _bar.Controls.Add(_btnTickets);
        _bar.Resize += (_, _) =>
        {
            _btnTickets.Left = _bar.Width - _btnTickets.Width - 10;
            _btnClaim.Left = _btnTickets.Left - _btnClaim.Width - 8;
            _btnDeselect.Left = _btnClaim.Left - _btnDeselect.Width - 8;
            _lblInfo.Width = Math.Max(100, _btnDeselect.Left - 20);
        };

        Controls.Add(_canvas);    // khung điền đầy thêm trước, bảng bên phải thêm sau cùng
        Controls.Add(_cards);
        Controls.Add(_bar);
        Controls.Add(_right);
        Load += (_, _) => LoadDemo();

        _canvas.RouteClicked += code =>
        {
            _selected = _selected == code ? null : code;
            _canvas.SelectedRouteCode = _selected;
            RefreshAll();
        };
        _canvas.BackgroundClicked += ClearSelection;
        _btnClaim.Click += (_, _) => Claim();
        _btnDeselect.Click += (_, _) => ClearSelection();
        _btnTickets.Click += (_, _) => DrawTickets();
        _cards.FaceUpClicked += i => Act(() => TrainCardRules.DrawFaceUp(_gs!, _gs!.CurrentPlayerId, i, _rng));
        _cards.TrainDeckClicked += () => Act(() => TrainCardRules.DrawFromDeck(_gs!, _gs!.CurrentPlayerId, _rng));
        _cards.TicketDeckClicked += DrawTickets;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) ClearSelection();
            // Chỉ để thử: bấm phím Cách để chuyển sang lượt người kế tiếp
            if (e.KeyCode == Keys.Space && _gs != null) { _gs.EndTurn(); RefreshAll(); }
        };
    }

    void LoadDemo()
    {
        _map = MapData.Load(null);
        var ids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        _gs = GameSetup.Create(_map, ids, new[] { "Red", "Blue", "Green" }, new Random());
        // Chọn sẵn vé đầu ván (giữ 1 vé) để vào thẳng pha chơi
        foreach (var p in _gs.Players)
            TicketRules.KeepTickets(_gs, p.MatchPlayerId, new List<string> { p.PendingTickets[0].TicketCode });
        _canvas.SetData(_map, _gs);
        RefreshAll();
    }

    // ---------------- hành động ----------------

    void ClearSelection()
    {
        _selected = null;
        _canvas.SelectedRouteCode = null;
        RefreshAll();
    }

    bool Act(Func<ActionResult> action)
    {
        if (_gs == null) return false;
        var result = action();
        if (!result.Ok) MessageBox.Show(result.Message, "Không thực hiện được");
        RefreshAll();
        return result.Ok;
    }

    void Claim()
    {
        if (_gs == null || _selected == null) return;
        var player = _gs.GetCurrentPlayer();
        var route = _gs.Routes.FirstOrDefault(r => r.RouteCode == _selected);
        if (route == null) return;
        var ids = PickCards(player, route);
        if (ids == null)
        {
            MessageBox.Show("Bạn chưa đủ thẻ phù hợp để chiếm tuyến này.", "Không chiếm được");
            return;
        }
        if (Act(() => RouteRules.TryClaim(_gs, player.MatchPlayerId, route.RouteCode, ids)))
            ClearSelection();
    }

    /// <summary>Tự chọn thẻ: ưu tiên đúng màu, thiếu mới dùng đầu máy. Tuyến xám chọn màu đang có nhiều nhất.</summary>
    static List<Guid>? PickCards(Player p, Route r)
    {
        var locos = p.HandCards.Where(c => c.IsLocomotive).Select(c => c.CardId).ToList();
        IEnumerable<string> colors = r.IsGrayRoute()
            ? p.HandCards.Where(c => !c.IsLocomotive).Select(c => c.ColorCode).Distinct().DefaultIfEmpty("")
            : new[] { r.ColorCode! };
        foreach (var col in colors.OrderByDescending(c => p.HandCards.Count(h => h.ColorCode == c)))
        {
            var same = p.HandCards.Where(c => !c.IsLocomotive && c.ColorCode == col).Select(c => c.CardId).ToList();
            if (same.Count + locos.Count < r.RouteLength) continue;
            return same.Take(r.RouteLength).Concat(locos.Take(Math.Max(0, r.RouteLength - same.Count))).ToList();
        }
        return null;
    }

    void DrawTickets()
    {
        if (_gs == null) return;
        var player = _gs.GetCurrentPlayer();
        if (!Act(() => TicketRules.DrawTickets(_gs, player.MatchPlayerId, _rng))) return;
        var keep = AskKeepTickets(player);
        Act(() => TicketRules.KeepTickets(_gs, player.MatchPlayerId, keep));
    }

    List<string> AskKeepTickets(Player p)
    {
        while (true)
        {
            using var dlg = new Form
            {
                Text = "Chọn vé nhiệm vụ (giữ ít nhất 1)",
                ClientSize = new Size(420, 230),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                ControlBox = false,
            };
            var list = new CheckedListBox { Left = 12, Top = 12, Width = 396, Height = 150, CheckOnClick = true };
            foreach (var t in p.PendingTickets)
                list.Items.Add($"{CityName(t.CityACode)} – {CityName(t.CityBCode)}  ({t.Points} điểm)", true);
            var ok = new Button { Text = "Giữ các vé đã chọn", Left = 12, Top = 175, Width = 396, Height = 40, DialogResult = DialogResult.OK };
            dlg.Controls.Add(list);
            dlg.Controls.Add(ok);
            dlg.AcceptButton = ok;
            dlg.ShowDialog(this);

            var keep = new List<string>();
            for (int i = 0; i < p.PendingTickets.Count; i++)
                if (list.GetItemChecked(i)) keep.Add(p.PendingTickets[i].TicketCode);
            if (keep.Count >= 1) return keep;
            MessageBox.Show("Phải giữ lại ít nhất 1 vé.", "Chưa hợp lệ");
        }
    }

    // ---------------- hiển thị ----------------

    string CityName(string code) => _map!.Cities.First(c => c.CityCode == code).Name;

    static string ColorVi(string? code) => code?.ToUpperInvariant() switch
    {
        null => "Xám (màu bất kỳ)",
        "RED" => "Đỏ",
        "BLUE" => "Xanh dương",
        "GREEN" => "Xanh lá",
        "YELLOW" => "Vàng",
        "BLACK" => "Đen",
        "WHITE" => "Trắng",
        "ORANGE" => "Cam",
        "PINK" => "Hồng",
        _ => code!,
    };

    void RefreshAll()
    {
        if (_gs == null || _map == null) return;
        var viewer = _gs.GetCurrentPlayer();
        string viewerName = $"Người chơi {_gs.Players.IndexOf(viewer) + 1}";
        _players.SetState(_gs);
        _cards.SetState(_gs, viewer, viewerName);
        _tickets.SetState(_gs, viewer, viewerName, _map);

        var route = _selected == null ? null : _gs.Routes.FirstOrDefault(r => r.RouteCode == _selected);
        _lblInfo.Text = route == null
            ? "Bấm vào một tuyến để chiếm, hoặc bấm thẻ / chồng bài để rút."
            : $"Tuyến {route.RouteCode}: {CityName(route.CityACode)} – {CityName(route.CityBCode)}   |   dài {route.RouteLength}   |   {ColorVi(route.ColorCode)}   |   {RouteRules.PointsFor(route.RouteLength)} điểm";
        _btnClaim.Enabled = route != null && !_gs.IsGameEnded();
        _btnDeselect.Enabled = route != null;
        _btnTickets.Enabled = !_gs.IsGameEnded();
        _canvas.Invalidate();

        if (_gs.IsGameEnded() && !_endShown)
        {
            _endShown = true;
            ShowResults();
        }
    }

    void ShowResults()
    {
        var results = GameFlow.GetResults(_gs!);
        if (results == null) return;
        var lines = results.Select(x =>
        {
            int idx = _gs!.Players.FindIndex(p => p.MatchPlayerId == x.MatchPlayerId);
            return $"Hạng {x.Place}: Người chơi {idx + 1} - {x.Total} điểm  (tuyến {x.RouteScore}, vé +{x.TicketBonus}/-{x.TicketPenalty}, tuyến dài nhất {x.LongestRouteLength}{(x.LongestRouteBonus > 0 ? " +10" : "")})";
        });
        MessageBox.Show(string.Join("\n", lines), "Kết thúc ván");
    }
}