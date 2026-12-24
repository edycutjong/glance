using System.Globalization;
using Glance.Core;
using Godot;

namespace Glance.Game;

/// <summary>What the second screen reads from the game each frame (one process, one writer: no network, no IPC).</summary>
public interface IBoardFeed
{
    ILeaderboardStore? Store { get; }
    /// <summary>Bumped whenever the store changed (a run recorded, a callsign rerolled, the day archived or rolled over).</summary>
    int BoardVersion { get; }
    /// <summary>The run recorded most recently in this process, so its row can slide in.</summary>
    string? LastRecordedId { get; }
    SessionState State { get; }
    int PlayMs { get; }
    string Callsign { get; }
    /// <summary>Today's best human Field Map (replayed from its stored trace), drawn faintly behind the board.</summary>
    FieldMapPainter? BestMap { get; }
    bool ReducedMotion { get; }
    /// <summary>The run just saved (ranked only): its Field Map blooms again in the board's panel.</summary>
    FieldMapPainter? JustIn { get; }
    /// <summary>Game clock (ms) when <see cref="JustIn"/> landed.</summary>
    long JustInAtMs { get; }
    /// <summary>The game's clock in ms: wall time at a booth, simulated time in a fixed-fps bot run, so the board's
    /// own animations keep the same pace as the game in a recording.</summary>
    long ClockMs { get; }
    /// <summary>The just-in run's finding in a few words.</summary>
    string? JustInLine { get; }
    /// <summary>A booth problem the queue should see (store unavailable, a run not saved); null when all is well.</summary>
    string? Problem { get; }
    /// <summary>What the live panel shows this frame (LiveMapQueue: idle, painting a run 10 s behind, or holding it).</summary>
    LiveFrame LiveNow { get; }
    /// <summary>The live run behind a <see cref="LiveFrame.RunId"/> (callsign, catches with run times).</summary>
    GameView.LiveRun? LiveRunOf(string? id);
    /// <summary>During a run's first 10 s: ms until its live map starts painting.</summary>
    long LiveStartsInMs { get; }
}

/// <summary>
/// Monitor 2: today's top 10 read from three metres. Ruled rows like the printout, a corner glyph per row
/// (four quarter-wedges, the least-noticed corner in red ink), "Beat this", who is playing now, and the day's
/// best map drawn faintly behind. Stamped runs never appear here. Everything is drawn on a 1920x1080 canvas.
/// </summary>
public partial class LeaderboardView : Node2D
{
    private const float RowTop = 214;
    private const float RowH = 76;
    private const float TableLeft = 64;
    private const float TableRight = 1188;
    private const float PanelLeft = 1260;
    private const float PanelRight = 1856;
    private const long SlideMs = 650;
    private const long HighlightMs = 9_000;
    /// <summary>After a save: the row lands, then the run's Field Map takes the right two-thirds as a card, then settles into the panel.</summary>
    private const long CardInMs = 1_200;
    private const long CardOutMs = 6_800; // in, bloom, hold, back into the frame: all inside the live queue's 8 s hold
    private const long CardMoveMs = 650;
    /// <summary>How long a saved run stays "just in" before the panel invites the next player again.</summary>
    public const long JustInMs = 25_000;
    private string? _justInRank;
    private RoomTally? _room;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly Dictionary<string, RowAnim> _anim = new(StringComparer.Ordinal);
    private IBoardFeed _feed = null!;
    private IReadOnlyList<BoardRow> _rows = [];
    private int _version = -1;
    private int _todayCount;
    private string? _outsideTop;
    private long _outsideAtMs;
    private int _beat = -1;
    private long _beatChangedAtMs = -100_000;
    private Font _display = null!;
    private Font _body = null!;
    private Font _data = null!;

    private sealed class RowAnim
    {
        public float Y;
        public long BornMs;
        public bool Fresh;
    }

    public void Bind(IBoardFeed feed) => _feed = feed;

    private string? _captureDir;
    private readonly HashSet<string> _captured = [];
    private string? _pendingCapture;
    private long _reloadAtMs;

    /// <summary>Saves real frames of this window (empty board, mid-run, a new row landing, settled) for review.</summary>
    public void CaptureTo(string? dir) => _captureDir = dir;

    /// <summary>Drawn inside the play window (F2 single-screen mode) rather than on its own monitor.</summary>
    public bool SingleScreen { get; set; }

    public override void _Ready()
    {
        _display = Tokens.Display();
        _body = Tokens.Body();
        _data = Tokens.Data();
    }

    private long Now() => _feed?.ClockMs ?? (long)Time.GetTicksMsec();

