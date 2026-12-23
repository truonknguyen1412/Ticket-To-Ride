namespace TicketToRide.Shared.Net;

public record HelloPayload(string? PlayerName, string? ResumeToken, string? MapVersion);
public record WelcomePayload(
    string PlayerId,
    string ResumeToken,
    string? PlayerName = null,
    string? Email = null,
    int? ExpiresInSeconds = null,
    string? ActiveRoomCode = null,
    string? ActiveRoomStatus = null);

public record AuthLoginPayload(string? IdToken);
public record AuthRegisterPayload(string? IdToken, string? Username);
public record AuthForgotPayload(string? Email);
public record AuthAckPayload(string Message);
public record CheckUsernamePayload(string? Username);

public record JoinRoomPayload(string? RoomCode);
public record SetReadyPayload(bool Ready);
public record AckPayload(string? RoomCode);
public record ErrorPayload(string Code, string Message);

public record FindMatchPayload(bool IsRanked);
public record MatchStatusPayload(bool IsRanked, int QueuedCount, int NeededPlayers, int ElapsedSeconds);
public record MatchFoundPayload(string RoomCode, bool IsRanked, List<PlayerPublic> Players);
public record ReadyCheckUpdatedPayload(string RoomCode, bool IsRanked, int RemainingSeconds, List<PlayerPublic> Players);
public record MatchPenaltyPayload(int RemainingSeconds, string Message);

public record PlayerPublic(string PlayerId, string Name, string Status, bool Ready, bool IsHost);
public record RoomUpdatedPayload(string RoomCode, string Status, string HostId, List<PlayerPublic> Players);
public record PlayerConnectionPayload(string PlayerId, string Status);

public record MatchHistoryItemPayload(
    int Placement,
    int FinalScore,
    int RankPointsChange,
    string Mode,
    DateTime? EndedAtUtc);

public record ProfileStatsPayload(
    int RankPoints,
    int Reputation,
    List<MatchHistoryItemPayload>? History = null);

public record DrawCardPayload(string Source, int? Index = null); // "DECK" | "FACE_UP"
public record ClaimRoutePayload(string RouteCode, List<Guid> CardIds);
public record KeepTicketsPayload(List<string> TicketCodes);
public record SyncRequestPayload(long StateVersion);
public record ChatPayload(string? Text);
public record ChatMessagePayload(string PlayerId, string Name, string Text, DateTime SentAtUtc);
public record FriendAddPayload(string? Username);
public record FriendTargetPayload(string? AccountId);
public record FriendChatPayload(string? AccountId, string? Text);
public record FriendChatMessagePayload(string FromAccountId, string FromName, string Text, DateTime SentAtUtc);
public record FriendRespondPayload(string? AccountId, bool Accept);
public record FriendEntryPayload(string AccountId, string Username, int RankPoints, string Status);
public record FriendRequestEntryPayload(string AccountId, string Username, int RankPoints);
public record FriendListPayload(
    List<FriendEntryPayload> Friends,
    List<FriendRequestEntryPayload> Incoming,
    List<FriendRequestEntryPayload> Outgoing);
public record FriendHistoryPayload(string Username, int RankPoints, List<MatchHistoryItemPayload> History);
public record RoomInvitePayload(string FromName, string RoomCode);