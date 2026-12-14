using System.Text;
using TicketToRide.Server;

// Để PowerShell hiển thị đúng tiếng Việt
Console.OutputEncoding = Encoding.UTF8;

// Cách chạy:
//   $env:FIREBASE_API_KEY = "<Web API key của dự án Firebase>"
//   $env:SQLSERVER_CONNECTION = "<chuỗi kết nối SQL Server>"   (bỏ qua thì dùng LocalDB mặc định)
//   dotnet run --project src/TicketToRide.Server -- [cổng] [--dev] [--firebase-key=KEY] [--sql=CHUỖI_KẾT_NỐI]
var port = 5000;
var dev = false;
var key = Environment.GetEnvironmentVariable("FIREBASE_API_KEY");
var sql = Environment.GetEnvironmentVariable("SQLSERVER_CONNECTION");
foreach (var arg in args)
{
    if (arg == "--dev") dev = true;
    else if (arg.StartsWith("--firebase-key=", StringComparison.Ordinal)) key = arg["--firebase-key=".Length..];
    else if (arg.StartsWith("--sql=", StringComparison.Ordinal)) sql = arg["--sql=".Length..];
    else if (int.TryParse(arg, out var p)) port = p;
}

var log = new ServerLogger();
var options = new ServerOptions
{
    Port = port,
    AllowAnonymous = dev,
    FirebaseApiKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim(),
    SqlConnectionString = string.IsNullOrWhiteSpace(sql) ? ServerOptions.DefaultSqlConnection : sql.Trim(),
};

var server = new GameServer(options, log);
server.Start();

log.Info("HE THONG", "Gõ /help để xem các lệnh quản trị Server, hoặc /stop để dừng server...");
while (server.ExecuteConsoleCommand(Console.ReadLine())) { }
server.Stop();