    public override void _Process(double delta)
    {
        if (_feed is null)
        {
            return;
        }
        if (_feed.Store is null)
        {
            QueueRedraw();
            return;
        }
        if (_pendingCapture is not null)
        {
            RenderingServer.ForceDraw(false);
            GetViewport().GetTexture().GetImage().SavePng(_pendingCapture);
            GD.Print("CAPTURE " + _pendingCapture);
            _pendingCapture = null;
        }
        if (_feed.BoardVersion != _version)
        {
            Reload();
            _reloadAtMs = Now();
        }
        MaybeCapture();
        var k = _feed.ReducedMotion ? 1f : 1f - Mathf.Exp(-(float)delta * 9f);
        for (var i = 0; i < _rows.Count; i++)
        {
            var a = _anim[_rows[i].Id];
            a.Y += (RowY(i) - a.Y) * k;
        }
        if (Visible && DisplayServer.GetName() != "headless")
        {
            QueueRedraw();
        }
    }

    private void MaybeCapture()
    {
        if (_captureDir is null || !Visible || DisplayServer.GetName() == "headless")
        {
            return;
        }
        var since = Now() - _reloadAtMs;
        var key = _feed.State switch
        {
            SessionState.Attract when _rows.Count == 0 && since > 600 => "board-empty",
            SessionState.Playing when _feed.PlayMs > 40_000 && _feed.LiveNow.Mode == LiveMode.Painting => "board-live",
            SessionState.Result when _feed.LastRecordedId is not null && since is > 1_300 and < 3_000 => "board-landing",
            SessionState.Result or SessionState.Attract when _feed.LiveNow.Mode == LiveMode.Holding && Now() - _feed.JustInAtMs is > 3_000 and < 5_000 => "board-card",
            SessionState.Attract when _rows.Count > 0 && Now() - _feed.JustInAtMs > JustInMs + 1_000 => "board-room",
            SessionState.Result or SessionState.Attract when _feed.LastRecordedId is not null && since > 14_000 => "board-settled",
            _ => null,
        };
        if (key is null || !_captured.Add(key + "-" + _todayCount.ToString(Inv)))
        {
            return;
        }
        Directory.CreateDirectory(_captureDir);
        _pendingCapture = Path.Combine(_captureDir, string.Create(Inv, $"{key}-{_todayCount}.png"));
    }

    private static float RowY(int i) => RowTop + (i * RowH);

    private void Reload()
    {
        var first = _version < 0;
        _version = _feed.BoardVersion;
        var store = _feed.Store!;
        _rows = Board.Rows(store.TopToday(10));
        _room = Board.Room(store.TodayEntries());
        _todayCount = store.TodayCount;
        var now = Now();
        var fresh = first ? null : _feed.LastRecordedId;
        foreach (var gone in _anim.Keys.Except(_rows.Select(r => r.Id)).ToArray())
        {
            _anim.Remove(gone);
        }
        for (var i = 0; i < _rows.Count; i++)
        {
            var id = _rows[i].Id;
            if (!_anim.ContainsKey(id))
            {
                var isFresh = id == fresh;
                // a new row grows in at its own slot; the rows below it slide down to make room
                _anim[id] = new RowAnim { Y = RowY(i), BornMs = isFresh ? now : now - HighlightMs, Fresh = isFresh };
            }
        }
        // a ranked run that did not make the top 10 still gets its moment on the screen
        _outsideTop = null;
        if (fresh is not null && _rows.All(r => r.Id != fresh) && store.RankOf(fresh) is { } rank)
        {
            var entry = store.TodayEntries().FirstOrDefault(e => e.Id == fresh);
            if (entry is not null)
            {
                _outsideTop = string.Create(Inv, $"#{rank.Rank} of {rank.Total}  ·  {entry.Callsign}  ·  {entry.Score}");
                _outsideAtMs = now;
            }
        }
        _justInRank = null;
        if (_feed.LastRecordedId is { } last && store.RankOf(last) is { } r)
        {
            _justInRank = string.Create(Inv, $"#{r.Rank} of {r.Total}");
        }
        var beat = _rows.Count > 0 ? _rows[0].Score : -1;
        if (beat != _beat && !first && beat >= 0 && _todayCount > 1)
        {
            _beatChangedAtMs = now;
        }
        _beat = beat;
    }

    private int _prewarmStep;

