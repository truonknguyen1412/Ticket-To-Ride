using System;
using System.Collections.Generic;
using System.Text;
namespace TicketToRide.Client.Utils;

/// <summary>Nhớ email đăng nhập gần nhất. KHÔNG bao giờ lưu mật khẩu.</summary>
public static class RememberedLogin
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TicketToRideVN", "last_email.txt");

    public static string LoadEmail()
    {
        try { return File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() : ""; }
        catch { return ""; }
    }

    public static void SaveEmail(string? email)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, email?.Trim() ?? "");
        }
        catch
        {
            // không ghi được thì bỏ qua, không ảnh hưởng đăng nhập
        }
    }
}