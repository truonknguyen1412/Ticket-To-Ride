using TicketToRide.Shared.Enums;
using TicketToRide.Shared.GameLogic;
using TicketToRide.Shared.Models;
using TicketToRide.Shared.Net;

namespace TicketToRide.Server;

public sealed class MatchGameEngine : IGameEngine
{
    static readonly string[] TrainPalette = ["Red", "Blue", "Green", "Yellow"];

    readonly object _sync = new();
    readonly Random _rng = new();
    readonly MapData _map;

    GameState? _gs;
    readonly Dictionary<string, Guid> _sessionToMatchPlayer = new();
    readonly Dictionary<Guid, string> _matchPlayerToSession = new();
    readonly Dictionary<Guid, string> _matchPlayerNames = new();

    public MatchGameEngine(MapData? map = null) => _map = map ?? MapData.Load();

    public int StateVersion { get { lock (_sync) return (int)(_gs?.StateVersion ?? 0); } }
    public string CurrentTurnPlayerId { get { lock (_sync) return _gs == null ? "" : _matchPlayerToSession.GetValueOrDefault(_gs.CurrentPlayerId, ""); } }
    public bool IsSetupTicketsPhase { get { lock (_sync) return _gs?.IsSetupPhase ?? false; } }
    public bool IsGameEnded { get { lock (_sync) return _gs?.IsGameEnded() ?? false; } }

    public void EnsureInitialized(IReadOnlyList<Member> members)
    {
        lock (_sync)
        {
            if (_gs != null || members.Count == 0) return;

            var accountIds = members.Select(m => m.Session.DbAccountId ?? Guid.NewGuid()).ToList();
            var colors = members.Select((_, i) => TrainPalette[i % TrainPalette.Length]).ToList();
            _gs = GameSetup.Create(_map, accountIds, colors, _rng);

            _sessionToMatchPlayer.Clear();
            _matchPlayerToSession.Clear();
            _matchPlayerNames.Clear();

            for (int i = 0; i < members.Count; i++)
            {
                var session = members[i].Session;
                var mp = _gs.Players[i];
                _sessionToMatchPlayer[session.PlayerId] = mp.MatchPlayerId;
                _matchPlayerToSession[mp.MatchPlayerId] = session.PlayerId;
                _matchPlayerNames[mp.MatchPlayerId] = session.PlayerName;
            }
        }
    }

    public object CreateSnapshot() => CreateSnapshotFor(null);

    public object CreateSnapshotFor(string? viewerPlayerId)
    {
        lock (_sync)
        {
            if (_gs == null) return new { stateVersion = 0, initialized = false };
            return BuildSnapshotObject(_gs, viewerPlayerId);
        }
    }

    public void AdvanceTurnSkippingLeftMatch(IReadOnlyList<Member> members)
    {
        lock (_sync)
        {
            if (_gs == null || _gs.IsGameEnded()) return;

            foreach (var m in members)
            {
                if (m.Session.State == ConnState.LeftMatch &&
                    _sessionToMatchPlayer.TryGetValue(m.Session.PlayerId, out var mpId))
                {
                    var p = _gs.Players.FirstOrDefault(x => x.MatchPlayerId == mpId);
                    if (p != null && p.PlayerStatus != PlayerStatus.Left)
                        p.PlayerStatus = PlayerStatus.Left;
                }
            }

            // Nếu người chơi đang có vé chờ chọn (đã rút vé giữa ván) mà hết giờ -> bắt buộc giữ ít nhất 1 vé (chọn vé ít điểm nhất)
            var cur = _gs.Players.FirstOrDefault(x => x.MatchPlayerId == _gs.CurrentPlayerId);
            if (cur != null && cur.PlayerStatus != PlayerStatus.Left && cur.PendingTickets.Count > 0)
            {
                var lowestTicket = cur.PendingTickets.OrderBy(t => t.Points).First();
                var keepRes = TicketRules.KeepTickets(_gs, cur.MatchPlayerId, new[] { lowestTicket.TicketCode });
                if (keepRes.Ok) return;
            }

            _gs.MoveToNextPlayer();
            _gs.IncrementStateVersion();
        }
    }

    /// <summary>
    /// Đánh dấu người chơi rời trận trong GameState (áp dụng cả khi đang SetupPhase hoặc chưa tới lượt họ).
    /// StateVersion đã được tăng bên trong GameState.MarkPlayerLeft.
    /// </summary>
    public (bool Changed, bool GameEnded) MarkPlayerLeft(string playerId)
    {
        lock (_sync)
        {
            if (_gs == null || !_sessionToMatchPlayer.TryGetValue(playerId, out var mpId))
                return (false, false);

            bool changed = _gs.MarkPlayerLeft(mpId);
            return (changed, _gs.IsGameEnded());
        }
    }

