using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Burbuja.Realtime.Abstractions;
using Burbuja.Realtime.Transport;
using Microsoft.Extensions.Logging;

namespace Burbuja.Realtime.Lobbies;

/// <summary>Who hosts a lobby: told when a player's seat is gone and when the lobby has closed.</summary>
internal interface ILobbyObserver
{
    void SeatReleased(Lobby lobby, string playerId);

    void Closed(Lobby lobby);

    bool TryReserveResource(Lobby lobby, string resource, int units) => false;
}

/// <summary>
/// One dedicated lobby: its seats, its lifecycle and the loop that runs its <see cref="IGameSession"/>.
///
/// <para><b>One lock, one thread of game code.</b> Every mutation happens under the lobby's own lock, and the
/// session is only called from <see cref="Step"/>. Transports never call the session: they enqueue what they
/// received, and the next step drains it before it ticks. A reservation or an admission takes the same lock
/// briefly, so a seat count is never read half-updated, and the game sees a strictly ordered stream of joins,
/// messages, ticks and leaves without locking anything itself.</para>
///
/// <para><b>Time is passed in.</b> <see cref="Step"/> takes <c>now</c>, so the runner uses the host's
/// <see cref="TimeProvider"/> and a test drives the whole lifecycle deterministically.</para>
/// </summary>
public sealed class Lobby
{
    /// <summary>The slowest step any lobby takes, so
    /// countdowns and reservation expiry stay responsive at low tick rates.</summary>
    internal static readonly TimeSpan MaxStepInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Ticks one step may run to catch up after a stall. Beyond that the lobby drops ticks rather
    /// than spiral: a late tick is worse than a skipped one in an action game.</summary>
    internal const int MaxCatchUpTicks = 5;

    /// <summary>How often <see cref="Performance"/> is republished, in lobby time.</summary>
    internal static readonly TimeSpan PerformanceWindow = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly ConcurrentQueue<Inbound> _inbox = new();
    private readonly Dictionary<string, Seat> _seats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private long _nextSeatVersion;
    private readonly List<(string PlayerId, string Reason)> _pendingKicks = [];
    private readonly ILobbyObserver _observer;
    private readonly ILogger _log;
    private readonly LobbyLimits _limits;
    private readonly IGameSession _session;
    private readonly SessionContext _context;
    private readonly string? _publicUrl;
    private readonly TimeSpan _tickInterval;
    private readonly int _minPlayersToStart;
    private readonly JsonSerializerOptions _json;
    private List<RealtimePlayer>? _roster;
    private MatchResult? _pendingEnd;
    private bool _lobbyChanged;
    private DateTimeOffset _now;
    private DateTimeOffset _nextTickAt;
    private DateTimeOffset _closeAt;
    private DateTimeOffset? _emptySince;
    private volatile LobbyState _state = LobbyState.Open;
    private int _seatCount;
    private readonly Dictionary<string, int> _resourceClaims = new(StringComparer.Ordinal);
    private bool _acceptsNewPlayers = true;

    // Performance: cumulative counters plus one window of timings, published as an immutable record so the
    // balancer and operators read it without the lock.
    private LobbyPerformance _performance = LobbyPerformance.Idle;
    private DateTimeOffset _windowStart;
    private TimeSpan _windowBusy;
    private TimeSpan _windowTickTime;
    private TimeSpan _windowTickMax;
    private int _windowTicks;
    private long _overruns;
    private long _droppedTicks;
    private bool _overrunLogged;

    internal Lobby(LobbySpec spec, LobbyLimits limits, DateTimeOffset now, ILobbyObserver observer, ILogger log)
    {
        Id = spec.LobbyId;
        Game = spec.Game;
        Rules = spec.Game.Rules;
        NodeId = spec.NodeId;
        ServerId = spec.ServerId;
        Region = spec.Region;
        Visibility = spec.Visibility;
        Origin = spec.Origin;
        JoinCode = spec.JoinCode;
        Settings = spec.Settings;
        CreatedAt = now;
        _publicUrl = spec.PublicUrl;
        _limits = limits;
        _observer = observer;
        _log = log;
        _now = now;
        _emptySince = now;
        _windowStart = now;
        _json = spec.Game.SerializerOptions ?? RealtimeJson.Default;
        _tickInterval = Rules.TickRate > 0 ? TimeSpan.FromSeconds(1.0 / Rules.TickRate) : TimeSpan.Zero;
        int stepRate = Math.Max(Rules.TickRate, Rules.MinimumStepRate);
        var interval = stepRate > 0 ? TimeSpan.FromSeconds(1.0 / stepRate) : MaxStepInterval;
        StepInterval = interval < MaxStepInterval ? interval : MaxStepInterval;
        _context = new SessionContext(this, new Random(spec.Seed));
        _session = spec.Game.CreateSession(new GameSessionOptions(Id, GameId, Settings, spec.Seed))
            ?? throw new InvalidOperationException($"Game '{GameId}' created no session.");
        _minPlayersToStart = Math.Clamp(_session.MinPlayersToStart ?? Rules.MinPlayers, 1, Rules.MinPlayers);
        _acceptsNewPlayers = _session.AcceptsNewPlayers;
    }

