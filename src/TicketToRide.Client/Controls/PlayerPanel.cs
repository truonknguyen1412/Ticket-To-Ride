using System;
using System.Collections.Generic;
using System.Text;
using System.Drawing.Drawing2D;
using TicketToRide.Shared.Enums;
using TicketToRide.Shared.Models;
using System.ComponentModel;

namespace TicketToRide.Client.Controls;
/// <summary>Bảng người chơi: màu, điểm, toa còn lại, số thẻ và vé, và ai đang tới lượt.</summary>
public class PlayerPanel : Control
{
    GameState? _state;

    /// <summary>Cách lấy tên hiển thị của người chơi (sau này lấy từ server).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<Player, int, string> NameOf { get; set; } = (p, i) => $"Người chơi {i + 1}";

    public PlayerPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                 | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(247, 243, 230);
    }

    public void SetState(GameState state)
    {
        _state = state;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_state == null) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using var titleFont = new Font("Segoe UI", 12f, FontStyle.Bold);
        using var boldFont = new Font("Segoe UI", 10f, FontStyle.Bold);
        using var normalFont = new Font("Segoe UI", 9f);
        using var gold = new SolidBrush(Color.FromArgb(180, 120, 0));
        using var red = new SolidBrush(Color.FromArgb(190, 40, 40));

        float y = 10f;
        g.DrawString($"Lượt {_state.TurnNumber}", titleFont, Brushes.Black, 12f, y);
        y += 30f;
        if (_state.IsGameEnded())
        {
            g.DrawString("Ván đã kết thúc", boldFont, red, 12f, y);
            y += 26f;
        }
        else if (_state.IsFinalRound)
        {
            g.DrawString($"Vòng cuối: còn {_state.RemainingFinalTurns} lượt", boldFont, red, 12f, y);
            y += 26f;
        }
        y += 6f;

        int idx = 0;
        foreach (var p in _state.Players)
        {
            bool isCurrent = p.MatchPlayerId == _state.CurrentPlayerId && !_state.IsGameEnded();
            var rect = new RectangleF(8f, y, Width - 16f, 86f);

            using (var bg = new SolidBrush(isCurrent ? Color.FromArgb(255, 247, 214) : Color.White))
                g.FillRectangle(bg, rect);
            using (var border = new Pen(isCurrent ? Color.FromArgb(230, 170, 20) : Color.FromArgb(200, 200, 200), isCurrent ? 3f : 1f))
                g.DrawRectangle(border, rect.X, rect.Y, rect.Width, rect.Height);

            using (var swatch = new SolidBrush(MapCanvas.ColorOf(p.TrainColor)))
                g.FillEllipse(swatch, rect.X + 10f, rect.Y + 10f, 24f, 24f);
            g.DrawEllipse(Pens.Black, rect.X + 10f, rect.Y + 10f, 24f, 24f);

            g.DrawString(NameOf(p, idx), boldFont, Brushes.Black, rect.X + 42f, rect.Y + 6f);
            if (p.PlayerStatus == PlayerStatus.Left)
                g.DrawString("Đã rời trận", normalFont, red, rect.X + 42f, rect.Y + 26f);
            else if (isCurrent)
                g.DrawString("Đang tới lượt", normalFont, gold, rect.X + 42f, rect.Y + 26f);

            g.DrawString($"Điểm tuyến: {p.RouteScore}     Toa còn: {p.RemainingTrains}", normalFont, Brushes.Black, rect.X + 10f, rect.Y + 48f);
            g.DrawString($"Thẻ tàu: {p.HandCards.Count}     Vé nhiệm vụ: {p.DestinationTickets.Count}", normalFont, Brushes.Black, rect.X + 10f, rect.Y + 64f);

            y += 94f;
            idx++;
        }
    }
}