    public override void _Draw()
    {
        if (_prewarmStep >= 0 && !Tokens.Prewarm(this, _prewarmStep++))
        {
            _prewarmStep = -1; // the board window has its own scale, so its glyph cache warms separately
        }
        if (_feed is null)
        {
            return;
        }
        if (_feed.Store is null)
        {
            DrawRect(new Rect2(0, 0, 1920, 1080), Tokens.Bg);
            Text(_display, "GLANCE", new Vector2(TableLeft, 104), 88, Tokens.Ink, 400, HorizontalAlignment.Left);
            Text(_display, "SCORES UNAVAILABLE", new Vector2(0, 520), 96, Tokens.Alert, 1920);
            Text(_body, (_feed.Problem ?? "") + "  ·  the game still plays; see the operator panel (F1) on the play screen", new Vector2(0, 600), 30, Tokens.Muted, 1920);
            return;
        }
        var now = Now();
        var reduced = _feed.ReducedMotion;
        DrawRect(new Rect2(0, 0, 1920, 1080), Tokens.Bg);
        // the day's best map, faint, behind everything (a static ghost from the stored trace, not a replay)
        _feed.BestMap?.Draw(this, new Rect2(0, 0, 1920, 1080), float.MaxValue, _data, 0.09f, showNumerals: false, inset: false); // faint: the table text always wins

        DrawRect(new Rect2(0, 0, 1920, 139), Tokens.Bg); // the ghost stays behind the table, never in the header band
        // header
        Text(_display, "GLANCE", new Vector2(TableLeft, 104), 88, Tokens.Ink, 400, HorizontalAlignment.Left);
        Text(_display, "TODAY'S FIELD", new Vector2(TableLeft + 336, 104), 48, Tokens.Muted, 500, HorizontalAlignment.Left);
        var day = DateTime.Now.ToString("ddd d MMM", Inv).ToUpperInvariant();
        Text(_data, day, new Vector2(PanelLeft, 76), 30, Tokens.Muted, PanelRight - PanelLeft, HorizontalAlignment.Right);
        Text(_data, string.Create(Inv, $"{_todayCount} {(_todayCount == 1 ? "run" : "runs")} today"), new Vector2(PanelLeft, 114), 30, Tokens.Ink, PanelRight - PanelLeft, HorizontalAlignment.Right);
        DrawLine(new Vector2(TableLeft, 138), new Vector2(PanelRight, 138), Tokens.Rule, 2f);

        DrawTable(now, reduced);
        DrawPanel(now, reduced);
        DrawCard(now, reduced);

        // footer: the offline promise and the honest line, both readable from the queue
        DrawLine(new Vector2(TableLeft, 1004), new Vector2(PanelRight, 1004), Tokens.Rule, 2f);
        if (_feed.Problem is { } problem)
        {
            Text(_body, problem, new Vector2(TableLeft, 1050), 28, Tokens.Alert, 1100, HorizontalAlignment.Left);
        }
        else
        {
            Text(_body, "Offline: no network, scores stay on this machine", new Vector2(TableLeft, 1050), 28, Tokens.Muted, 900, HorizontalAlignment.Left);
        }
        Text(_body, "A game, not a medical test.", new Vector2(PanelLeft - 200, 1050), 28, Tokens.Muted, PanelRight - PanelLeft + 200, HorizontalAlignment.Right);
    }

