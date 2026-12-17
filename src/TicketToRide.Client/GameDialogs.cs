using System;
using System.Collections.Generic;
using System.Text;
using System.Drawing.Drawing2D;
using TicketToRide.Client.Utils;
using TicketToRide.Shared.Models;

namespace TicketToRide.Client.Forms;

/// <summary>Hộp thoại đúng phong cách game (giấy kem, viền mực, nút vàng) thay cho MessageBox.</summary>
public static class GameDialogs
{
    static readonly Color BandText = Color.FromArgb(248, 226, 168);
    const TextFormatFlags MeasureFlags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;

    // ======================================================================
    // Khung hộp thoại dùng chung
    // ======================================================================
    sealed class DialogShell : Form
    {
        readonly Panel _body;
        readonly FlowLayoutPanel _footer;
        Point _dragFrom;

        public Panel Body => _body;

        public DialogShell(string title, int width, Color band)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            BackColor = Theme.Ink;                 // viền mực 3px
            Padding = new Padding(3);
            Width = width;
            KeyPreview = true;

            var bandPanel = new Panel { Dock = DockStyle.Top, Height = 48, BackColor = band };
            var lbl = new Label
            {
                Text = title,
                Dock = DockStyle.Fill,
                ForeColor = BandText,
                Font = Theme.Title(13f),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(18, 0, 0, 0),
                UseCompatibleTextRendering = true
            };
            bandPanel.Controls.Add(lbl);

            var goldLine = new Panel { Dock = DockStyle.Top, Height = 4, BackColor = Theme.GoldLight };

