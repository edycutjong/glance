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
    private const long CardOutMs = 6_800; // the JUST IN stage holds this long, then folds back into the panel: inside the live queue's 8 s hold
    private const long CardMoveMs = 650;
    private const float CompactRight = 580; // the table's right edge while the stage is open
    private static readonly Rect2 PanelPlate = new(PanelLeft - 24, 168, PanelRight - PanelLeft + 24, 812);
    private static readonly Rect2 StagePlate = new(620, 168, PanelRight - 620, 812);
    private static readonly Rect2 StageMap = new(680, 240, 1116, 628); // 16:9, the map a queue reads from three metres
    private float _stageK; // 0 = full table + panel, 1 = compact table + stage (eased when drawn)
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
        var target = StageWanted(Now()) ? 1f : 0f;
        _stageK = _feed.ReducedMotion ? target : Mathf.MoveToward(_stageK, target, (float)delta / (CardMoveMs / 1000f));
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
            SessionState.Playing when _feed.PlayMs is > 4_000 and < 6_000 && _feed.LiveNow.Mode != LiveMode.Painting && _stageK >= 1f => "board-wait",
            SessionState.Playing when _feed.PlayMs > 40_000 && _feed.LiveNow.Mode == LiveMode.Painting => "board-live",
            SessionState.Result when _feed.LastRecordedId is not null && since is > 1_300 and < 3_000 => "board-landing",
            SessionState.Result or SessionState.Attract when _feed.LiveNow.Mode == LiveMode.Holding && Now() - _feed.JustInAtMs is > 3_000 and < 5_000 => "board-card",
            SessionState.Attract when _rows.Count > 0 && Now() - _feed.JustInAtMs > JustInMs + 1_000 => "board-room",
            SessionState.Result or SessionState.Attract when _feed.LastRecordedId is not null && _stageK <= 0f && Now() - _feed.JustInAtMs > CardOutMs + CardMoveMs + 500 => "board-settled",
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
        // the day's best map, faint, behind everything (a static ghost from the stored trace, not a replay);
        // it fades out while the stage is open, so the only map on screen then is the live or just-in one
        var sk = FieldMapPainter.Ease(_stageK);
        if (sk < 1f)
        {
            _feed.BestMap?.Draw(this, new Rect2(0, 0, 1920, 1080), float.MaxValue, _data, 0.09f * (1f - sk), showNumerals: false, inset: false, clear: TableClear(sk)); // never under a row's text
        }

        DrawRect(new Rect2(0, 0, 1920, 139), Tokens.Bg); // the ghost stays behind the table, never in the header band
        // header
        Text(_display, "GLANCE", new Vector2(TableLeft, 104), 88, Tokens.Ink, 400, HorizontalAlignment.Left);
        Text(_display, "TODAY'S FIELD", new Vector2(TableLeft + 336, 104), 48, Tokens.Muted, 500, HorizontalAlignment.Left);
        var day = DateTime.Now.ToString("ddd d MMM", Inv).ToUpperInvariant();
        Text(_data, day, new Vector2(PanelLeft, 76), 30, Tokens.Muted, PanelRight - PanelLeft, HorizontalAlignment.Right);
        Text(_data, string.Create(Inv, $"{_todayCount} {(_todayCount == 1 ? "run" : "runs")} today"), new Vector2(PanelLeft, 114), 30, Tokens.Ink, PanelRight - PanelLeft, HorizontalAlignment.Right);
        DrawLine(new Vector2(TableLeft, 138), new Vector2(PanelRight, 138), Tokens.Rule, 2f);

        DrawTable(now, reduced, sk);
        if (sk < 1f)
        {
            DrawPanel(now, reduced);
        }
        if (sk > 0f)
        {
            DrawStage(now, reduced, sk);
        }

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

    private void DrawTable(long now, bool reduced, float sk)
    {
        // while a run is on the stage the table compacts to rank, callsign, corner glyph and score: never covered,
        // so the top 10 is always a finished, readable ranking (P1d r3 finding)
        var right = Mathf.Lerp(TableRight, CompactRight, sk);
        var callX = Mathf.Lerp(TableLeft + 120, TableLeft + 90, sk);
        var callW = Mathf.Lerp(380, 246, sk);
        var glyphX = Mathf.Lerp(TableLeft + 534, CompactRight - 136, sk);
        var glyphR = Mathf.Lerp(34, 24, sk);
        var scoreRight = Mathf.Lerp(TableRight - 220, CompactRight, sk);
        var full = 1f - Mathf.Clamp(sk * 2f, 0f, 1f); // the corner word and edge speed fade out first

        // column labels
        var label = Tokens.Muted;
        Text(_body, "RANK", new Vector2(TableLeft, 192), 28, label, 120, HorizontalAlignment.Left);
        Text(_body, "CALLSIGN", new Vector2(callX, 192), 28, label, 400, HorizontalAlignment.Left);
        // compact: the glyph column has no word of its own; a short label 6 px before SCORE read as "LEAST SCORE"
        Text(_body, "LEAST-NOTICED", new Vector2(TableLeft + 500, 192), 28, label.WithAlpha(full), 300, HorizontalAlignment.Left);
        Text(_body, "SCORE", new Vector2(scoreRight - 220, 192), 28, label, 220, HorizontalAlignment.Right);
        Text(_body, "EDGE SPEED", new Vector2(TableRight - 200, 192), 28, label.WithAlpha(full), 200, HorizontalAlignment.Right);

        // ruled rows: ten slots always, so an empty board still reads as a board
        for (var i = 0; i <= 10; i++)
        {
            var y = RowTop + (i * RowH);
            DrawLine(new Vector2(TableLeft, y), new Vector2(right, y), Tokens.Rule, i == 0 ? 2f : 1f);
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
            var plate = new Rect2(TableLeft, RowTop + (3.9f * RowH), right - TableLeft, 92);
            DrawRect(plate, Tokens.Bg);
            DrawRect(plate, Tokens.Rule, false, 2f);
            const string first = "FIRST RUN SETS TODAY'S SCORE TO BEAT";
            var fs = Fit(_display, first, plate.Size.X - 40, 56, 28);
            Text(_display, first, new Vector2(TableLeft, plate.Position.Y + 46 + (fs * 0.36f)), fs, Tokens.Ink, plate.Size.X); // caps centred in the plate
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
                DrawRect(new Rect2(TableLeft - 8, y + 2, (right - TableLeft + 16) * grow, RowH - 4), Tokens.Ink.WithAlpha(0.07f * Mathf.Max(glow, 0.35f))); // amber means "noticed" only
                DrawRect(new Rect2(TableLeft - 20, y + 6, 8, RowH - 12), Tokens.Ink.WithAlpha(Mathf.Max(glow, 0.4f)));
            }
            var alpha = grow;
            var x = TableLeft + ((1f - grow) * 120f);
            var top = row.Rank == 1;
            Text(_data, row.RankLabel, new Vector2(x, y + 52), 40, Tokens.Ink.WithAlpha(alpha), 110, HorizontalAlignment.Left);
            Text(_body, row.Callsign, new Vector2(x + (callX - TableLeft), y + 52), Fit(_body, row.Callsign, callW, 40, 28), Tokens.Ink.WithAlpha(alpha), callW + 10, HorizontalAlignment.Left);
            // the corner glyph lands last: in from 2.4x with a red ring, the moment the queue reads the finding
            var land = reduced || !a.Fresh ? 1f : FieldMapPainter.Ease(Mathf.Clamp((age - 300) / 550f, 0f, 1f));
            var gc = new Vector2(x + (glyphX - TableLeft), y + (RowH / 2));
            if (land < 1f && age > 300)
            {
                Glyph(gc, glyphR * (1f + (1.4f * (1f - land))), row, land * alpha);
            }
            else
            {
                Glyph(gc, glyphR, row, alpha);
            }
            if (a.Fresh && !reduced && age is > 750 and < 1_500 && row.Glyph == GlyphKind.Named)
            {
                var k = (age - 750) / 750f;
                DrawArc(gc, glyphR + (k * 3f), 0, Mathf.Tau, 48, Tokens.Alert.WithAlpha(1f - k), 3f, true); // stays inside the row
            }
            Text(_body, row.CornerWord, new Vector2(x + 584, y + 50), 34, (row.Glyph == GlyphKind.Named ? Tokens.Ink : Tokens.Muted).WithAlpha(alpha * full), 240, HorizontalAlignment.Left);
            var shownScore = reduced || !a.Fresh ? row.Score : (int)Mathf.Round(row.Score * FieldMapPainter.Ease(Mathf.Clamp((age - 200) / 900f, 0f, 1f)));
            Text(_data, shownScore.ToString(Inv), new Vector2(scoreRight - 220, y + 54), (int)Mathf.Lerp(50, 44, sk), Tokens.Ink.WithAlpha(alpha), 220, HorizontalAlignment.Right);
            Text(_data, string.Create(Inv, $"{row.EdgeMs} ms"), new Vector2(TableRight - 200, y + 50), 32, Tokens.Muted.WithAlpha(alpha * full), 200, HorizontalAlignment.Right);
        }

        if (_outsideTop is not null && now - _outsideAtMs < HighlightMs)
        {
            var fade = Mathf.Clamp(1f - ((now - _outsideAtMs - (HighlightMs - 1500)) / 1500f), 0f, 1f);
            Text(_data, "just in   " + _outsideTop, new Vector2(TableLeft, RowTop + (10 * RowH) + 52), 32, Tokens.Ink.WithAlpha(fade), right - TableLeft, HorizontalAlignment.Left);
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
        // the stage has folded back into this frame: the settled map stays here for the rest of the JUST IN time
        DrawRect(area, Tokens.Bg);
        justIn.Draw(this, area, float.MaxValue, _data, 1f, showNumerals: false);
        DrawRect(area, Tokens.Rule, false, 2f);
        var named = justIn.Result.Finding.Kind == FindingKind.Named;
        var lineAlpha = 1f;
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
    /// When the stage opens: a run is on (countdown or play), its map is painting 10 s behind, or a just-saved map is
    /// holding. Otherwise the full table and the panel (beat this, the room today) own the screen.
    /// </summary>
    private bool StageWanted(long now)
    {
        var live = _feed!.LiveNow;
        var playing = _feed.State is SessionState.Countdown or SessionState.Playing;
        if (live.Mode == LiveMode.Painting && _feed.LiveRunOf(live.RunId) is not null)
        {
            return true;
        }
        if (_feed.JustIn is not null && now - _feed.JustInAtMs < CardOutMs && (live.Mode == LiveMode.Holding || !playing))
        {
            return true;
        }
        return playing;
    }

    /// <summary>
    /// The booth stage: one big printout the queue reads from three metres. NOW PLAYING shows the empty chart and when
    /// the paint starts; LIVE paints the run's catches exactly 10 s behind (never feedback for the player); JUST IN
    /// completes the same map with its ms numerals, the red-ink verdict and the counted sentence, holds, then folds
    /// back into the panel. It opens out of the panel and closes into it (the map lerps to the panel's frame).
    /// </summary>
    private void DrawStage(long now, bool reduced, float sk)
    {
        var plate = LerpRect(PanelPlate, StagePlate, sk);
        var map = LerpRect(PanelMapArea(PanelRight - PanelLeft), StageMap, sk);
        var fill = Mathf.Clamp(sk * 3f, 0f, 1f);
        DrawRect(plate, Tokens.Bg.WithAlpha(fill));
        DrawRect(plate, Tokens.Rule.WithAlpha(fill), false, 2f);
        var ta = Mathf.Clamp((sk - 0.55f) / 0.45f, 0f, 1f); // words only once the stage is mostly open
        var hx = plate.Position.X + 36;
        var hw = plate.Size.X - 72;
        var hy = plate.Position.Y + 54;
        var live = _feed!.LiveNow;
        var liveRun = _feed.LiveRunOf(live.RunId);
        var justIn = _feed.JustIn;
        var playing = _feed.State is SessionState.Countdown or SessionState.Playing;
        DrawRect(map, Tokens.Bg);
        if (live.Mode == LiveMode.Painting && liveRun is not null)
        {
            var tag = _display.GetStringSize("LIVE", HorizontalAlignment.Left, -1, 52).X;
            Text(_display, "LIVE", new Vector2(hx, hy), 52, Tokens.Ink.WithAlpha(ta), 200, HorizontalAlignment.Left);
            var blink = reduced ? 1f : 0.45f + (0.55f * Mathf.Abs(Mathf.Sin(now / 420f)));
            DrawCircle(new Vector2(hx + tag + 22, hy - 18), 10f, Tokens.Ink.WithAlpha(blink * ta)); // ink, not red: red ink is reserved for findings
            Text(_data, "10 S BEHIND THE RUN", new Vector2(hx + tag + 46, hy - 4), 28, Tokens.Muted.WithAlpha(ta), 420, HorizontalAlignment.Left);
            Text(_body, liveRun.Callsign, new Vector2(hx, hy - 2), Fit(_body, liveRun.Callsign, hw - tag - 480, 40, 28), Tokens.Ink.WithAlpha(ta), hw, HorizontalAlignment.Right);
            var caught = FieldMapPainter.DrawLive(this, map, liveRun.Catches, live.CursorMs, reduced);
            DrawRect(map, Tokens.Rule, false, 2f);
            var frac = Mathf.Clamp(live.CursorMs / (float)Constants.RunLengthMs, 0f, 1f);
            var bar = new Rect2(map.Position.X, map.End.Y + 18, map.Size.X, 10);
            DrawRect(bar, Tokens.Rule);
            DrawRect(new Rect2(bar.Position, new Vector2(bar.Size.X * frac, bar.Size.Y)), Tokens.Ink.WithAlpha(0.8f));
            var secs = (int)(live.CursorMs / 1000);
            Text(_data, string.Create(Inv, $"0:{secs:00} of 1:00  ·  {caught} caught"), new Vector2(map.Position.X, map.End.Y + 70), 34, Tokens.Ink.WithAlpha(ta), map.Size.X, HorizontalAlignment.Left);
            Text(_body, "10 s late, so it can't help the player", new Vector2(map.Position.X, map.End.Y + 68), 28, Tokens.Muted.WithAlpha(ta), map.Size.X, HorizontalAlignment.Right);
            LiveKey(map, ta);
        }
        else if (justIn is not null && now - _feed.JustInAtMs < JustInMs && (live.Mode == LiveMode.Holding || !playing))
        {
            // the same map completes: misses resolve, ms numerals print, the verdict lands (the painter's own settle)
            var age = now - _feed.JustInAtMs;
            var words = sk > 0.6f;
            Text(_display, "JUST IN", new Vector2(hx, hy), 52, Tokens.Ink.WithAlpha(ta), 240, HorizontalAlignment.Left);
            var score = justIn.Result.Score.ToString(Inv);
            var sw = _data.GetStringSize(score, HorizontalAlignment.Left, -1, 64).X;
            var head = _feed.Callsign + (_justInRank is { } rk ? "  ·  " + rk + " today" : "");
            Text(_body, head, new Vector2(hx + 230, hy - 2), Fit(_body, head, hw - 230 - sw - 40, 40, 28), Tokens.Ink.WithAlpha(ta), hw - 230 - sw - 40, HorizontalAlignment.Left);
            Text(_data, score, new Vector2(hx, hy + 2), 64, Tokens.Ink.WithAlpha(ta), hw, HorizontalAlignment.Right);
            justIn.Draw(this, map, reduced ? float.MaxValue : justIn.BloomEndMs + age, _data, 1f, showNumerals: words, display: words ? _display : null);
            DrawRect(map, Tokens.Rule, false, 2f);
            var lineAlpha = ta * (reduced ? 1f : Mathf.Clamp((age - 250) / 400f, 0f, 1f));
            var sentence = justIn.Result.Finding.Sentence() + ".";
            var one = _body.GetStringSize(sentence, HorizontalAlignment.Left, -1, 32).X;
            var wrap = one <= map.Size.X ? map.Size.X : Mathf.Min(map.Size.X, (one * 0.5f) + 60f); // two balanced lines, never one orphan word
            DrawMultilineString(_body, new Vector2(map.Position.X, map.End.Y + 50), sentence, HorizontalAlignment.Left, wrap, 32, 2, Tokens.Ink.WithAlpha(lineAlpha));
        }
        else if (playing)
        {
            // the empty chart waiting for the run: who is playing, and when the paint starts (no live score: the map
            // stays a surprise for the player until their run ends)
            Text(_display, "NOW PLAYING", new Vector2(hx, hy), 52, Tokens.Muted.WithAlpha(ta), 400, HorizontalAlignment.Left);
            var pulse = reduced ? 1f : 0.55f + (0.45f * Mathf.Sin(now / 260f));
            var nw = _display.GetStringSize("NOW PLAYING", HorizontalAlignment.Left, -1, 52).X;
            DrawCircle(new Vector2(hx + nw + 24, hy - 18), 10f, Tokens.Ink.WithAlpha(pulse * ta));
            Text(_body, _feed.Callsign, new Vector2(hx, hy - 2), Fit(_body, _feed.Callsign, hw - nw - 80, 40, 28), Tokens.Ink.WithAlpha(ta), hw, HorizontalAlignment.Right);
            FieldMapPainter.DrawLive(this, map, [], 0, reduced);
            DrawRect(map, Tokens.Rule, false, 2f);
            var startsIn = _feed.LiveStartsInMs;
            var big = startsIn > 0 ? string.Create(Inv, $"LIVE MAP IN {Mathf.CeilToInt(startsIn / 1000f)} S") : "LIVE MAP STARTING";
            var cy = map.Position.Y + (map.Size.Y * 0.5f);
            DrawRect(new Rect2(map.Position.X + (map.Size.X * 0.22f), cy - 62, map.Size.X * 0.56f, 112), Tokens.Bg.WithAlpha(0.94f));
            Text(_display, big, new Vector2(map.Position.X, cy + 4), 64, Tokens.Ink.WithAlpha(ta), map.Size.X);
            Text(_body, "then it paints every catch, always 10 s behind the run", new Vector2(map.Position.X, cy + 40), 28, Tokens.Muted.WithAlpha(ta), map.Size.X);
            var elapsed = _feed.State == SessionState.Countdown ? 0 : _feed.PlayMs;
            var frac = Mathf.Clamp(elapsed / (float)Constants.RunLengthMs, 0f, 1f);
            var bar = new Rect2(map.Position.X, map.End.Y + 18, map.Size.X, 10);
            DrawRect(bar, Tokens.Rule);
            DrawRect(new Rect2(bar.Position, new Vector2(bar.Size.X * frac, bar.Size.Y)), Tokens.Muted.WithAlpha(0.8f)); // the run itself; the paint bar (ink) follows 10 s later
            Text(_data, _feed.State == SessionState.Countdown ? "starting" : string.Create(Inv, $"0:{elapsed / 1000:00} of 1:00 into the run"), new Vector2(map.Position.X, map.End.Y + 70), 34, Tokens.Ink.WithAlpha(ta), map.Size.X, HorizontalAlignment.Left);
        }
    }

    /// <summary>The live map's key, inside its top-left corner on plain ground: what amber and a grey ring mean here.</summary>
    private void LiveKey(Rect2 map, float alpha)
    {
        var at = map.Position + new Vector2(18, 18);
        DrawRect(new Rect2(at, new Vector2(330, 84)), Tokens.Bg.WithAlpha(0.92f * alpha));
        DrawCircle(at + new Vector2(16, 24), 10f, Tokens.After.WithAlpha(alpha), true, -1, true);
        Text(_body, "caught so far", new Vector2(at.X + 40, at.Y + 34), 28, Tokens.Ink.WithAlpha(alpha), 290, HorizontalAlignment.Left);
        DrawCircle(at + new Vector2(16, 62), 10f, Tokens.Before.WithAlpha(0.8f * alpha), false, 2f, true);
        Text(_body, "not caught yet", new Vector2(at.X + 40, at.Y + 72), 28, Tokens.Muted.WithAlpha(alpha), 290, HorizontalAlignment.Left);
    }

    /// <summary>Ghost spots stay out of every row that carries text, the column labels and the empty-board plate.</summary>
    private Rect2[] TableClear(float sk)
    {
        var right = Mathf.Lerp(TableRight, CompactRight, sk);
        var zones = new List<Rect2>
        {
            new(0, 138, 1920, RowTop - 138),
            new(right + 12, 138, 1920 - right, 870),
        };
        for (var i = 0; i < Math.Max(_rows.Count, 0); i++)
        {
            zones.Add(new Rect2(TableLeft - 12, RowY(i) + 2, right - TableLeft + 24, RowH - 4));
        }
        if (_outsideTop is not null)
        {
            zones.Add(new Rect2(TableLeft - 12, RowTop + (10 * RowH), right - TableLeft + 24, RowH));
        }
        return [.. zones];
    }

    private static Rect2 LerpRect(Rect2 a, Rect2 b, float k) => new(a.Position.Lerp(b.Position, k), a.Size.Lerp(b.Size, k));

    /// <summary>The largest size (down to <paramref name="min"/>) at which <paramref name="text"/> fits <paramref name="width"/>.</summary>
    private static int Fit(Font font, string text, float width, int size, int min)
    {
        var w = font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;
        return w <= width || w <= 0 ? size : Math.Max(min, (int)(size * width / w));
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
            Text(_body, string.Create(Inv, $"least-noticed in {room.TopCount} of {runs}"), new Vector2(x, y0 + (compact ? 38 : 40)), compact ? 28 : 30, Tokens.Ink, tw, HorizontalAlignment.Left);
            if (!compact && room.CatchRate[(int)corner] is { } there && room.RateElsewhere(corner) is { } elsewhere)
            {
                var rates = string.Create(Inv, $"caught there {there * 100:0}%, elsewhere {elsewhere * 100:0}%");
                if (_body.GetStringSize(rates, HorizontalAlignment.Left, -1, 28).X > tw)
                {
                    rates = string.Create(Inv, $"{there * 100:0}% there, {elsewhere * 100:0}% elsewhere");
                }
                Text(_body, rates, new Vector2(x, y0 + 74), 28, Tokens.Muted, tw, HorizontalAlignment.Left);
            }
        }
        else
        {
            Text(_body, compact ? "room today: no single corner" : "no single corner yet", new Vector2(x, y0), compact ? 34 : 40, Tokens.Ink, tw, HorizontalAlignment.Left);
            Text(_body, string.Create(Inv, $"across {runs} today"), new Vector2(x, y0 + (compact ? 38 : 40)), compact ? 28 : 30, Tokens.Muted, tw, HorizontalAlignment.Left);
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