    public (bool Ok, string ErrorCode, string ErrorText, object? StateDelta, bool GameEnded) ApplyAction(
        string playerId, Message msg, IReadOnlyList<Member> members)
    {
        lock (_sync)
        {
            EnsureInitialized(members);
            if (_gs == null)
                return (false, ErrorCodes.InternalError, "Không khởi tạo được trạng thái ván đấu", null, false);

            if (!_sessionToMatchPlayer.TryGetValue(playerId, out var matchPlayerId))
                return (false, ErrorCodes.NotInMatch, "Bạn không nằm trong danh sách người chơi của ván", null, false);

            ActionResult res;
            switch (msg.Type)
            {
                case MessageTypes.DrawCard:
                    {
                        var p = msg.ReadPayload<DrawCardPayload>();
                        if (p == null) return (false, ErrorCodes.BadPayload, "Thiếu thông tin rút thẻ tàu", null, false);
                        res = string.Equals(p.Source, "FACE_UP", StringComparison.OrdinalIgnoreCase)
                            ? TrainCardRules.DrawFaceUp(_gs, matchPlayerId, p.Index ?? -1, _rng)
                            : TrainCardRules.DrawFromDeck(_gs, matchPlayerId, _rng);
                        break;
                    }
                case MessageTypes.ClaimRoute:
                    {
                        var p = msg.ReadPayload<ClaimRoutePayload>();
                        if (p == null || string.IsNullOrWhiteSpace(p.RouteCode) || p.CardIds == null)
                            return (false, ErrorCodes.BadPayload, "Thiếu thông tin chiếm tuyến", null, false);
                        res = RouteRules.TryClaim(_gs, matchPlayerId, p.RouteCode, p.CardIds, _rng);
                        break;
                    }
                case MessageTypes.DrawTickets:
                    {
                        res = TicketRules.DrawTickets(_gs, matchPlayerId, _rng);
                        break;
                    }
                case MessageTypes.KeepTickets:
                    {
                        var p = msg.ReadPayload<KeepTicketsPayload>();
                        if (p == null || p.TicketCodes == null)
                            return (false, ErrorCodes.BadPayload, "Thiếu danh sách mã vé giữ lại", null, false);
                        res = TicketRules.KeepTickets(_gs, matchPlayerId, p.TicketCodes);
                        break;
                    }
                default:
                    return (false, ErrorCodes.UnknownType, $"Hành động không hỗ trợ: {msg.Type}", null, false);
            }

            if (!res.Ok)
                return (false, res.ErrorCode, res.Message, null, false);

            bool ended = _gs.IsGameEnded();
            var delta = new StateDeltaDto(
    _gs.StateVersion, playerId, msg.Type, res.TurnEnded,
    CurrentTurnPlayerId, _gs.IsSetupPhase, _gs.IsFinalRound, _gs.RemainingFinalTurns,
    ended ? BuildResults(_gs) : null);

            return (true, "", "", delta, ended);
        }
    }

    public List<ResultRowDto>? GetFinalResults()
    {
        lock (_sync) return (_gs == null || !_gs.IsGameEnded()) ? null : BuildResults(_gs);
    }

    public List<(string PlayerId, PlayerResult Result)>? GetRawFinalResults()
    {
        lock (_sync)
        {
            if (_gs == null || !_gs.IsGameEnded()) return null;
            var raw = GameFlow.GetResults(_gs);
            if (raw == null) return null;
            return raw.Select(r => (
                _matchPlayerToSession.GetValueOrDefault(r.MatchPlayerId, ""),
                r
            )).ToList();
        }
    }

    List<ResultRowDto> BuildResults(GameState gs)
    {
        var raw = GameFlow.GetResults(gs) ?? [];
        return raw.Select(r => new ResultRowDto(
            r.Place,
            _matchPlayerToSession.GetValueOrDefault(r.MatchPlayerId, ""),
            _matchPlayerNames.GetValueOrDefault(r.MatchPlayerId, "Player"),
            r.Total,
            r.RouteScore, r.TicketBonus, r.TicketPenalty,
            r.LongestRouteLength, r.LongestRouteBonus,
            r.CompletedTickets, r.FailedTickets)).ToList();
    }

    object BuildSnapshotObject(GameState gs, string? viewerPlayerId) => new GameSnapshotDto(
    gs.MatchId,
    gs.StateVersion,
    gs.TurnNumber,
    _matchPlayerToSession.GetValueOrDefault(gs.CurrentPlayerId, ""),
    gs.IsSetupPhase,
    gs.IsFinalRound,
    gs.RemainingFinalTurns,
    gs.CardsDrawnThisTurn,
    gs.TrainCardDeck.Count,
    gs.TrainCardDiscardPile.Count,
    gs.DestinationTicketDeck.Count,
    gs.FaceUpCards,
    gs.Routes.Select(r => new RouteDto(
        r.RouteCode, r.CityACode, r.CityBCode, r.ParallelIndex, r.RouteLength, r.ColorCode,
        r.OwnerMatchPlayerId.HasValue
            ? _matchPlayerToSession.GetValueOrDefault(r.OwnerMatchPlayerId.Value)
            : null)).ToList(),
    gs.Players.Select(p =>
    {
        var sid = _matchPlayerToSession.GetValueOrDefault(p.MatchPlayerId, "");
        bool revealSecrets = viewerPlayerId == null || viewerPlayerId == sid;
        return new PlayerSnapshotDto(
            sid, p.MatchPlayerId,
            _matchPlayerNames.GetValueOrDefault(p.MatchPlayerId, "Player"),
            p.TrainColor, p.RouteScore, p.RemainingTrains, p.PlayerStatus.ToString(),
            p.HandCards.Count, p.DestinationTickets.Count, p.PendingTickets.Count,
            revealSecrets ? p.HandCards : [],
            revealSecrets ? p.DestinationTickets : [],
            revealSecrets ? p.PendingTickets : []);
    }).ToList());
}