    private void DrawTable(long now, bool reduced)
    {
        // column labels
        var label = Tokens.Muted;
        Text(_body, "RANK", new Vector2(TableLeft, 192), 28, label, 120, HorizontalAlignment.Left);
        Text(_body, "CALLSIGN", new Vector2(TableLeft + 120, 192), 28, label, 400, HorizontalAlignment.Left);
        Text(_body, "LEAST-NOTICED", new Vector2(TableLeft + 500, 192), 28, label, 300, HorizontalAlignment.Left);
        Text(_body, "SCORE", new Vector2(TableRight - 440, 192), 28, label, 220, HorizontalAlignment.Right);
        Text(_body, "EDGE SPEED", new Vector2(TableRight - 200, 192), 28, label, 200, HorizontalAlignment.Right);

        // ruled rows: ten slots always, so an empty board still reads as a board
        for (var i = 0; i <= 10; i++)
        {
            var y = RowTop + (i * RowH);
            DrawLine(new Vector2(TableLeft, y), new Vector2(TableRight, y), Tokens.Rule, i == 0 ? 2f : 1f);
        }
        for (var i = _rows.Count; i < 10; i++)
        {
            var y = RowY(i);
            Text(_data, (i + 1).ToString(Inv), new Vector2(TableLeft, y + 50), 34, Tokens.Rule.Lightened(0.32f), 100, HorizontalAlignment.Left);
            if (_rows.Count > 0)
            {
                Text(_data, "—", new Vector2(TableLeft + 120, y + 50), 34, Tokens.Rule.Lightened(0.32f), 200, HorizontalAlignment.Left);
            }
        }
        if (_rows.Count == 0)
        {
            var plate = new Rect2(TableLeft, RowTop + (3.9f * RowH), TableRight - TableLeft, 92);
            DrawRect(plate, Tokens.Bg);
            DrawRect(plate, Tokens.Rule, false, 2f);
            Text(_display, "FIRST RUN SETS TODAY'S SCORE TO BEAT", new Vector2(TableLeft, plate.Position.Y + 66), 56, Tokens.Ink, TableRight - TableLeft); // caps centred in the plate
            return;
        }

        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var a = _anim[row.Id];
            var age = now - a.BornMs;
            var y = a.Y;
            var grow = reduced ? 1f : FieldMapPainter.Ease(Mathf.Clamp(age / (float)SlideMs, 0f, 1f));
            var glow = a.Fresh ? Mathf.Clamp(1f - ((age - SlideMs) / (float)(HighlightMs - SlideMs)), 0f, 1f) : 0f;
            if (a.Fresh && age < HighlightMs)
            {
                // the newest row: an amber wash that fades and a bar on the left edge, so the queue sees it land
                DrawRect(new Rect2(TableLeft - 8, y + 2, (TableRight - TableLeft + 16) * grow, RowH - 4), Tokens.Ink.WithAlpha(0.07f * Mathf.Max(glow, 0.35f))); // amber means "noticed" only
                DrawRect(new Rect2(TableLeft - 20, y + 6, 8, RowH - 12), Tokens.Ink.WithAlpha(Mathf.Max(glow, 0.4f)));
            }
            var alpha = grow;
            var x = TableLeft + ((1f - grow) * 120f);
            var top = row.Rank == 1;
            Text(_data, row.RankLabel, new Vector2(x, y + 52), 40, Tokens.Ink.WithAlpha(alpha), 110, HorizontalAlignment.Left);
            Text(_body, row.Callsign, new Vector2(x + 120, y + 52), 40, Tokens.Ink.WithAlpha(alpha), 380, HorizontalAlignment.Left);
            // the corner glyph lands last: in from 2.4x with a red ring, the moment the queue reads the finding
            var land = reduced || !a.Fresh ? 1f : FieldMapPainter.Ease(Mathf.Clamp((age - 300) / 550f, 0f, 1f));
            var gc = new Vector2(x + 534, y + (RowH / 2));
            if (land < 1f && age > 300)
            {
                Glyph(gc, 34f * (1f + (1.4f * (1f - land))), row, land * alpha);
            }
            else
            {
                Glyph(gc, 34f, row, alpha);
            }
            if (a.Fresh && !reduced && age is > 750 and < 1_500 && row.Glyph == GlyphKind.Named)
            {
                var k = (age - 750) / 750f;
                DrawArc(gc, 34f + (k * 3f), 0, Mathf.Tau, 48, Tokens.Alert.WithAlpha(1f - k), 3f, true); // stays inside the row
            }
            Text(_body, row.CornerWord, new Vector2(x + 584, y + 50), 34, (row.Glyph == GlyphKind.Named ? Tokens.Ink : Tokens.Muted).WithAlpha(alpha), 240, HorizontalAlignment.Left);
            var shownScore = reduced || !a.Fresh ? row.Score : (int)Mathf.Round(row.Score * FieldMapPainter.Ease(Mathf.Clamp((age - 200) / 900f, 0f, 1f)));
            Text(_data, shownScore.ToString(Inv), new Vector2(TableRight - 440, y + 54), 50, Tokens.Ink.WithAlpha(alpha), 220, HorizontalAlignment.Right);
            Text(_data, string.Create(Inv, $"{row.EdgeMs} ms"), new Vector2(TableRight - 200, y + 50), 32, Tokens.Muted.WithAlpha(alpha), 200, HorizontalAlignment.Right);
        }

