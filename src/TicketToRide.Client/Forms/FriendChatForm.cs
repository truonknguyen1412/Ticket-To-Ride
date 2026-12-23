using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Client.Utils;
using TicketToRide.ClientCore;
using TicketToRide.Shared.Net;

namespace TicketToRide.Client.Forms;

/// <summary>Cửa sổ nhắn tin riêng với một người bạn (lịch sử chỉ lưu trong lúc cửa sổ còn mở).</summary>
public class FriendChatForm : Form
{
    private static readonly Dictionary<string, FriendChatForm> _open = new();

    private readonly GameClient _client;
    private readonly string _friendId;
    private readonly RichTextBox _log = new();
    private readonly TextBox _input = new();

    /// <summary>Mở cửa sổ chat với bạn (nếu đã mở thì đưa lên trước).</summary>
    public static void OpenWith(GameClient client, string friendId, string friendName, IWin32Window owner)
    {
        var f = GetOrCreate(client, friendId, friendName, owner);
        f.Activate();
    }

    /// <summary>Nhận tin từ server: tự mở cửa sổ (không giành focus) rồi hiện tin nhắn.</summary>
    /// <summary>Nếu cửa sổ chat với người này đang mở thì hiện tin vào đó. Không tự mở cửa sổ mới.</summary>
    public static bool TryDeliver(FriendChatMessagePayload m)
    {
        if (!_open.TryGetValue(m.FromAccountId, out var f) || f.IsDisposed) return false;
        f.Append(m.FromName, m.Text, Theme.Navy);
        return true;
    }

    private static FriendChatForm GetOrCreate(GameClient client, string id, string name, IWin32Window owner)
    {
        if (_open.TryGetValue(id, out var f) && !f.IsDisposed) return f;
        f = new FriendChatForm(client, id, name);
        _open[id] = f;
        f.Show(owner);
        return f;
    }

    private FriendChatForm(GameClient client, string friendId, string friendName)
    {
        _client = client;
        _friendId = friendId;

        Text = "Trò chuyện với " + friendName;
        ClientSize = new Size(420, 480);
        MinimumSize = new Size(320, 320);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        BackColor = Theme.Cream;
        Font = Theme.Body(10F);

        var header = new Label
        {
            Text = friendName,
            Dock = DockStyle.Top,
            Height = 44,
            BackColor = Theme.Navy,
            ForeColor = Color.White,
            Font = Theme.Title(13F),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(14, 0, 0, 0)
        };

        _log.Dock = DockStyle.Fill;
        _log.ReadOnly = true;
        _log.BackColor = Theme.Paper;
        _log.BorderStyle = BorderStyle.None;
        _log.DetectUrls = false;
        _log.HideSelection = false;

        _input.Dock = DockStyle.Fill;
        _input.MaxLength = Protocol.MaxChatLength;
        _input.Font = Theme.Body(10.5F);
        _input.PlaceholderText = "Nhập tin nhắn rồi nhấn Enter...";

        var btnSend = new Button { Text = "Gửi", Dock = DockStyle.Right, Width = 70 };
        Theme.StyleButton(btnSend, Theme.Forest);
        btnSend.Click += async (_, _) => await SendAsync();
        AcceptButton = btnSend;

        var bar = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(6) };
        bar.Controls.Add(_input);
        bar.Controls.Add(btnSend);

        Controls.Add(_log);
        Controls.Add(bar);
        Controls.Add(header);

        Shown += (_, _) => _input.Focus();
        FormClosed += (_, _) => _open.Remove(_friendId);
        Theme.FixTextRendering(this);
    }

    private async Task SendAsync()
    {
        string text = _input.Text.Trim();
        if (text.Length == 0) return;
        _input.Clear();
        try
        {
            await _client.SendFriendChatAsync(_friendId, text);
            Append("Bạn", text, Theme.Forest);
        }
        catch (Exception ex)
        {
            Append("Hệ thống", "Không gửi được: " + ex.Message, Theme.Red);
        }
    }

    private void Append(string name, string text, Color color)
    {
        _log.SelectionStart = _log.TextLength;
        _log.SelectionFont = Theme.Body(9.5F, FontStyle.Bold);
        _log.SelectionColor = color;
        _log.AppendText(name + ": ");
        _log.SelectionFont = Theme.Body(9.5F);
        _log.SelectionColor = Theme.Ink;
        _log.AppendText(text + "\n");
        _log.ScrollToCaret();
    }
}