    public string Id { get; }
    public IRealtimeGame Game { get; }
    public string GameId => Game.Id;
    public GameRules Rules { get; }
    public string NodeId { get; }
    public string ServerId { get; }
    public string Region { get; }
    public LobbyVisibility Visibility { get; }
    public LobbyOrigin Origin { get; }
    public string? JoinCode { get; }
    public IReadOnlyDictionary<string, string> Settings { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset? CountdownEndsAt { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }
    public MatchResult? Result { get; private set; }
    public long Tick { get; private set; }

    /// <summary>The period the runner calls <see cref="Step"/> at.</summary>
    public TimeSpan StepInterval { get; }

    /// <summary>The current state; safe to read without the lock, exact only inside a snapshot.</summary>
    public LobbyState State => _state;

    /// <summary>How the simulation kept up over its last window. Lock-free.</summary>
    public LobbyPerformance Performance => Volatile.Read(ref _performance);

    // ─── called from API threads ────────────────────────────────────────────────────────────

    /// <summary>
    /// Holds a seat for <paramref name="identity"/> and returns the token to claim it. The same player asking
    /// again keeps their seat and slot and gets a fresh token — that is the reconnect path, and it supersedes
    /// any earlier unclaimed token.
    /// </summary>
    public ReservationResult Reserve(PlayerIdentity identity, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_state is LobbyState.Ended or LobbyState.Closed)
                return ReservationResult.Fail("lobby_closed");
            if (_seats.TryGetValue(identity.PlayerId, out var seat))
                return IssueToken(seat, now);
            if (!_acceptsNewPlayers)
                return ReservationResult.Fail("match_in_progress");
            if (_state == LobbyState.Running && !Rules.AllowJoinInProgress)
                return ReservationResult.Fail("match_in_progress");
            if (_seats.Count >= Rules.MaxPlayers)
                return ReservationResult.Fail("lobby_full");

            var slot = 0;
            while (_seats.Values.Any(s => s.Player.Slot == slot))
                slot++;
            seat = new Seat(new RealtimePlayer(identity.PlayerId, identity.DisplayName, slot, identity.AttributesOrEmpty));
            _seats.Add(identity.PlayerId, seat);
            Volatile.Write(ref _seatCount, _seats.Count);
            _emptySince = null;
            return IssueToken(seat, now);
        }
    }

    /// <summary>Claims a seat with its single-use token for an opened connection.</summary>
    internal GatewayAdmission Admit(string token, IPlayerConnection connection, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_state is LobbyState.Ended or LobbyState.Closed)
                return GatewayAdmission.Refused("lobby_closed");
            if (!_tokens.Remove(token, out var playerId) || !_seats.TryGetValue(playerId, out var seat))
                return GatewayAdmission.Refused("invalid_reservation");

            seat.Token = null;
            if (seat.TokenExpiresAt <= now)
            {
                if (!seat.Joined && seat.Connection is null)
                    RemoveSeat(seat, LeaveReason.Disconnected);
                return GatewayAdmission.Refused("reservation_expired");
            }

            // A second connection for the same seat wins: the newest tab or the reconnecting client.
            var previous = seat.Connection;
            seat.Connection = connection;
            seat.Welcomed = false;
            previous?.Close(RealtimeCloseCode.Replaced, "replaced");
            var inbox = new SeatInbox(this, playerId, connection, Rules.MaxInboundMessagesPerSecond);
            _inbox.Enqueue(new Inbound(InboundKind.Connected, playerId, connection));
            return new GatewayAdmission(inbox, null, Rules.MaxMessageBytes);
        }
    }

    /// <summary>Asks the lobby to free a player's seat at its next step.</summary>
    public void RequestLeave(string playerId) => _inbox.Enqueue(new Inbound(InboundKind.Leave, playerId, null));

    internal IReadOnlyList<(string PlayerId, long Version)> SeatVersions()
    {
        lock (_gate)
            return _state < LobbyState.Ended
                ? _seats.Values.Select(s => (s.Player.PlayerId, s.Version)).ToList()
                : [];
    }

    // A reconciliation read may finish after a reconnect issued a fresh token.
    // Only remove the generation that the heartbeat actually inspected.
    internal void RequestLeave(string playerId, long version) =>
        _inbox.Enqueue(new Inbound(InboundKind.Leave, playerId, null) { SeatVersion = version });

    /// <summary>Asks the lobby to end its match (if any) and close at its next step.</summary>
    public void RequestClose(string reason) =>
        _inbox.Enqueue(new Inbound(InboundKind.Close, "", null) { Reason = reason });

    /// <summary>Seats held, counting unclaimed reservations. Lock-free, so a placement decision that reads
    /// every lobby never waits on a running tick.</summary>
    public int SeatCount => Volatile.Read(ref _seatCount);

    public bool HasSeat(string playerId)
    {
        lock (_gate)
            return _seats.ContainsKey(playerId);
    }

    public LobbySnapshot Snapshot()
    {
        lock (_gate)
        {
            var members = _seats.Values.Where(s => s.Joined).OrderBy(s => s.Player.Slot)
                .Select(s => new LobbyMember(s.Player.PlayerId, s.Player.DisplayName, s.Player.Slot, s.Live))
                .ToList();
            var skill = _seats.Count == 0
                ? PlayerAttributes.DefaultSkill
                : _seats.Values.Average(s => PlayerAttributes.SkillOf(s.Player.Attributes));
            return new LobbySnapshot(Id, GameId, ServerId, Region, _state, Visibility, Origin, JoinCode, CreatedAt,
                CountdownEndsAt, StartedAt, _seats.Count, Rules.MaxPlayers, skill, members, Result)
            {
                Tick = Tick,
                Performance = Performance,
                NodeId = NodeId,
                SeatHolders = _seats.Keys.ToList(),
                ResourceClaims = new Dictionary<string, int>(_resourceClaims, StringComparer.Ordinal),
                UsesResourceReservations = Game.UsesResourceReservations,
                AcceptsNewPlayers = _acceptsNewPlayers,
            };
        }
    }

    /// <summary>Ends the match and closes now, from the host's shutdown path rather than the loop.</summary>
    internal void Shutdown(string reason, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_state == LobbyState.Closed)
                return;
            _now = now;
            try
            {
                End(MatchResult.Without(reason), now);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Lobby {LobbyId} failed while ending for shutdown.", Id);
            }

            CloseCore(RealtimeCloseCode.GoingAway, reason, faulted: false);
        }
    }

    // ─── the loop ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// One pass of the lobby: expire reservations, drain inbound, run due ticks, apply lifecycle transitions
    /// and flush the coalesced lobby update. Returns false once the lobby has closed. Any exception — the
    /// game's or the kernel's — ends this lobby only.
    /// </summary>
    public bool Step(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_state == LobbyState.Closed)
                return false;
            _now = now;
            var started = Stopwatch.GetTimestamp();
            try
            {
                ExpireReservations(now);
                Drain(now);
                ApplyPending(now);
                ExpireDisconnected(now);
                Advance(now);
                ApplyPending(now);
                _acceptsNewPlayers = _session.AcceptsNewPlayers;
                FlushLobby();
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Lobby {LobbyId} ({GameId}) faulted; closing it.", Id, GameId);
                CloseCore(RealtimeCloseCode.InternalError, "lobby_faulted", faulted: true);
            }

            _windowBusy += Stopwatch.GetElapsedTime(started);
            if (now - _windowStart >= PerformanceWindow)
                PublishPerformance(now);
            return _state != LobbyState.Closed;
        }
    }

    private void ExpireReservations(DateTimeOffset now)
    {
        List<Seat>? expired = null;
        foreach (var seat in _seats.Values)
            if (seat.Token is not null && seat.TokenExpiresAt <= now)
                (expired ??= []).Add(seat);
        if (expired is null)
            return;
        foreach (var seat in expired)
        {
            _tokens.Remove(seat.Token!);
            seat.Token = null;
            if (!seat.Joined && seat.Connection is null)
                RemoveSeat(seat, LeaveReason.Disconnected);
        }
    }

    private void ExpireDisconnected(DateTimeOffset now)
    {
        List<Seat>? expired = null;
        foreach (var seat in _seats.Values)
            if (seat.Joined && seat.Connection is null && now - seat.DisconnectedAt >= Rules.ReconnectGrace)
                (expired ??= []).Add(seat);
        if (expired is null)
            return;
        foreach (var seat in expired)
            RemoveSeat(seat, LeaveReason.Disconnected);
    }

    private void Drain(DateTimeOffset now)
    {
        while (_state != LobbyState.Closed && _inbox.TryDequeue(out var item))
        {
            item.Source?.Consumed();
            if (item.Kind == InboundKind.Close)
            {
                End(MatchResult.Without(item.Reason ?? "closed"), now);
                CloseCore(RealtimeCloseCode.LobbyClosed, item.Reason ?? "closed", faulted: false);
                return;
            }

            if (!_seats.TryGetValue(item.PlayerId, out var seat))
                continue;
            if (item.Kind == InboundKind.Leave)
            {
                if (item.SeatVersion is null || (_state < LobbyState.Ended && item.SeatVersion == seat.Version))
                    RemoveSeat(seat, LeaveReason.Left);
                continue;
            }

            // Anything from a connection the seat no longer has is stale: a replaced tab, a late close.
            if (!ReferenceEquals(seat.Connection, item.Connection))
                continue;
            switch (item.Kind)
            {
                case InboundKind.Connected:
                    OnConnected(seat, now);
                    break;
                case InboundKind.Frame:
                    OnFrame(seat, item.Frame!, item.Format, now);
                    break;
                case InboundKind.Disconnected:
                    OnDisconnected(seat, now);
                    break;
            }
        }
    }

    private void OnConnected(Seat seat, DateTimeOffset now)
    {
        seat.Welcomed = true;
        seat.DisconnectedAt = null;
        seat.Allowance = Rules.MaxInboundMessagesPerSecond;
        seat.AllowanceAt = now;
        seat.LastSequence = null;
        var rejoin = seat.Joined;
        if (!rejoin)
        {
            seat.Joined = true;
            _roster = null;
        }

        SendTo(seat, RealtimeProtocol.Welcome, new
        {
            playerId = seat.Player.PlayerId,
            slot = seat.Player.Slot,
            tickRate = Rules.TickRate,
            tickIntervalMs = _tickInterval.TotalMilliseconds,
            tick = Tick,
            serverTime = now.ToUnixTimeMilliseconds(),
            lobby = LobbyPayload(),
        });
        _lobbyChanged = true;
        if (rejoin)
            _session.OnPlayerConnectionChanged(_context, seat.Player, true);
        else if (_state < LobbyState.Ended)
            _session.OnPlayerJoined(_context, seat.Player);
    }

    private void OnDisconnected(Seat seat, DateTimeOffset now)
    {
        seat.Connection = null;
        seat.Welcomed = false;
        if (seat.Joined && _state < LobbyState.Ended && Rules.ReconnectGrace > TimeSpan.Zero)
        {
            seat.DisconnectedAt = now;
            _lobbyChanged = true;
            _session.OnPlayerConnectionChanged(_context, seat.Player, false);
        }
        else
        {
            RemoveSeat(seat, LeaveReason.Disconnected);
        }
    }

    private void OnFrame(Seat seat, byte[] frame, FrameFormat format, DateTimeOffset now)
    {
        if (!seat.Live)
            return;

        // A token bucket: a burst up to one second's allowance, refilled continuously. Excess is dropped, not
        // queued — a queued input from a flooding client would arrive late and still be applied.
        var rate = Rules.MaxInboundMessagesPerSecond;
        seat.Allowance = Math.Min(rate, seat.Allowance + (now - seat.AllowanceAt).TotalSeconds * rate);
        seat.AllowanceAt = now;
        if (seat.Allowance < 1)
        {
            if (now - seat.LastRateNotice >= TimeSpan.FromSeconds(1))
            {
                seat.LastRateNotice = now;
                SendTo(seat, RealtimeProtocol.Error, new { code = "rate_limited" });
            }

            return;
        }

        seat.Allowance -= 1;
        if (format == FrameFormat.Binary)
        {
            // Binary is the game's own encoding; the kernel's messages stay JSON, so sys.* is refused here.
            if (!RealtimeBinary.TryDecode(frame, out var binaryType, out var binarySequence, out var offset)
                || RealtimeProtocol.IsSystemType(binaryType))
            {
                SendTo(seat, RealtimeProtocol.Error, new { code = "bad_frame" });
                return;
            }

            if (_state < LobbyState.Ended)
            {
                Acknowledge(seat, binarySequence);
                _session.OnMessage(_context, seat.Player, new InboundMessage(binaryType, default, binarySequence, now)
                {
                    Binary = frame.AsMemory(offset),
                    Format = FrameFormat.Binary,
                    SerializerOptions = _json,
                });
            }

            return;
        }

        if (!Frames.TryDecode(frame, out var type, out var data, out var sequence))
        {
            SendTo(seat, RealtimeProtocol.Error, new { code = "bad_frame" });
            return;
        }

        if (RealtimeProtocol.IsSystemType(type))
        {
            switch (type)
            {
                case RealtimeProtocol.Ping:
                    SendTo(seat, RealtimeProtocol.Pong, new
                    {
                        echo = data.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : data,
                        serverTime = now.ToUnixTimeMilliseconds(),
                    });
                    break;
                case RealtimeProtocol.Leave:
                    RemoveSeat(seat, LeaveReason.Left);
                    break;
                default:
                    SendTo(seat, RealtimeProtocol.Error, new { code = "unknown_system_type", type });
                    break;
            }

            return;
        }

        if (_state < LobbyState.Ended)
        {
            if (sequence is { } seq)
                Acknowledge(seat, seq);
            _session.OnMessage(_context, seat.Player, new InboundMessage(type, data, sequence, now) { SerializerOptions = _json });
        }
    }

    /// <summary>The acknowledgement only moves forward, so a message numbered 0 or out of order (a chat line
    /// beside numbered inputs) never makes a predicting client replay inputs the server already applied.</summary>
    private static void Acknowledge(Seat seat, long sequence)
    {
        if (sequence > (seat.LastSequence ?? long.MinValue))
            seat.LastSequence = sequence;
    }

    private void Advance(DateTimeOffset now)
    {
        int connected = 0;
        foreach (var seat in _seats.Values)
            if (seat.Live)
                connected++;
        switch (_state)
        {
            case LobbyState.Open when connected >= _minPlayersToStart:
                if (Rules.StartCountdown <= TimeSpan.Zero)
                {
                    Start(now);
                }
                else
                {
                    _state = LobbyState.Countdown;
                    CountdownEndsAt = now + Rules.StartCountdown;
                    _lobbyChanged = true;
                }

                break;
            case LobbyState.Countdown when connected < _minPlayersToStart:
                _state = LobbyState.Open;
                CountdownEndsAt = null;
                _lobbyChanged = true;
                break;
            case LobbyState.Countdown when now >= CountdownEndsAt:
                Start(now);
                break;
            case LobbyState.Running when _seats.Count == 0:
                End(MatchResult.Without("abandoned"), now);
                break;
            case LobbyState.Running when now - StartedAt >= Rules.MaxMatchDuration:
                End(MatchResult.Without("time_limit"), now);
                break;
            case LobbyState.Running:
                RunTicks(now);
                break;
            case LobbyState.Ended when now >= _closeAt || connected == 0:
                CloseCore(RealtimeCloseCode.LobbyClosed, "match_over", faulted: false);
                return;
        }

        if (_state is LobbyState.Open or LobbyState.Countdown)
        {
            if (_seats.Count > 0)
                _emptySince = null;
            else if (now - (_emptySince ??= now) >= _limits.EmptyTimeout)
                CloseCore(RealtimeCloseCode.LobbyClosed, "empty", faulted: false);
        }
    }

    private void Start(DateTimeOffset now)
    {
        _state = LobbyState.Running;
        StartedAt = now;
        CountdownEndsAt = null;
        Tick = 0;
        _nextTickAt = now + _tickInterval;
        _lobbyChanged = true;
        FlushLobby();
        _log.LogInformation("Lobby {LobbyId} ({GameId}) started on {ServerId} with {Players} players.",
            Id, GameId, ServerId, _seats.Count);
        _session.OnMatchStarted(_context);
    }

    private void RunTicks(DateTimeOffset now)
    {
        if (_tickInterval <= TimeSpan.Zero)
            return;
        var ran = 0;
        while (now >= _nextTickAt && ran < MaxCatchUpTicks && _pendingEnd is null && _pendingKicks.Count == 0)
        {
            Tick++;
            var started = Stopwatch.GetTimestamp();
            try
            {
                _session.OnTick(_context);
            }
            finally
            {
                MeasureTick(Stopwatch.GetElapsedTime(started));
            }

            _nextTickAt += _tickInterval;
            ran++;
        }

        if (now >= _nextTickAt && _pendingEnd is null && _pendingKicks.Count == 0)
        {
            // Still behind after the catch-up budget: the ticks due up to now are skipped, and the schedule
            // restarts from now.
            _droppedTicks += (now - _nextTickAt).Ticks / _tickInterval.Ticks + 1;
            _nextTickAt = now + _tickInterval;
        }
    }

    private void MeasureTick(TimeSpan elapsed)
    {
        _windowTicks++;
        _windowTickTime += elapsed;
        if (elapsed > _windowTickMax)
            _windowTickMax = elapsed;
        if (elapsed <= _tickInterval)
            return;
        _overruns++;
        if (_overrunLogged)
            return;
        _overrunLogged = true;
        _log.LogWarning("Lobby {LobbyId} ({GameId}) tick {Tick} took {Elapsed:F1} ms, over its {Budget:F1} ms budget.",
            Id, GameId, Tick, elapsed.TotalMilliseconds, _tickInterval.TotalMilliseconds);
    }

    /// <summary>Publishes the window and starts the next. At close the lobby consumes nothing more, so its
    /// final record keeps the counters with a busy fraction of zero rather than one of a partial window.</summary>
    private void PublishPerformance(DateTimeOffset now, bool closing = false)
    {
        var window = now - _windowStart;
        Volatile.Write(ref _performance, new LobbyPerformance(
            !closing && window > TimeSpan.Zero ? _windowBusy / window : 0,
            _windowTicks,
            _windowTicks > 0 ? (_windowTickTime / _windowTicks).TotalMilliseconds : 0,
            _windowTickMax.TotalMilliseconds,
            _overruns,
            _droppedTicks));
        _windowStart = now;
        _windowBusy = TimeSpan.Zero;
        _windowTickTime = TimeSpan.Zero;
        _windowTickMax = TimeSpan.Zero;
        _windowTicks = 0;
        _overrunLogged = false;
    }

    private void ApplyPending(DateTimeOffset now)
    {
        if (_pendingKicks.Count > 0)
        {
            var kicks = _pendingKicks.ToList();
            _pendingKicks.Clear();
            foreach (var (playerId, reason) in kicks)
                if (_seats.TryGetValue(playerId, out var seat))
                    RemoveSeat(seat, LeaveReason.Kicked, reason);
        }

        if (_pendingEnd is { } result)
        {
            _pendingEnd = null;
            End(result, now);
        }
    }

    private void End(MatchResult result, DateTimeOffset now)
    {
        if (_state is LobbyState.Ended or LobbyState.Closed)
            return;
        _state = LobbyState.Ended;
        EndedAt = now;
        Result = result;
        CountdownEndsAt = null;
        _closeAt = now + Rules.ResultsLinger;
        _lobbyChanged = true;
        _log.LogInformation("Lobby {LobbyId} ({GameId}) ended: {Reason}.", Id, GameId, result.Reason);
        _session.OnMatchEnded(_context, result);
        Broadcast(RealtimeProtocol.Ended, EndedPayload(result), null);

        // The seats stay for the results screen, but nobody is held by a finished match: each player may
        // queue or join elsewhere now, and no new token is issued for this lobby.
        foreach (var token in _tokens.Keys.ToList())
            _tokens.Remove(token);
        foreach (var seat in _seats.Values)
        {
            seat.Token = null;
            _observer.SeatReleased(this, seat.Player.PlayerId);
        }
    }

    private void CloseCore(RealtimeCloseCode code, string reason, bool faulted)
    {
        if (_state == LobbyState.Closed)
            return;
        if (faulted && _state < LobbyState.Ended)
        {
            Result = MatchResult.Without("faulted");
            Broadcast(RealtimeProtocol.Ended, EndedPayload(Result), null);
        }

        _state = LobbyState.Closed;
        EndedAt ??= _now;
        foreach (var seat in _seats.Values)
        {
            seat.Connection?.Close(code, reason);
            seat.Connection = null;
            _observer.SeatReleased(this, seat.Player.PlayerId);
        }

        _seats.Clear();
        Volatile.Write(ref _seatCount, 0);
        _tokens.Clear();
        _roster = null;
        while (_inbox.TryDequeue(out _))
        {
        }

        if (_session is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Lobby {LobbyId} session failed to dispose.", Id);
            }
        }

        PublishPerformance(_now, closing: true);
        _log.LogInformation("Lobby {LobbyId} ({GameId}) closed: {Reason}.", Id, GameId, reason);
        _observer.Closed(this);
    }

    private void RemoveSeat(Seat seat, LeaveReason reason, string? detail = null)
    {
        var playerId = seat.Player.PlayerId;
        _seats.Remove(playerId);
        Volatile.Write(ref _seatCount, _seats.Count);
        if (seat.Token is not null)
            _tokens.Remove(seat.Token);
        _roster = null;
        _lobbyChanged = true;
        var code = reason switch
        {
            LeaveReason.Kicked => RealtimeCloseCode.Kicked,
            LeaveReason.Left => RealtimeCloseCode.Left,
            _ => RealtimeCloseCode.LobbyClosed,
        };
        seat.Connection?.Close(code, detail ?? reason.ToString().ToLowerInvariant());
        seat.Connection = null;
        if (_seats.Count == 0)
            _emptySince ??= _now;
        _observer.SeatReleased(this, playerId);
        if (seat.Joined && _state < LobbyState.Ended)
            _session.OnPlayerLeft(_context, seat.Player, reason);
    }

    private ReservationResult IssueToken(Seat seat, DateTimeOffset now)
    {
        if (seat.Token is not null)
            _tokens.Remove(seat.Token);
        var token = Id + "." + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        seat.Token = token;
        seat.Version = ++_nextSeatVersion;
        seat.TokenExpiresAt = now + _limits.ReservationTtl;
        _tokens[token] = seat.Player.PlayerId;
        var path = RealtimeProtocol.ConnectPath + "?token=" + Uri.EscapeDataString(token);
        var url = string.IsNullOrWhiteSpace(_publicUrl) ? path : _publicUrl.TrimEnd('/') + path;
        return new ReservationResult(
            new SeatReservation(token, Id, ServerId, seat.Player.PlayerId, seat.TokenExpiresAt, url), null);
    }

    // ─── outbound ────────────────────────────────────────────────────────────────────────────

    private void FlushLobby()
    {
        if (!_lobbyChanged || _state == LobbyState.Closed)
            return;
        _lobbyChanged = false;
        Broadcast(RealtimeProtocol.Lobby, LobbyPayload(), null);
    }

    private object LobbyPayload() => new
    {
        lobbyId = Id,
        gameId = GameId,
        serverId = ServerId,
        region = Region,
        state = _state.ToString().ToLowerInvariant(),
        minPlayers = _minPlayersToStart,
        maxPlayers = Rules.MaxPlayers,
        countdownEndsAt = CountdownEndsAt?.ToUnixTimeMilliseconds(),
        startedAt = StartedAt?.ToUnixTimeMilliseconds(),
        players = Roster.Select(p => new
        {
            playerId = p.PlayerId,
            displayName = p.DisplayName,
            slot = p.Slot,
            connected = _seats.TryGetValue(p.PlayerId, out var s) && s.Live,
        }),
    };

    private static object EndedPayload(MatchResult result) =>
        new { reason = result.Reason, winners = result.Winners, details = result.Details };

    /// <summary>Kernel messages use the kernel's options; a game's own pass <paramref name="options"/>.</summary>
    private void SendTo<T>(Seat seat, string type, T payload, JsonSerializerOptions? options = null)
    {
        if (seat.Connection is { } connection)
            QueueFrame(connection, type, Frames.Encode(type, Tick, payload, options), FrameFormat.Text);
    }

    private void QueueFrame(IPlayerConnection connection, string type, ReadOnlyMemory<byte> frame, FrameFormat format)
    {
        if (Game.ReliableControlFrames)
            connection.TrySend(frame, format, !RealtimeProtocol.IsSystemType(type) && Game.ReplaceableMessageTypes.Contains(type, StringComparer.Ordinal)
                ? FrameDelivery.Latest : FrameDelivery.Reliable, type);
        else connection.TrySend(frame, format);
    }

    private void Broadcast<T>(string type, T payload, string? exceptPlayerId, JsonSerializerOptions? options = null)
    {
        byte[]? frame = null;
        foreach (var seat in _seats.Values)
        {
            if (!seat.Live || string.Equals(seat.Player.PlayerId, exceptPlayerId, StringComparison.Ordinal))
                continue;
            frame ??= Frames.Encode(type, Tick, payload, options);
            QueueFrame(seat.Connection!, type, frame, FrameFormat.Text);
        }
    }

    private void BroadcastBinary(string type, ReadOnlySpan<byte> payload, string? exceptPlayerId)
    {
        byte[]? frame = null;
        foreach (var seat in _seats.Values)
        {
            if (!seat.Live || string.Equals(seat.Player.PlayerId, exceptPlayerId, StringComparison.Ordinal))
                continue;
            frame ??= RealtimeBinary.Encode(type, Tick, payload);
            QueueFrame(seat.Connection!, type, frame, FrameFormat.Binary);
        }
    }

    private IReadOnlyList<RealtimePlayer> Roster =>
        _roster ??= _seats.Values.Where(s => s.Joined).Select(s => s.Player).OrderBy(p => p.Slot).ToList();

    private void Enqueue(Inbound item) => _inbox.Enqueue(item);

    // ─── types ───────────────────────────────────────────────────────────────────────────────

    private sealed class Seat(RealtimePlayer player)
    {
        public long Version { get; set; }
        public RealtimePlayer Player { get; } = player;
        public string? Token { get; set; }
        public DateTimeOffset TokenExpiresAt { get; set; }
        public IPlayerConnection? Connection { get; set; }

        /// <summary>The connection has had its welcome and receives broadcasts.</summary>
        public bool Welcomed { get; set; }

        /// <summary>The session has been told about this player.</summary>
        public bool Joined { get; set; }

        public DateTimeOffset? DisconnectedAt { get; set; }
        public double Allowance { get; set; }
        public DateTimeOffset AllowanceAt { get; set; }
        public DateTimeOffset LastRateNotice { get; set; }
        public long? LastSequence { get; set; }
        public bool Live => Connection is not null && Welcomed;
    }

    private enum InboundKind
    {
        Connected,
        Frame,
        Disconnected,
        Leave,
        Close,
    }

    private sealed record Inbound(InboundKind Kind, string PlayerId, IPlayerConnection? Connection)
    {
        public long? SeatVersion { get; init; }
        public byte[]? Frame { get; init; }
        public FrameFormat Format { get; init; }
        public string? Reason { get; init; }
        public SeatInbox? Source { get; init; }
    }

    /// <summary>A transport's handle on one admitted connection. Bounds what a client may have queued
    /// between two steps to one second's allowance, so a flood costs the lobby nothing but a counter.</summary>
    private sealed class SeatInbox(Lobby lobby, string playerId, IPlayerConnection connection, int maxQueued) : IConnectionInbox
    {
        private int _queued;
        private int _gone;

        public void Receive(ReadOnlySpan<byte> frame, FrameFormat format)
        {
            if (Volatile.Read(ref _gone) != 0)
                return;
            if (Interlocked.Increment(ref _queued) > maxQueued)
            {
                Interlocked.Decrement(ref _queued);
                return;
            }

            lobby.Enqueue(new Inbound(InboundKind.Frame, playerId, connection)
            {
                Frame = frame.ToArray(),
                Format = format,
                Source = this,
            });
        }

        public void Disconnected()
        {
            if (Interlocked.Exchange(ref _gone, 1) == 0)
                lobby.Enqueue(new Inbound(InboundKind.Disconnected, playerId, connection));
        }

        public void Consumed() => Interlocked.Decrement(ref _queued);
    }

    private sealed class SessionContext(Lobby lobby, Random random) : ISessionContext
    {
        public bool TryReserveResource(string resource, int units)
        {
            if (lobby._state >= LobbyState.Ended || !lobby._observer.TryReserveResource(lobby, resource, units)) return false;
            if (units == 0) lobby._resourceClaims.Remove(resource); else lobby._resourceClaims[resource] = units;
            return true;
        }

        public string LobbyId => lobby.Id;
        public string GameId => lobby.GameId;
        public LobbyState State => lobby._state;
        public IReadOnlyDictionary<string, string> Settings => lobby.Settings;
        public IReadOnlyList<RealtimePlayer> Players => lobby.Roster;
        public long Tick => lobby.Tick;
        public TimeSpan TickDelta => lobby._tickInterval;
        public DateTimeOffset Now => lobby._now;
        public TimeSpan Elapsed => lobby.StartedAt is { } started ? lobby._now - started : TimeSpan.Zero;
        public Random Random { get; } = random;

        public bool IsConnected(string playerId) => lobby._seats.TryGetValue(playerId, out var seat) && seat.Live;

        public long? LastSequence(string playerId) =>
            lobby._seats.TryGetValue(playerId, out var seat) ? seat.LastSequence : null;

        public void Send<T>(string playerId, string type, T payload)
        {
            Guard(type);
            if (lobby._seats.TryGetValue(playerId, out var seat) && seat.Live)
                lobby.SendTo(seat, type, payload, lobby._json);
        }

        public void Broadcast<T>(string type, T payload, string? exceptPlayerId = null)
        {
            Guard(type);
            lobby.Broadcast(type, payload, exceptPlayerId, lobby._json);
        }

        public void SendBinary(string playerId, string type, ReadOnlySpan<byte> payload)
        {
            Guard(type);
            if (lobby._seats.TryGetValue(playerId, out var seat) && seat.Live)
                lobby.QueueFrame(seat.Connection!, type, RealtimeBinary.Encode(type, lobby.Tick, payload), FrameFormat.Binary);
        }

        public void BroadcastBinary(string type, ReadOnlySpan<byte> payload, string? exceptPlayerId = null)
        {
            Guard(type);
            lobby.BroadcastBinary(type, payload, exceptPlayerId);
        }

        public void EndMatch(MatchResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            if (lobby._state < LobbyState.Ended)
                lobby._pendingEnd ??= result;
        }

        public void Kick(string playerId, string reason) => lobby._pendingKicks.Add((playerId, reason));

        private static void Guard(string type)
        {
            if (string.IsNullOrEmpty(type) || RealtimeProtocol.IsSystemType(type))
                throw new ArgumentException($"'{type}' is not a game message type; 'sys.' types belong to the kernel.", nameof(type));
        }
    }
}