            _body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Paper, Padding = new Padding(24, 18, 24, 12) };
            _footer = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 70,
                BackColor = Theme.PaperDark,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Padding = new Padding(18, 14, 18, 0)
            };

            // Thứ tự thêm: khung điền trước, rồi dưới, rồi các thanh trên
            Controls.Add(_body);
            Controls.Add(_footer);
            Controls.Add(goldLine);
            Controls.Add(bandPanel);

            // Kéo thả cửa sổ bằng thanh tiêu đề
            MouseEventHandler down = (_, e) => { if (e.Button == MouseButtons.Left) _dragFrom = e.Location; };
            MouseEventHandler move = (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                    Location = new Point(Location.X + e.X - _dragFrom.X, Location.Y + e.Y - _dragFrom.Y);
            };
            foreach (Control c in new Control[] { bandPanel, lbl })
            {
                c.MouseDown += down;
                c.MouseMove += move;
            }
        }

        /// <summary>Chiều cao phần thân (đã gồm lề); tổng cao = viền + tiêu đề + thân + chân.</summary>
        public void SetBodyHeight(int bodyHeight) =>
            ClientSize = new Size(Width, 6 + 52 + bodyHeight + 70);

        /// <summary>Nút thêm đầu tiên nằm ngoài cùng bên phải.</summary>
        public Button AddButton(string text, DialogResult result, Color back, Color fore, int width)
        {
            var b = new Button
            {
                Text = text,
                DialogResult = result,
                Size = new Size(width, 42),
                Margin = new Padding(10, 0, 0, 0),
                UseCompatibleTextRendering = true
            };
            Theme.StyleButton(b, back, fore);
            b.Font = Theme.Title(10f);
            _footer.Controls.Add(b);
            return b;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Theme.FixTextRendering(this);
        }
    }

    static DialogShell BuildMessage(string title, string text, Color band, int width)
    {
        var dlg = new DialogShell(title, width, band);
        using var f = Theme.Body(11f);
        int textW = width - 6 - 48;
        var size = TextRenderer.MeasureText(text, f, new Size(textW, int.MaxValue), MeasureFlags);
        dlg.Body.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = text,
            Font = Theme.Body(11f),
            ForeColor = Theme.Ink,
            UseCompatibleTextRendering = true
        });
        dlg.SetBodyHeight(Math.Max(70, size.Height + 30 + 24));
        return dlg;
    }

    // ======================================================================
    // Các hộp thoại thông dụng
    // ======================================================================

    /// <summary>Hỏi Đồng ý / Quay lại. danger = true: dùng màu đỏ cho thao tác nguy hiểm (rời trận...).</summary>
    public static bool Confirm(IWin32Window? owner, string title, string message,
        string yes = "Đồng ý", string no = "Quay lại", bool danger = false)
    {
        using var dlg = BuildMessage(title, message, danger ? Theme.Red : Theme.Forest, 480);
        var ok = dlg.AddButton(yes, DialogResult.Yes,
            danger ? Theme.Red : Theme.GoldLight, danger ? Color.White : Theme.Ink, 170);
        var cancel = dlg.AddButton(no, DialogResult.No, Theme.Paper, Theme.Ink, 140);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(owner) == DialogResult.Yes;
    }

    /// <summary>Ba lựa chọn, trả về Yes / No / Cancel giống MessageBoxButtons.YesNoCancel.</summary>
    public static DialogResult Choose(IWin32Window? owner, string title, string message,
        string yes, string no, string cancel)
    {
        using var dlg = BuildMessage(title, message, Theme.Forest, 660);
        dlg.AddButton(yes, DialogResult.Yes, Theme.GoldLight, Theme.Ink, 200);
        dlg.AddButton(no, DialogResult.No, Theme.Red, Color.White, 170);
        var stay = dlg.AddButton(cancel, DialogResult.Cancel, Theme.Paper, Theme.Ink, 160);
        dlg.CancelButton = stay;
        return dlg.ShowDialog(owner);
    }

    /// <summary>Thông báo một nút.</summary>
    public static void Alert(IWin32Window? owner, string title, string message, string ok = "Đã hiểu")
    {
        using var dlg = BuildMessage(title, message, Theme.Forest, 480);
        var btn = dlg.AddButton(ok, DialogResult.OK, Theme.GoldLight, Theme.Ink, 150);
        dlg.AcceptButton = btn;
        dlg.CancelButton = btn;
        dlg.ShowDialog(owner);
    }
    // ======================================================================
    // Chọn vé nhiệm vụ
    // ======================================================================

    /// <summary>Một lá vé bấm để giữ / bỏ.</summary>
    sealed class TicketPickCard : Control
    {
        readonly string _from, _to;
        readonly int _points;
        bool _selected, _hover;

        public event EventHandler? SelectedChanged;

        [System.ComponentModel.Browsable(false)]
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Invalidate();
                SelectedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public TicketPickCard(string from, string to, int points)
        {
            _from = from;
            _to = to;
            _points = points;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Size = new Size(506, 84);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Selected = !Selected; }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Paper);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var r = new Rectangle(3, 2, Width - 8, Height - 9);
            using (var shadow = new SolidBrush(Color.FromArgb(55, 40, 25, 10)))
            using (var sp = RoundRect(new Rectangle(r.X + 2, r.Y + 4, r.Width, r.Height), 12))
                g.FillPath(shadow, sp);

            using var path = RoundRect(r, 12);
            using (var fill = new SolidBrush(_selected ? Color.FromArgb(255, 252, 238) : Theme.PaperDark))
                g.FillPath(fill, path);
            using (var pen = new Pen(_selected ? Theme.Forest : (_hover ? Theme.Gold : Theme.Ink), _selected ? 4f : 2f))
                g.DrawPath(pen, path);

            // Vòng điểm
            var coin = new Rectangle(r.X + 18, r.Y + (r.Height - 54) / 2, 54, 54);
            using (var cf = new SolidBrush(_selected ? Theme.GoldLight : Color.FromArgb(200, 188, 156)))
                g.FillEllipse(cf, coin);
            using (var cp = new Pen(Theme.Ink, 2f)) g.DrawEllipse(cp, coin);
            using (var pf = Theme.Title(17f))
                TextRenderer.DrawText(g, _points.ToString(), pf, coin, Theme.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // Tên tuyến
            var textArea = new Rectangle(coin.Right + 16, r.Y + 12, r.Width - coin.Width - 18 - 16 - 70, 30);
            using (var tf = Theme.Title(14f))
                TextRenderer.DrawText(g, $"{_from}  ↔  {_to}", tf, textArea, Theme.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            var sub = new Rectangle(textArea.X, r.Y + 46, textArea.Width, 22);
            using (var sf = Theme.Body(9.5f))
                TextRenderer.DrawText(g, $"Vé nhiệm vụ · {_points} điểm nếu nối được", sf, sub, Theme.Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // Dấu chọn
            var tick = new Rectangle(r.Right - 52, r.Y + (r.Height - 32) / 2, 32, 32);
            if (_selected)
            {
                using (var tb = new SolidBrush(Theme.Forest)) g.FillEllipse(tb, tick);
                using var tp = new Pen(Color.White, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(tp, new[]
                {
                    new Point(tick.X + 8, tick.Y + 17),
                    new Point(tick.X + 14, tick.Y + 23),
                    new Point(tick.X + 24, tick.Y + 10)
                });
            }
            else
            {
                using var rp = new Pen(Theme.Muted, 2f);
                g.DrawEllipse(rp, tick);
            }
        }
    }

    /// <summary>Hộp thoại chọn vé; trả về mã các vé được giữ (luôn ít nhất 1 vé).</summary>
    public static List<string> PickTickets(IWin32Window? owner, List<DestinationTicket> tickets,
        Func<string, string> cityName, bool isInitial)
    {
        using var dlg = new DialogShell(
            isInitial ? "Chọn vé nhiệm vụ ban đầu" : "Chọn vé nhiệm vụ rút thêm", 580, Theme.Forest);

        var hint = new Label
        {
            Dock = DockStyle.Top,
            Height = 50,
            Text = "Bấm vào từng lá vé để giữ hoặc bỏ. Bạn phải giữ lại ít nhất 1 vé.",
            Font = Theme.Body(10.5f),
            ForeColor = Theme.Muted,
            UseCompatibleTextRendering = true
        };
        var list = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Paper };
        var cards = new List<TicketPickCard>();
        Button? ok = null;

        void UpdateOk()
        {
            if (ok == null) return;
            int n = cards.Count(c => c.Selected);
            ok.Enabled = n > 0;
            ok.Text = n > 0 ? $"Giữ {n} vé đã chọn" : "Chọn ít nhất 1 vé";
        }

        int y = 0;
        foreach (var t in tickets)
        {
            var card = new TicketPickCard(cityName(t.CityACode), cityName(t.CityBCode), t.Points)
            {
                Location = new Point(0, y),
                Width = 580 - 6 - 48
            };
            card.Selected = true;
            card.SelectedChanged += (_, _) => UpdateOk();
            list.Controls.Add(card);
            cards.Add(card);
            y += 84 + 10;
        }

        dlg.Body.Controls.Add(list);
        dlg.Body.Controls.Add(hint);
        dlg.SetBodyHeight(50 + y + 30);

        ok = dlg.AddButton("", DialogResult.OK, Theme.GoldLight, Theme.Ink, 240);
        dlg.AcceptButton = ok;
        UpdateOk();

        // Không cho đóng bằng Alt+F4 khi chưa xác nhận
        dlg.FormClosing += (_, e) => { if (dlg.DialogResult != DialogResult.OK) e.Cancel = true; };

        dlg.ShowDialog(owner);
        return tickets.Where((_, i) => cards[i].Selected).Select(t => t.TicketCode).ToList();
    }

    // ======================================================================
    // Màn hình tổng kết điểm (thay cho hộp thoại nhỏ cuối ván)
    // ======================================================================
    public sealed record ResultRow(int Place, string Name, int Total, int RouteScore,
        int TicketBonus, int TicketPenalty, int LongestBonus, bool Forfeited, bool IsMe);

    public sealed class ResultsView : Control
    {
        const int BandH = 110, RowH = 84, Gap = 14, RowsTop = BandH + 84;
        const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        const TextFormatFlags LeftFit = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;

        readonly List<ResultRow> _rows;
        readonly string _subtitle;
        readonly Button _btn;

        public ResultsView(List<ResultRow> rows, string subtitle, Action onClose)
        {
            _rows = rows;
            _subtitle = subtitle;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);

            _btn = new Button { Text = "VỀ SẢNH", Size = new Size(240, 54), UseCompatibleTextRendering = true };
            Theme.StyleButton(_btn, Theme.GoldLight, Theme.Ink);
            _btn.Font = Theme.Title(13f);
            _btn.Click += (_, _) => onClose();
            Controls.Add(_btn);
        }

        Rectangle Column()
        {
            int w = Math.Min(780, Width - 80);
            return new Rectangle((Width - w) / 2, RowsTop, w, _rows.Count * (RowH + Gap));
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (_btn == null) return;
            var col = Column();
            _btn.Location = new Point((Width - _btn.Width) / 2, col.Bottom + 16);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Cream);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Dải tiêu đề xanh rừng + vạch vàng
            using (var band = new SolidBrush(Theme.Forest)) g.FillRectangle(band, 0, 0, Width, BandH);
            using (var gold = new SolidBrush(Theme.GoldLight)) g.FillRectangle(gold, 0, BandH, Width, 5);
            using (var tf = Theme.Title(30f))
                TextRenderer.DrawText(g, "KẾT THÚC VÁN ĐẤU", tf, new Rectangle(0, 0, Width, BandH), BandText, Center);
            using (var sf = Theme.Body(11.5f, FontStyle.Italic))
                TextRenderer.DrawText(g, _subtitle, sf, new Rectangle(0, BandH + 18, Width, 40), Theme.Muted, Center);

            var col = Column();
            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var r = new Rectangle(col.X, col.Y + i * (RowH + Gap), col.Width, RowH);
                bool first = row.Place == 1 && !row.Forfeited;

                using (var shadow = new SolidBrush(Color.FromArgb(55, 40, 25, 10)))
                using (var sp = RoundRect(new Rectangle(r.X + 3, r.Y + 5, r.Width, r.Height), 14))
                    g.FillPath(shadow, sp);

                using var path = RoundRect(r, 14);
                using (var fill = new SolidBrush(row.IsMe ? Color.FromArgb(255, 245, 210) : Theme.Paper))
                    g.FillPath(fill, path);
                using (var pen = new Pen(first ? Theme.GoldLight : Theme.Ink, first ? 4f : 2f))
                    g.DrawPath(pen, path);

                // Huy chương thứ hạng
                var medal = new Rectangle(r.X + 18, r.Y + (RowH - 54) / 2, 54, 54);
                Color medalColor = row.Place switch
                {
                    1 => Color.FromArgb(229, 185, 60),
                    2 => Color.FromArgb(192, 196, 202),
                    3 => Color.FromArgb(176, 116, 70),
                    _ => Theme.PaperDark
                };
                using (var mb = new SolidBrush(medalColor)) g.FillEllipse(mb, medal);
                using (var mp = new Pen(Theme.Ink, 2f)) g.DrawEllipse(mp, medal);
                using (var mf = Theme.Title(18f))
                    TextRenderer.DrawText(g, row.Place.ToString(), mf, medal, Theme.Ink, Center);

                // Tên + chi tiết điểm
                int tx = medal.Right + 18;
                int textW = r.Right - tx - 190;
                string name = row.Name + (row.IsMe ? " (Bạn)" : "") + (row.Forfeited ? " — bỏ cuộc" : "");
                using (var nf = Theme.Title(15f))
                    TextRenderer.DrawText(g, name, nf, new Rectangle(tx, r.Y + 12, textW, 30),
                        row.Forfeited ? Theme.Red : Theme.Ink, LeftFit);
                string detail = row.Forfeited
                    ? "Đã rời trận trước khi ván kết thúc"
                    : $"Tuyến {row.RouteScore} · Vé +{row.TicketBonus} / -{row.TicketPenalty} · Tuyến dài nhất +{row.LongestBonus}";
                using (var df = Theme.Body(9.5f))
                    TextRenderer.DrawText(g, detail, df, new Rectangle(tx, r.Y + 46, textW, 24), Theme.Muted, LeftFit);

                // Tổng điểm
                using (var pf = Theme.Title(24f))
                    TextRenderer.DrawText(g, row.Total.ToString(), pf, new Rectangle(r.Right - 170, r.Y + 4, 150, 54),
                        first ? Theme.Forest : Theme.Ink,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoClipping);
                using (var uf = Theme.Body(9f))
                    TextRenderer.DrawText(g, "điểm", uf, new Rectangle(r.Right - 170, r.Y + 58, 150, 20), Theme.Muted,
                        TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPadding);
            }
        }
    }
    // ======================================================================
    // Tiện ích vẽ (dùng cho các phần ở đợt sau)
    // ======================================================================
    static GraphicsPath RoundRect(Rectangle r, int rad)
    {
        int d = rad * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}