        if (_outsideTop is not null && now - _outsideAtMs < HighlightMs)
        {
            var fade = Mathf.Clamp(1f - ((now - _outsideAtMs - (HighlightMs - 1500)) / 1500f), 0f, 1f);
            Text(_data, "just in   " + _outsideTop, new Vector2(TableLeft, RowTop + (10 * RowH) + 52), 32, Tokens.Ink.WithAlpha(fade), TableRight - TableLeft, HorizontalAlignment.Left);
        }
    }

    private void DrawPanel(long now, bool reduced)
    {
        var w = PanelRight - PanelLeft;
        DrawRect(new Rect2(PanelLeft - 24, 168, w + 24, 812), Tokens.Bg);
        DrawRect(new Rect2(PanelLeft - 24, 168, w + 24, 812), Tokens.Rule, false, 2f);

        Text(_display, "BEAT THIS", new Vector2(PanelLeft, 222), 44, Tokens.Muted, w, HorizontalAlignment.Left);
        if (_rows.Count == 0)
        {
            Text(_data, "—", new Vector2(PanelLeft, 360), 140, Tokens.Rule.Lightened(0.2f), w, HorizontalAlignment.Left);
            Text(_body, "no score yet today", new Vector2(PanelLeft, 410), 34, Tokens.Muted, w, HorizontalAlignment.Left);
        }
        else
        {
            var best = _rows[0];
            var since = now - _beatChangedAtMs;
            var fresh = !reduced && since < 6_000;
            Text(_data, best.Score.ToString(Inv), new Vector2(PanelLeft, 360), 140, Tokens.Ink, w, HorizontalAlignment.Left);
            Text(_body, best.Callsign, new Vector2(PanelLeft, 410), 34, Tokens.Ink, w, HorizontalAlignment.Left);
            if (fresh)
            {
                Text(_display, "NEW BEST", new Vector2(PanelLeft, 222), 44, Tokens.Ink.WithAlpha(Mathf.Clamp((6_000 - since) / 1_000f, 0f, 1f)), w - 24, HorizontalAlignment.Right);
            }
        }
        DrawLine(new Vector2(PanelLeft, 440), new Vector2(PanelRight - 24, 440), Tokens.Rule, 2f);

        var state = _feed.State;
        var justIn = _feed.JustIn;
        var live = _feed.LiveNow;
        var liveRun = _feed.LiveRunOf(live.RunId);
        var playing = state is SessionState.Countdown or SessionState.Playing;
        if (live.Mode == LiveMode.Painting && liveRun is not null)
        {
            DrawLive(w, now, live, liveRun, reduced);
        }
        else if (justIn is not null && now - _feed.JustInAtMs < JustInMs && (live.Mode == LiveMode.Holding || !playing))
        {
            DrawJustIn(w, now, justIn, reduced);
        }
        else if (playing)
        {
            // who is at the other screen right now (no live score: the map stays a surprise until the run ends)
            Text(_display, "NOW PLAYING", new Vector2(PanelLeft, 496), 44, Tokens.Muted, w, HorizontalAlignment.Left);
            var pulse = reduced ? 1f : 0.55f + (0.45f * Mathf.Sin(now / 260f));
            DrawCircle(new Vector2(PanelLeft + 16, 556), 12f, Tokens.Ink.WithAlpha(pulse));
            Text(_body, _feed.Callsign, new Vector2(PanelLeft + 44, 570), 44, Tokens.Ink, w - 44, HorizontalAlignment.Left);
            var left = state == SessionState.Countdown ? Constants.RunLengthMs : Constants.RunLengthMs - _feed.PlayMs;
            var frac = Mathf.Clamp(left / (float)Constants.RunLengthMs, 0f, 1f);
            var bar = new Rect2(PanelLeft, 608, w - 24, 14);
            DrawRect(bar, Tokens.Rule);
            DrawRect(new Rect2(bar.Position, new Vector2(bar.Size.X * frac, bar.Size.Y)), Tokens.Ink.WithAlpha(0.8f));
            Text(_data, string.Create(Inv, $"{Mathf.CeilToInt(left / 1000f)} s left"), new Vector2(PanelLeft, 664), 32, Tokens.Muted, w, HorizontalAlignment.Left);
            var startsIn = _feed.LiveStartsInMs;
            Text(_body, startsIn > 0
                ? string.Create(Inv, $"live map starts in {Mathf.CeilToInt(startsIn / 1000f)} s, always 10 s behind")
                : "live map: 10 s behind the run", new Vector2(PanelLeft, 720), 28, Tokens.Muted, w - 24, HorizontalAlignment.Left);
            DrawLegend(w);
        }
        else
        {
            Text(_display, "NOW PLAYING", new Vector2(PanelLeft, 496), 44, Tokens.Muted, w, HorizontalAlignment.Left);
            if (SingleScreen)
            {
                // this board replaces the attract screen, so it carries the attract's one instruction sentence
                Text(_body, "Keep your cursor in the ring.", new Vector2(PanelLeft, 566), 34, Tokens.Ink, w, HorizontalAlignment.Left);
                Text(_body, "Click when amber flashes.", new Vector2(PanelLeft, 610), 34, Tokens.Ink, w, HorizontalAlignment.Left);
                var pulse = reduced ? 1f : 0.8f + (0.2f * Mathf.Sin(now / 310f));
                Text(_display, "CLICK TO START", new Vector2(PanelLeft, 690), 52, Tokens.Ink.WithAlpha(pulse), w, HorizontalAlignment.Left);
                DrawRoom(w, 724, compact: true);
            }
            else
            {
                Text(_body, "Nobody. You're next:", new Vector2(PanelLeft, 566), 40, Tokens.Ink, w, HorizontalAlignment.Left);
                Text(_body, "click the other screen to start.", new Vector2(PanelLeft, 614), 32, Tokens.Muted, w, HorizontalAlignment.Left);
                DrawRoom(w, 652, compact: false);
            }
            DrawLegend(w);
        }
    }

    private void DrawJustIn(float w, long now, FieldMapPainter justIn, bool reduced)
    {
        // the run just saved: its Field Map blooms again here, so the queue sees what that player missed
        Text(_display, "JUST IN", new Vector2(PanelLeft, 496), 44, Tokens.Ink, w, HorizontalAlignment.Left);
        var room = w - 24 - 176;
        var who = _justInRank is { } rk ? _feed.Callsign + "  ·  " + rk : _feed.Callsign;
        if (_body.GetStringSize(who, HorizontalAlignment.Left, -1, 30).X > room && _justInRank is { } rk2)
        {
            who = _feed.Callsign + "  ·  " + rk2[..rk2.IndexOf(' ', StringComparison.Ordinal)]; // long callsign: keep the rank, drop the total
        }
        Text(_body, who, new Vector2(PanelLeft + 176, 494), 30, Tokens.Ink, room, HorizontalAlignment.Right);
        var area = PanelMapArea(w);
        var age = now - _feed.JustInAtMs;
        var t = reduced || age < CardInMs ? float.MaxValue : age - CardInMs;
        if (reduced || age < CardInMs || age >= CardOutMs + CardMoveMs)
        {
            DrawRect(area, Tokens.Bg);
            justIn.Draw(this, area, t, _data, 1f, showNumerals: false);
            DrawRect(area, Tokens.Rule, false, 2f);
        }
        else
        {
            DrawRect(area, Tokens.Rule.WithAlpha(0.5f), false, 2f); // the card is out; it settles back into this frame
        }
        var named = justIn.Result.Finding.Kind == FindingKind.Named;
        var lineAlpha = reduced ? 1f : Mathf.Clamp((t - justIn.BloomEndMs) / 400f, 0f, 1f);
        Text(_body, _feed.JustInLine ?? "", new Vector2(PanelLeft, area.End.Y + 52), 32, (named ? Tokens.Alert : Tokens.Ink).WithAlpha(lineAlpha), w - 24, HorizontalAlignment.Left);
        Text(_body, "amber = caught  ·  ring = missed", new Vector2(PanelLeft, area.End.Y + 96), 28, Tokens.Muted, w - 24, HorizontalAlignment.Left);
        }

    /// <summary>
    /// The live panel: the current run's Field Map painting itself exactly 10 s behind the run (LiveMapQueue), so the
    /// queue watches the spots light up but the player can never use it as feedback. Amber = caught by that moment of
    /// the run; misses resolve only when the map completes and holds (JUST IN).
    /// </summary>
    private void DrawLive(float w, long now, LiveFrame live, GameView.LiveRun run, bool reduced)
    {
        Text(_display, "LIVE", new Vector2(PanelLeft, 496), 44, Tokens.Ink, w, HorizontalAlignment.Left);
        var blink = reduced ? 1f : 0.45f + (0.55f * Mathf.Abs(Mathf.Sin(now / 420f)));
        var tag = _display.GetStringSize("LIVE", HorizontalAlignment.Left, -1, 44).X;
        DrawCircle(new Vector2(PanelLeft + tag + 20, 480), 9f, Tokens.Ink.WithAlpha(blink)); // ink, not red: red ink is reserved for findings
        Text(_data, "10 S BEHIND", new Vector2(PanelLeft + tag + 40, 492), 24, Tokens.Muted, 260, HorizontalAlignment.Left);
        Text(_body, run.Callsign, new Vector2(PanelLeft + 176, 494), 30, Tokens.Ink, w - 24 - 176, HorizontalAlignment.Right);
        var area = PanelMapArea(w);
        DrawRect(area, Tokens.Bg);
        var caught = FieldMapPainter.DrawLive(this, area, run.Catches, live.CursorMs, reduced);
        DrawRect(area, Tokens.Rule, false, 2f);
        var frac = Mathf.Clamp(live.CursorMs / (float)Constants.RunLengthMs, 0f, 1f);
        var bar = new Rect2(PanelLeft, area.End.Y + 18, w - 24, 8);
        DrawRect(bar, Tokens.Rule);
        DrawRect(new Rect2(bar.Position, new Vector2(bar.Size.X * frac, bar.Size.Y)), Tokens.Ink.WithAlpha(0.8f));
        var secs = (int)(live.CursorMs / 1000);
        Text(_data, string.Create(Inv, $"0:{secs:00} of 1:00  ·  {caught} caught"), new Vector2(PanelLeft, area.End.Y + 64), 30, Tokens.Ink, w - 24, HorizontalAlignment.Left);
        Text(_body, "painted 10 s late, so it can't help the player", new Vector2(PanelLeft, area.End.Y + 104), 26, Tokens.Muted, w - 24, HorizontalAlignment.Left);
    }

    private static Rect2 PanelMapArea(float w) => new(PanelLeft, 520, w - 24, (w - 24) * 9f / 16f);

    /// <summary>
    /// The board's hero moment: ~1 s after a save (once the row has landed) the run's Field Map comes in as a card over
    /// the right two-thirds, blooms spot by spot with its ms numerals and red bracket, holds with the finding sentence,
    /// then shrinks into the JUST IN frame of the panel. Reduced motion skips it (the panel shows the settled map).
    /// </summary>
    private void DrawCard(long now, bool reduced)
    {
        var justIn = _feed.JustIn;
        var state = _feed.State;
        if (reduced || justIn is null || _feed.LiveNow.Mode == LiveMode.Painting || (_feed.LiveNow.Mode == LiveMode.Idle && state is SessionState.Countdown or SessionState.Playing))
        {
            return;
        }
        var age = now - _feed.JustInAtMs;
        if (age < CardInMs || age >= CardOutMs + CardMoveMs)
        {
            return;
        }
        var big = new Rect2(664, 214, 1168, 657); // 16:9; the plate lands on the panel's right margin and above the footer rule
        var small = PanelMapArea(PanelRight - PanelLeft);
        var inK = FieldMapPainter.Ease(Mathf.Clamp((age - CardInMs) / 450f, 0f, 1f));
        var outK = FieldMapPainter.Ease(Mathf.Clamp((age - CardOutMs) / (float)CardMoveMs, 0f, 1f));
        var mapArea = new Rect2(big.Position.Lerp(small.Position, outK), big.Size.Lerp(small.Size, outK));
        mapArea.Position += new Vector2(0, (1f - inK) * 20f); // rises into place; never past the panel's right margin
        var alpha = inK;
        var plate = new Rect2(mapArea.Position - new Vector2(24, 76 * (1f - outK)), mapArea.Size + new Vector2(48, (76 + 110) * (1f - outK)));
        // dim the table behind the hero card so it reads as one moment (and no half-covered column header peeks out)
        DrawRect(new Rect2(0, 140, 1920, 862), Tokens.Bg.WithAlpha(0.82f * alpha * (1f - outK)));
        DrawRect(plate, Tokens.Bg); // opaque from the first frame: no double exposure while the content fades in
        DrawRect(plate, Tokens.Muted.WithAlpha(0.9f * alpha * (1f - outK)), false, 2f);
        var t = age - CardInMs;
        justIn.Draw(this, mapArea, t, _data, alpha, showNumerals: outK < 0.5f, display: outK < 0.5f ? _display : null);
        if (outK > 0f)
        {
            return;
        }
        var head = _feed.Callsign + (_justInRank is { } rk ? "  ·  " + rk + " today" : "");
        Text(_display, "JUST IN", new Vector2(plate.Position.X + 24, plate.Position.Y + 56), 48, Tokens.Ink.WithAlpha(alpha), 260, HorizontalAlignment.Left);
        Text(_body, head, new Vector2(plate.Position.X + 220, plate.Position.Y + 54), 38, Tokens.Ink.WithAlpha(alpha), plate.Size.X - 260, HorizontalAlignment.Left);
        Text(_data, justIn.Result.Score.ToString(Inv), new Vector2(plate.Position.X, plate.Position.Y + 58), 56, Tokens.Ink.WithAlpha(alpha), plate.Size.X - 24, HorizontalAlignment.Right);
        var lineAlpha = alpha * Mathf.Clamp((t - justIn.BloomEndMs) / 400f, 0f, 1f);
        var sentence = justIn.Result.Finding.Sentence();
        // the red verdict is the map's headline; the counted sentence explains it in ink, clear of the plate border
        DrawMultilineString(_body, new Vector2(plate.Position.X + 24, mapArea.End.Y + 44), sentence + ".", HorizontalAlignment.Left, plate.Size.X - 48, 32, 2, Tokens.Ink.WithAlpha(lineAlpha));
    }

    /// <summary>
    /// The room's day in one glyph: every wedge sized by how many runs named that corner least-noticed, the most-named
    /// corner in red, with the pooled catch rate there vs elsewhere. Counts each run's own finding; no new evidence rule.
    /// </summary>
    private void DrawRoom(float w, float top, bool compact)
    {
        if (_room is not { Runs: > 0 } room)
        {
            return;
        }
        DrawLine(new Vector2(PanelLeft, top), new Vector2(PanelRight - 24, top), Tokens.Rule, 2f);
        var r = compact ? 44f : 56f;
        var c = new Vector2(PanelLeft + r + 4, top + (compact ? 70 : 132));
        var max = Math.Max(1, room.NamedPerCorner.Max());
        const float gap = 0.09f;
        for (var q = 0; q < 4; q++)
        {
            var start = (q * Mathf.Pi / 2f) + gap;
            var end = ((q + 1) * Mathf.Pi / 2f) - gap;
            var rq = r * (0.45f + (0.55f * room.NamedPerCorner[q] / max));
            var color = room.Top is { } tc && (int)tc == q ? Tokens.Alert : Tokens.Before.WithAlpha(0.75f);
            var pts = new Vector2[18];
            pts[0] = c + (Vector2.FromAngle((start + end) / 2f) * 3f);
            for (var s = 0; s < 17; s++)
            {
                pts[s + 1] = c + (Vector2.FromAngle(Mathf.Lerp(start, end, s / 16f)) * rq);
            }
            DrawColoredPolygon(pts, color);
        }
        var x = PanelLeft + (2 * r) + 32;
        var tw = PanelRight - 24 - x;
        var runs = string.Create(Inv, $"{room.Runs} {(room.Runs == 1 ? "run" : "runs")}");
        if (!compact)
        {
            Text(_display, "THE ROOM TODAY", new Vector2(PanelLeft, top + 50), 40, Tokens.Muted, w, HorizontalAlignment.Left);
        }
        var y0 = top + (compact ? 56 : 124);
        if (room.Top is { } corner)
        {
            var word = Geometry.CornerName(corner);
            Text(_body, compact ? "room today: " + word : word, new Vector2(x, y0), compact ? 34 : 46, Tokens.Alert, tw, HorizontalAlignment.Left);
            Text(_body, string.Create(Inv, $"least-noticed in {room.TopCount} of {runs}"), new Vector2(x, y0 + (compact ? 38 : 40)), compact ? 26 : 30, Tokens.Ink, tw, HorizontalAlignment.Left);
            if (!compact && room.CatchRate[(int)corner] is { } there && room.RateElsewhere(corner) is { } elsewhere)
            {
                var rates = string.Create(Inv, $"caught there {there * 100:0}%, elsewhere {elsewhere * 100:0}%");
                if (_body.GetStringSize(rates, HorizontalAlignment.Left, -1, 28).X > tw)
                {
                    rates = string.Create(Inv, $"{there * 100:0}% there, {elsewhere * 100:0}% elsewhere");
                }
                Text(_body, rates, new Vector2(x, y0 + 72), 26, Tokens.Muted, tw, HorizontalAlignment.Left);
            }
        }
        else
        {
            Text(_body, compact ? "room today: no single corner" : "no single corner yet", new Vector2(x, y0), compact ? 34 : 40, Tokens.Ink, tw, HorizontalAlignment.Left);
            Text(_body, string.Create(Inv, $"across {runs} today"), new Vector2(x, y0 + (compact ? 38 : 40)), compact ? 26 : 30, Tokens.Muted, tw, HorizontalAlignment.Left);
        }
    }

    /// <summary>What the glyph means, once, at the bottom of the panel.</summary>
    private void DrawLegend(float w)
    {
        DrawLine(new Vector2(PanelLeft, 864), new Vector2(PanelRight - 24, 864), Tokens.Rule, 2f);
        var legend = new BoardRow("legend", "", 0, "", 0, 0, GlyphKind.Named, Glance.Core.Corner.LowerRight, "lower right");
        Glyph(new Vector2(PanelLeft + 30, 916), 26f, legend, 1f);
        Text(_body, "red wedge = least-noticed corner", new Vector2(PanelLeft + 74, 908), 28, Tokens.Muted, w - 98, HorizontalAlignment.Left);
        Text(_body, "all grey = even field", new Vector2(PanelLeft + 74, 944), 28, Tokens.Muted, w - 98, HorizontalAlignment.Left);
    }

    /// <summary>Four quarter-wedges laid out like the screen's corners; the named corner in red ink.</summary>
    private void Glyph(Vector2 c, float r, BoardRow row, float alpha)
    {
        if (row.Glyph == GlyphKind.TooFew)
        {
            DrawLine(c + new Vector2(-r * 0.6f, 0), c + new Vector2(r * 0.6f, 0), Tokens.Muted.WithAlpha(alpha), 4f);
            return;
        }
        const float gap = 0.09f;
        for (var q = 0; q < 4; q++)
        {
            // screen angles (y down): lower right 0..90°, lower left 90..180°, upper left 180..270°, upper right 270..360°
            var start = (q * Mathf.Pi / 2f) + gap;
            var end = ((q + 1) * Mathf.Pi / 2f) - gap;
            var named = row.Glyph == GlyphKind.Named && row.Corner is { } corner && (int)corner == q;
            var color = named ? Tokens.Alert : Tokens.Before.WithAlpha(0.75f);
            var pts = new Vector2[18];
            pts[0] = c + (Vector2.FromAngle((start + end) / 2f) * 3f);
            for (var s = 0; s < 17; s++)
            {
                pts[s + 1] = c + (Vector2.FromAngle(Mathf.Lerp(start, end, s / 16f)) * r);
            }
            DrawColoredPolygon(pts, color.WithAlpha(alpha));
        }
    }

    private void Text(Font font, string text, Vector2 pos, int size, Color color, float width, HorizontalAlignment align = HorizontalAlignment.Center) =>
        DrawString(font, pos, text, align, width, size, color);
}
