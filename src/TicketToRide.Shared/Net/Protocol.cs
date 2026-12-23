namespace TicketToRide.Shared.Net;

public static class Protocol
{
    public const int Version = 1;
    public const int MaxFrameBytes = 1_048_576;
    public const int HeartbeatSeconds = 15;
    public const int DeadAfterSeconds = 45;
    public const int LobbyGraceSeconds = 30;
    public const int ReadyCheckSeconds = 20;
    public const int MatchPenaltySeconds = 60;
    public const int TurnSeconds = 60;
    public const int OutboxCapacity = 256;
    public const int MinPlayers = 2;
    public const int MaxPlayers = 4;
    public const int MaxProcessedPerPlayer = 200;
    public const int TokenLifetimeHours = 12;
    public const int MaxAuthFailures = 5;
    public const int ForgotCooldownSeconds = 60;
    public const int MaxPlayerNameLength = 20;
    public const int MaxChatLength = 200;
}

public static class MessageTypes
{
    public const string Hello = "HELLO";
    public const string Welcome = "WELCOME";
    public const string Ping = "PING";
    public const string Pong = "PONG";
    public const string Bye = "BYE";
    public const string Ack = "ACK";
    public const string Error = "ERROR";
    public const string Chat = "CHAT";
    public const string ChatMessage = "CHAT_MESSAGE";
    public const string CreateRoom = "CREATE_ROOM";
    public const string JoinRoom = "JOIN_ROOM";
    public const string SetReady = "SET_READY";
    public const string StartGame = "START_GAME";
    public const string LeaveRoom = "LEAVE_ROOM";
    public const string RoomUpdated = "ROOM_UPDATED";
    public const string PlayerConnection = "PLAYER_CONNECTION";
    public const string SyncRequest = "SYNC_REQUEST";
    public const string RecoveryConfirm = "RECOVERY_CONFIRM";

    public const string DrawCard = "DRAW_CARD";
    public const string ClaimRoute = "CLAIM_ROUTE";
    public const string DrawTickets = "DRAW_TICKETS";
    public const string KeepTickets = "KEEP_TICKETS";
    public const string GameSnapshot = "GAME_SNAPSHOT";
    public const string StateUpdate = "STATE_UPDATE";
    public const string GameEnded = "GAME_ENDED";

    public const string FindMatch = "FIND_MATCH";
    public const string CancelMatch = "CANCEL_MATCH";
    public const string MatchStatus = "MATCH_STATUS";
    public const string MatchFound = "MATCH_FOUND";
    public const string ReadyCheckUpdated = "READY_CHECK_UPDATED";
    public const string MatchPenalty = "MATCH_PENALTY";

    public const string AuthRegister = "AUTH_REGISTER";
    public const string AuthLogin = "AUTH_LOGIN";
    public const string AuthForgot = "AUTH_FORGOT";
    public const string AuthLogout = "AUTH_LOGOUT";
    public const string CheckUsername = "CHECK_USERNAME";

    public const string GetProfile = "GET_PROFILE";
    public const string ProfileStats = "PROFILE_STATS";

    public const string FriendList = "FRIEND_LIST";
    public const string FriendAdd = "FRIEND_ADD";
    public const string FriendRespond = "FRIEND_RESPOND";
    public const string FriendRemove = "FRIEND_REMOVE";
    public const string FriendHistory = "FRIEND_HISTORY";
    public const string FriendChat = "FRIEND_CHAT";                 // client gửi: nhắn tin riêng cho bạn
    public const string FriendChatMessage = "FRIEND_CHAT_MESSAGE";  // server đẩy: có tin nhắn riêng từ bạn
    public const string FriendInvite = "FRIEND_INVITE";
    public const string FriendUpdate = "FRIEND_UPDATE";   // server đẩy: có thay đổi bạn bè, hãy tải lại
    public const string RoomInvite = "ROOM_INVITE";       // server đẩy: lời mời vào phòng
}

public static class ErrorCodes
{
    public const string ProfileUnavailable = "PROFILE_UNAVAILABLE";
    public const string RoomInGame = "ROOM_IN_GAME";
    public const string GameEnded = "GAME_ENDED";
    public const string Recovering = "RECOVERING";
    public const string ResumeRejected = "RESUME_REJECTED";
    public const string InternalError = "INTERNAL_ERROR";

