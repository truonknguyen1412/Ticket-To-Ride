using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Shared.GameLogic;
using TicketToRide.Shared.Models;
namespace TicketToRide.Client.Controls;

/// <summary>Danh sách vé nhiệm vụ của người đang xem; vé đã nối xong có nền xanh.</summary>
public class TicketPanel : Control
{
    GameState? _state;
    Player? _viewer;
    string _viewerName = "";
    Dictionary<string, string> _names = new();

    public TicketPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(247, 243, 230);
    }

    public void SetState(GameState state, Player viewer, string viewerName, MapData map)
    {
        _state = state;
        _viewer = viewer;
        _viewerName = viewerName;
        _names = map.Cities.ToDictionary(c => c.CityCode, c => c.Name);
        Invalidate();
    }

    string Name(string code) => _names.TryGetValue(code, out var n) ? n : code;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_state == null || _viewer == null) return;
        var g = e.Graphics;
        using var bold = new Font("Segoe UI", 10f, FontStyle.Bold);
        using var normal = new Font("Segoe UI", 9f);
        using var green = new SolidBrush(Color.FromArgb(20, 110, 40));
        using var left = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
        using var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };

        g.DrawString($"Vé nhiệm vụ của {_viewerName}", bold, Brushes.Black, 12f, 8f);
        float y = 36f;
        if (_viewer.DestinationTickets.Count == 0)
        {
            g.DrawString("Chưa có vé nào", normal, Brushes.Gray, 12f, y);
            return;
        }
        foreach (var t in _viewer.DestinationTickets)
        {
            bool done = Scoring.IsConnected(_state, _viewer, t.CityACode, t.CityBCode);
            var rect = new RectangleF(8f, y, Width - 16f, 28f);
            using (var bg = new SolidBrush(done ? Color.FromArgb(214, 240, 218) : Color.White))
                g.FillRectangle(bg, rect);
            using (var border = new Pen(done ? Color.FromArgb(90, 170, 100) : Color.FromArgb(200, 200, 200)))
                g.DrawRectangle(border, rect.X, rect.Y, rect.Width, rect.Height);
            var brush = done ? green : Brushes.Black;
            string text = (done ? "Đã nối: " : "") + $"{Name(t.CityACode)} – {Name(t.CityBCode)}";
            g.DrawString(text, normal, brush, new RectangleF(rect.X + 6f, rect.Y, rect.Width - 48f, rect.Height), left);
            g.DrawString(t.Points.ToString(), bold, brush, new RectangleF(rect.Right - 40f, rect.Y, 34f, rect.Height), right);
            y += 32f;
        }
    }
}
