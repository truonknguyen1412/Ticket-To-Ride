using System;
using System.Collections.Generic;
using System.Text;
using TicketToRide.Client.Controls;
using TicketToRide.Client.Utils;
using TicketToRide.ClientCore;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;
using NetMessage = TicketToRide.Shared.Net.Message;

namespace TicketToRide.Client.Forms;

/// <summary>Bạn bè: kết bạn bằng tên chính xác, lời mời, trạng thái online, lịch sử đấu, mời vào phòng.</summary>
public class FriendsForm : Form
{
    private readonly GameClient _client;
    private readonly Func<bool> _canInvite;
    private readonly TextBox _txtName = new();
    private readonly Button _btnAdd = new();
    private readonly Label _lblStatus = new();
    private readonly FlowLayoutPanel _list = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 8000 };
    private int _seq;
    private string _lastSig = "";

    public FriendsForm(GameClient client, Func<bool> canInvite)
    {
        _client = client;
        _canInvite = canInvite;

        Text = "Bạn bè";
        ClientSize = new Size(760, 620);
        MinimumSize = new Size(700, 480);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        BackColor = Theme.Cream;
        Font = Theme.Body(10F);

        // ---- tiêu đề
        var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Theme.Navy };
        header.Controls.Add(new Label
        {
            Text = "BẠN BÈ",
            Dock = DockStyle.Fill,
            Padding = new Padding(24, 0, 0, 0),
            Font = Theme.Title(18F),
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleLeft
        });
        header.Controls.Add(new Panel { Dock = DockStyle.Bottom, Height = 5, BackColor = Theme.Gold });

        // ---- ô thêm bạn
        var addBar = new Panel { Dock = DockStyle.Top, Height = 78 };
        addBar.Controls.Add(new Label
        {
            Text = "Nhập chính xác tên người chơi để gửi lời mời kết bạn",
            Font = Theme.Body(9.5F),
            ForeColor = Theme.Muted,
            Location = new Point(20, 4),
            AutoSize = true
        });
        _txtName.MaxLength = 20;
        _txtName.Font = Theme.Body(11F);
        _txtName.PlaceholderText = "Tên người chơi";
        _txtName.BorderStyle = BorderStyle.None;
        _txtName.BackColor = Color.White;
        _txtName.ForeColor = Theme.Ink;
        _txtName.Dock = DockStyle.Fill;

        var nameBox = new Panel { Location = new Point(20, 32), Size = new Size(400, 36), BackColor = Theme.Ink, Padding = new Padding(2) };
        var nameInner = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(8, 6, 8, 0) };
        nameInner.Controls.Add(_txtName);
        nameBox.Controls.Add(nameInner);

        _btnAdd.Text = "+ KẾT BẠN";
        _btnAdd.Location = new Point(432, 32);
        _btnAdd.Size = new Size(130, 36);
        Theme.StyleButton(_btnAdd, Theme.Forest);
        _btnAdd.Font = Theme.Body(10F, FontStyle.Bold);
        _btnAdd.Click += async (_, _) => await AddAsync();
        addBar.Controls.Add(nameBox);
        addBar.Controls.Add(_btnAdd);
        nameBox.BringToFront();
        _btnAdd.BringToFront();
        AcceptButton = _btnAdd;

        // ---- dòng thông báo
        _lblStatus.Dock = DockStyle.Top;
        _lblStatus.Height = 28;
        _lblStatus.Padding = new Padding(20, 0, 0, 0);
        _lblStatus.Font = Theme.Body(9.5F);
        _lblStatus.TextAlign = ContentAlignment.MiddleLeft;

        // ---- danh sách
        _list.Dock = DockStyle.Fill;
        _list.AutoScroll = true;
        _list.FlowDirection = FlowDirection.TopDown;
        _list.WrapContents = false;
        _list.BackColor = Theme.Cream;
        _list.Padding = new Padding(16, 8, 16, 8);
        _list.Resize += (_, _) =>
        {
            foreach (Control c in _list.Controls) c.Width = RowWidth;
        };

        // thứ tự Add: Fill trước, các ô Top sau (ô Add sau cùng nằm trên cùng)
        Controls.Add(_list);
        Controls.Add(_lblStatus);
        Controls.Add(addBar);
        Controls.Add(header);

        _client.MessageReceived += OnServerMessage;
        _timer.Tick += async (_, _) => await RefreshAsync();
        Shown += async (_, _) =>
        {
            _timer.Start();
            await RefreshAsync();
        };
        FormClosed += (_, _) =>
        {
            _timer.Stop();
            _timer.Dispose();
            _client.MessageReceived -= OnServerMessage;
        };

        Theme.FixTextRendering(this);
    }

    private int RowWidth =>
        Math.Max(420, _list.ClientSize.Width - _list.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);

    private void OnServerMessage(NetMessage msg)
    {
        if (msg.Type == MessageTypes.FriendUpdate) _ = RefreshAsync();
    }

    private void SetStatus(string text, bool isError)
    {
        if (IsDisposed) return;
        _lblStatus.ForeColor = isError ? Theme.Red : Theme.Forest;
        _lblStatus.Text = text;
    }

    // =====================================================================
    // TẢI & VẼ DANH SÁCH
    // =====================================================================

    private async Task RefreshAsync()
    {
        int mine = ++_seq;
        try
        {
            var data = await _client.GetFriendsAsync();
            if (IsDisposed || mine != _seq) return;

            // Không vẽ lại nếu dữ liệu không đổi (tránh mất thao tác click khi timer chạy)
            var sig = System.Text.Json.JsonSerializer.Serialize(data) + _canInvite();
            if (sig == _lastSig) return;
            _lastSig = sig;
            Render(data);
        }
        catch (Exception ex)
        {
            if (!IsDisposed && mine == _seq) SetStatus(ex.Message, true);
        }
    }

    private void Render(FriendListPayload d)
    {
        _list.SuspendLayout();
        foreach (var c in _list.Controls.Cast<Control>().ToList())
        {
            _list.Controls.Remove(c);
            c.Dispose();
        }

        if (d.Incoming.Count > 0)
        {
            AddHeading($"LỜI MỜI KẾT BẠN ({d.Incoming.Count})");
            foreach (var r in d.Incoming) _list.Controls.Add(BuildRequestRow(r, true));
        }

        AddHeading($"BẠN BÈ ({d.Friends.Count})");
        if (d.Friends.Count == 0)
            AddNote("Chưa có bạn bè nào. Hãy nhập chính xác tên một người chơi ở phía trên để gửi lời mời.");
        foreach (var f in d.Friends) _list.Controls.Add(BuildFriendRow(f));

        if (d.Outgoing.Count > 0)
        {
            AddHeading($"ĐÃ GỬI LỜI MỜI ({d.Outgoing.Count})");
            foreach (var r in d.Outgoing) _list.Controls.Add(BuildRequestRow(r, false));
        }

        Theme.FixTextRendering(_list);
        _list.ResumeLayout();
    }

    private void AddHeading(string text) => _list.Controls.Add(new Label
    {
        Text = text,
        Width = RowWidth,
        Height = 34,
        Font = Theme.Title(11F),
        ForeColor = Theme.Ink,
        TextAlign = ContentAlignment.BottomLeft,
        Margin = new Padding(0, 8, 0, 2)
    });

    private void AddNote(string text) => _list.Controls.Add(new Label
    {
        Text = text,
        Width = RowWidth,
        Height = 56,
        Font = Theme.Body(10F),
        ForeColor = Theme.Muted,
        TextAlign = ContentAlignment.MiddleLeft
    });

    private Panel NewRow(int height)
    {
        var row = new Panel
        {
            Width = RowWidth,
            Height = height,
            BackColor = Theme.Paper,
            Margin = new Padding(0, 0, 0, 8)
        };
        row.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Ink, 2);
            e.Graphics.DrawRectangle(pen, 1, 1, row.Width - 3, row.Height - 3);
        };
        return row;
    }

    private static Label MakeLabel(string text, Font font, Color color, Point loc, Size size) => new()
    {
        Text = text,
        Font = font,
        ForeColor = color,
        Location = loc,
        Size = size,
        AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft,
        BackColor = Color.Transparent
    };

    /// <summary>Thêm nút vào hàng, xếp từ phải sang trái (x giảm dần).</summary>
    private static Button RightButton(Panel row, string text, Color back, int width, ref int x)
    {
        var b = new Button
        {
            Text = text,
            Size = new Size(width, 32),
            Anchor = AnchorStyles.Top | AnchorStyles.Right
        };
        Theme.StyleButton(b, back);
        b.Font = Theme.Body(9F, FontStyle.Bold);
        x -= width;
        b.Location = new Point(x, (row.Height - 32) / 2);
        x -= 8;
        row.Controls.Add(b);
        return b;
    }

    private Panel BuildFriendRow(FriendEntryPayload f)
    {
        var row = NewRow(64);
        row.Controls.Add(new CircleAvatar
        {
            Initial = f.Username,
            IsDecorative = true,
            Cursor = Cursors.Default,
            BackColor = Theme.Paper,
            Size = new Size(52, 52),
            Location = new Point(8, 6)
        });
        row.Controls.Add(MakeLabel(f.Username, Theme.Title(12F), Theme.Ink, new Point(68, 8), new Size(185, 26)));
        row.Controls.Add(MakeLabel($"{f.RankPoints} điểm · {RankRules.GetTierName(f.RankPoints)}",
            Theme.Body(9.5F), Theme.Muted, new Point(68, 34), new Size(185, 22)));

        var (statusText, statusColor) = f.Status switch
        {
            FriendStatus.Online => ("● Trực tuyến", Theme.Forest),
            FriendStatus.InRoom => ("● Trong phòng", Theme.Gold),
            FriendStatus.InGame => ("● Đang chơi", Theme.Red),
            _ => ("● Ngoại tuyến", Theme.Muted)
        };
        row.Controls.Add(MakeLabel(statusText, Theme.Body(10F, FontStyle.Bold), statusColor,
            new Point(260, 20), new Size(140, 24)));

        int x = row.Width - 12;

        var del = RightButton(row, "Xóa", Theme.Red, 60, ref x);
        del.Click += async (_, _) =>
        {
            var ask = MessageBox.Show(this, $"Xóa \"{f.Username}\" khỏi danh sách bạn bè?", "Xóa bạn",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ask == DialogResult.Yes)
                await RunAsync(() => _client.RemoveFriendAsync(f.AccountId), "Đã xóa khỏi danh sách bạn bè.");
        };

        var hist = RightButton(row, "Lịch sử", Theme.Navy, 84, ref x);
        hist.Click += async (_, _) => await ShowHistoryAsync(f);
        var chat = RightButton(row, "Nhắn tin", Theme.Gold, 84, ref x);
        chat.ForeColor = Theme.Ink;
        chat.Enabled = f.Status == FriendStatus.Online || f.Status == FriendStatus.InRoom;
        chat.Click += (_, _) => FriendChatForm.OpenWith(_client, f.AccountId, f.Username, Owner ?? this);

        if (_canInvite())
        {
            var inv = RightButton(row, "Mời", Theme.Forest, 64, ref x);
            inv.Enabled = f.Status == FriendStatus.Online;
            inv.Click += async (_, _) =>
                await RunAsync(() => _client.InviteFriendAsync(f.AccountId), $"Đã gửi lời mời tới {f.Username}.");
        }
        return row;
    }

    private Panel BuildRequestRow(FriendRequestEntryPayload r, bool incoming)
    {
        var row = NewRow(60);
        row.Controls.Add(new CircleAvatar
        {
            Initial = r.Username,
            IsDecorative = true,
            Cursor = Cursors.Default,
            BackColor = Theme.Paper,
            Size = new Size(48, 48),
            Location = new Point(8, 6)
        });
        row.Controls.Add(MakeLabel(r.Username, Theme.Title(12F), Theme.Ink, new Point(64, 8), new Size(260, 24)));
        row.Controls.Add(MakeLabel(
            incoming ? $"{r.RankPoints} điểm · {RankRules.GetTierName(r.RankPoints)} · muốn kết bạn với bạn"
                     : "Đang chờ đối phương chấp nhận",
            Theme.Body(9.5F), Theme.Muted, new Point(64, 32), new Size(300, 20)));

        int x = row.Width - 12;
        if (incoming)
        {
            var no = RightButton(row, "Từ chối", Theme.Red, 84, ref x);
            no.Click += async (_, _) =>
                await RunAsync(() => _client.RespondFriendAsync(r.AccountId, false), "Đã từ chối lời mời.");
            var ok = RightButton(row, "Chấp nhận", Theme.Forest, 104, ref x);
            ok.Click += async (_, _) =>
                await RunAsync(() => _client.RespondFriendAsync(r.AccountId, true), $"Bạn và {r.Username} đã là bạn bè.");
        }
        else
        {
            var cancel = RightButton(row, "Hủy", Theme.Muted, 70, ref x);
            cancel.Click += async (_, _) =>
                await RunAsync(() => _client.RemoveFriendAsync(r.AccountId), "Đã hủy lời mời.");
        }
        return row;
    }

    // =====================================================================
    // HÀNH ĐỘNG
    // =====================================================================

    private async Task RunAsync(Func<Task> action, string okText)
    {
        try
        {
            await action();
            SetStatus(okText, false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
            return;
        }
        await RefreshAsync();
    }

    private async Task AddAsync()
    {
        var name = _txtName.Text.Trim();
        if (name.Length == 0)
        {
            SetStatus("Hãy nhập chính xác tên người chơi.", true);
            return;
        }

        _btnAdd.Enabled = false;
        try
        {
            var text = await _client.AddFriendAsync(name);
            _txtName.Clear();
            SetStatus(text, false);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
            return;
        }
        finally
        {
            if (!IsDisposed) _btnAdd.Enabled = true;
        }
        await RefreshAsync();
    }

    private async Task ShowHistoryAsync(FriendEntryPayload f)
    {
        FriendHistoryPayload h;
        try { h = await _client.GetFriendHistoryAsync(f.AccountId); }
        catch (Exception ex)
        {
            SetStatus(ex.Message, true);
            return;
        }
        if (IsDisposed) return;

        using var dlg = new Form
        {
            Text = $"Lịch sử đấu của {h.Username}",
            ClientSize = new Size(560, 440),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            BackColor = Theme.Cream,
            Font = Theme.Body(10F)
        };

        var top = new Panel { Dock = DockStyle.Top, Height = 78, BackColor = Theme.Navy };
        top.Controls.Add(new Label
        {
            Text = h.Username,
            Font = Theme.Title(15F),
            ForeColor = Color.White,
            Location = new Point(20, 10),
            Size = new Size(520, 30),
            AutoEllipsis = true
        });
        top.Controls.Add(new Label
        {
            Text = $"{h.RankPoints} điểm · {RankRules.GetTierName(h.RankPoints)}",
            Font = Theme.Body(10F),
            ForeColor = Theme.GoldLight,
            Location = new Point(20, 44),
            Size = new Size(520, 24)
        });

        Control body;
        if (h.History.Count == 0)
        {
            body = new Label
            {
                Dock = DockStyle.Fill,
                Text = "Người chơi này chưa có trận đấu nào.",
                Font = Theme.Body(11F),
                ForeColor = Theme.Muted,
                TextAlign = ContentAlignment.MiddleCenter
            };
        }
        else
        {
            var lv = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                BackColor = Theme.Paper,
                ForeColor = Theme.Ink,
                BorderStyle = BorderStyle.None,
                HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            lv.Columns.Add("Kết quả", 80);
            lv.Columns.Add("Chế độ", 110);
            lv.Columns.Add("Hạng", 70);
            lv.Columns.Add("Điểm", 110);
            lv.Columns.Add("Thời gian", 160);

            foreach (var m in h.History)
            {
                bool won = m.Placement == 1;
                string delta = m.RankPointsChange > 0 ? $" (+{m.RankPointsChange})"
                             : m.RankPointsChange < 0 ? $" ({m.RankPointsChange})" : "";
                var item = new ListViewItem(won ? "Thắng" : "Thua")
                {
                    ForeColor = won ? Theme.Forest : Theme.Red
                };
                item.SubItems.Add(m.Mode);
                item.SubItems.Add($"Hạng {m.Placement}");
                item.SubItems.Add($"{m.FinalScore}đ{delta}");
                item.SubItems.Add(m.EndedAtUtc.HasValue
                    ? m.EndedAtUtc.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
                    : "Vừa xong");
                lv.Items.Add(item);
            }
            body = lv;
        }

        dlg.Controls.Add(body);
        dlg.Controls.Add(top);
        Theme.FixTextRendering(dlg);
        dlg.ShowDialog(this);
    }
}