    public const string BadMessage = "BAD_MESSAGE";
    public const string UnsupportedVersion = "UNSUPPORTED_VERSION";
    public const string MapVersionMismatch = "MAP_VERSION_MISMATCH";
    public const string HelloRequired = "HELLO_REQUIRED";
    public const string AlreadyHello = "ALREADY_HELLO";
    public const string UnknownType = "UNKNOWN_TYPE";
    public const string BadPayload = "BAD_PAYLOAD";
    public const string RoomNotFound = "ROOM_NOT_FOUND";
    public const string RoomFull = "ROOM_FULL";
    public const string NameTaken = "NAME_TAKEN";
    public const string NotHost = "NOT_HOST";
    public const string NotEnoughPlayers = "NOT_ENOUGH_PLAYERS";
    public const string NotAllReady = "NOT_ALL_READY";
    public const string NotInRoom = "NOT_IN_ROOM";
    public const string AlreadyInRoom = "ALREADY_IN_ROOM";
    public const string AlreadyInQueue = "ALREADY_IN_QUEUE";
    public const string NotInQueue = "NOT_IN_QUEUE";
    public const string MatchBanned = "MATCH_BANNED";

    public const string AuthRequired = "AUTH_REQUIRED";
    public const string AlreadyLoggedIn = "ALREADY_LOGGED_IN";
    public const string TokenInvalid = "TOKEN_INVALID";
    public const string TokenExpired = "TOKEN_EXPIRED";
    public const string AccountExists = "ACCOUNT_EXISTS";
    public const string EmailInvalid = "EMAIL_INVALID";
    public const string TooManyAttempts = "TOO_MANY_ATTEMPTS";
    public const string Cooldown = "COOLDOWN";
    public const string SessionReplaced = "SESSION_REPLACED";
    public const string AuthUnavailable = "AUTH_UNAVAILABLE";
    public const string DbUnavailable = "DB_UNAVAILABLE";
    public const string UserNotFound = "USER_NOT_FOUND";
    public const string NotFriends = "NOT_FRIENDS";
    public const string AlreadyFriends = "ALREADY_FRIENDS";
    public const string FriendPending = "FRIEND_PENDING";
    public const string InviteRejected = "INVITE_REJECTED";

    // ---- Lỗi luật chơi (GameLogic) ----
    public const string InvalidState = "INVALID_STATE";
    public const string NotInMatch = "NOT_IN_MATCH";
    public const string SetupNotDone = "SETUP_NOT_DONE";
    public const string NotYourTurn = "NOT_YOUR_TURN";
    public const string TicketsPending = "TICKETS_PENDING";
    public const string ActionAlreadyTaken = "ACTION_ALREADY_TAKEN";
    public const string RouteNotFound = "ROUTE_NOT_FOUND";
    public const string RouteClaimed = "ROUTE_CLAIMED";
    public const string DoubleRouteBlocked = "DOUBLE_ROUTE_BLOCKED";
    public const string DoubleRouteSamePlayer = "DOUBLE_ROUTE_SAME_PLAYER";
    public const string NotEnoughTrains = "NOT_ENOUGH_TRAINS";
    public const string InvalidCardCount = "INVALID_CARD_COUNT";
    public const string CardsNotInHand = "CARDS_NOT_IN_HAND";
    public const string MixedColors = "MIXED_COLORS";
    public const string WrongColor = "WRONG_COLOR";
    public const string InvalidCard = "INVALID_CARD";
    public const string LocomotiveNotAllowed = "LOCOMOTIVE_NOT_ALLOWED";
    public const string NoCards = "NO_CARDS";
    public const string NoTickets = "NO_TICKETS";
    public const string NoPendingTickets = "NO_PENDING_TICKETS";
    public const string InvalidTicket = "INVALID_TICKET";
    public const string MustKeepOne = "MUST_KEEP_ONE";
    public const string PlayerLeft = "PLAYER_LEFT";
    public const string TurnLimitReached = "TURN_LIMIT_REACHED";
}
public static class FriendStatus
{
    public const string Offline = "OFFLINE";
    public const string Online = "ONLINE";
    public const string InRoom = "IN_ROOM";
    public const string InGame = "IN_GAME";
}

public static class WireStatus
{
    public const string Lobby = "LOBBY";
    public const string InGame = "IN_GAME";
    public const string Ended = "ENDED";

    public const string Connected = "CONNECTED";
    public const string Disconnected = "DISCONNECTED";
    public const string LeftMatch = "LEFT_MATCH";
}