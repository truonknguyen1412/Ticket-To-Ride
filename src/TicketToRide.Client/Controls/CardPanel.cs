using System;
using System.Collections.Generic;
using System.Text;
using System.Drawing.Drawing2D;
using TicketToRide.Shared.Models;

namespace TicketToRide.Client.Controls;

/// <summary>Khung dưới bản đồ: 5 thẻ mở, chồng rút, chồng vé và tay bài của người đang xem.</summary>
public class CardPanel : Control
{
    static readonly string[] HandOrder =
        { "RED", "BLUE", "GREEN", "YELLOW", "BLACK", "WHITE", "ORANGE", "PINK", "LOCOMOTIVE" };

    GameState? _state;
    Player? _viewer;
    string _viewerName = "";
    readonly List<(RectangleF Rect, string Kind, int Index, string Code)> _hits = new();

    public event Action<int>? FaceUpClicked;
    public event Action? TrainDeckClicked;
    public event Action? TicketDeckClicked;
    public event Action<string>? HandColorClicked;

    public CardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(247, 243, 230);
    }

    public void SetState(GameState state, Player viewer, string viewerName)
    {
        _state = state;
        _viewer = viewer;
        _viewerName = viewerName;
        Invalidate();
    }

    static string NameVi(string code) => code switch
    {
        "RED" => "Đỏ",
        "BLUE" => "Xanh dương",
        "GREEN" => "Xanh lá",
        "YELLOW" => "Vàng",
        "BLACK" => "Đen",
        "WHITE" => "Trắng",
        "ORANGE" => "Cam",
        "PINK" => "Hồng",
        "LOCOMOTIVE" => "Đầu máy",
        _ => code,
    };

    static Color FillOf(string code) =>
        code == "LOCOMOTIVE" ? Color.FromArgb(110, 70, 150) : MapCanvas.ColorOf(code);

    static Brush TextOn(Color c) =>
        (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) > 150 ? Brushes.Black : Brushes.White;

    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2f;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Box(Graphics g, RectangleF r, Color fill, bool dim)
    {
        using var path = Round(r, 8f);
        using var br = new SolidBrush(dim ? Color.FromArgb(70, fill) : fill);
        using var pen = new Pen(Color.FromArgb(60, 60, 60), 1.5f);
        g.FillPath(br, path);
        g.DrawPath(pen, path);
    }
    static void DrawFit(Graphics g, string text, float size, Brush brush, RectangleF rect)
    {
        float s = size;
        var f = new Font("Segoe UI", s, FontStyle.Bold);
        while (g.MeasureString(text, f).Width > rect.Width - 4f && s > 5f)
        {
            f.Dispose();
            s -= 0.5f;
            f = new Font("Segoe UI", s, FontStyle.Bold);
        }
        using (f)
        using (var fmt = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        })
            g.DrawString(text, f, brush, rect, fmt);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        _hits.Clear();
        if (_state == null || _viewer == null) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var bold = new Font("Segoe UI", 10f, FontStyle.Bold);
        using var small = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        using var big = new Font("Segoe UI", 15f, FontStyle.Bold);
        using var normal = new Font("Segoe UI", 9f);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        // --- 5 thẻ mở ---
        g.DrawString("Thẻ mở", bold, Brushes.Black, 12f, 6f);
        for (int i = 0; i < _state.FaceUpCards.Count; i++)
        {
            var card = _state.FaceUpCards[i];
            var r = new RectangleF(12f + i * 86f, 28f, 78f, 104f);
            var fill = FillOf(card.ColorCode);
            Box(g, r, fill, false);
            DrawFit(g, NameVi(card.ColorCode), 8.5f, TextOn(fill), r);
            _hits.Add((r, "faceup", i, card.ColorCode));
        }

        // --- chồng rút và chồng vé ---
        var d1 = new RectangleF(12f + 5 * 86f + 18f, 28f, 78f, 104f);
        Box(g, d1, Color.FromArgb(60, 90, 140), false);
        g.DrawString($"Chồng rút\n{_state.TrainCardDeck.Count}", small, Brushes.White, d1, center);
        _hits.Add((d1, "traindeck", 0, ""));

        var d2 = new RectangleF(d1.Right + 8f, 28f, 78f, 104f);
        Box(g, d2, Color.FromArgb(150, 100, 50), false);
        g.DrawString($"Chồng vé\n{_state.DestinationTicketDeck.Count}", small, Brushes.White, d2, center);
        _hits.Add((d2, "ticketdeck", 0, ""));
        g.DrawString($"Chồng bỏ: {_state.TrainCardDiscardPile.Count} thẻ", normal, Brushes.Black, 12f, 138f);

        // --- tay bài: lưới 3 x 3 ---
        float x0 = d2.Right + 30f;
        g.DrawString($"Tay bài của {_viewerName}", bold, Brushes.Black, x0, 6f);
        for (int k = 0; k < HandOrder.Length; k++)
        {
            string code = HandOrder[k];
            int count = _viewer.HandCards.Count(c => c.ColorCode == code);
            var r = new RectangleF(x0 + (k % 3) * 86f, 28f + (k / 3) * 46f, 80f, 42f);
            var fill = FillOf(code);
            Box(g, r, fill, count == 0);
            var tb = count == 0 ? Brushes.Gray : TextOn(fill);
            DrawFit(g, NameVi(code), 8.5f, tb, new RectangleF(r.X, r.Y + 1f, r.Width, 16f));
            g.DrawString(count.ToString(), big, tb, new RectangleF(r.X, r.Y + 14f, r.Width, 28f), center);
            _hits.Add((r, "hand", k, code));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _hits.Any(h => h.Rect.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        foreach (var h in _hits)
        {
            if (!h.Rect.Contains(e.Location)) continue;
            switch (h.Kind)
            {
                case "faceup": FaceUpClicked?.Invoke(h.Index); break;
                case "traindeck": TrainDeckClicked?.Invoke(); break;
                case "ticketdeck": TicketDeckClicked?.Invoke(); break;
                case "hand": HandColorClicked?.Invoke(h.Code); break;
            }
            return;
        }
    }
}