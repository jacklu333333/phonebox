using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace PhoneBox.Agent;

/// <summary>
/// What the phone camera needs to know to run, as one small object: the production wiring (T3) fills it from
/// <c>PhoneCamConfig</c> (Config.cs) on every poll, the tests and the spike hand it a lambda. Defaults mirror
/// plan §4: USB first (an adb forward to the phone's abstract <c>phonebox_cam</c> socket), the phone's LAN
/// listener on <see cref="PhoneCam.LanPort"/> only when the user enabled LAN sharing in-app for that session.
/// </summary>
public sealed class PhoneCamOptions
{
    public bool Enabled { get; init; }
    /// <summary>"usb" (default) or "lan" (the phone's own TCP listener on its Wi-Fi address).</summary>
    public string SourceMode { get; init; } = "usb";
    /// <summary>The phone's Wi-Fi address, for source mode "lan".</summary>
    public string? LanHost { get; init; }
    /// <summary>The phone's LAN listener port — finding 13: never hardcoded for the USB forward, which takes its
    /// own free port from <see cref="UsbLink.FreeLoopbackPort"/>.</summary>
    public int Port { get; init; } = PhoneCam.LanPort;
    /// <summary>Frames per second the queue targets (finding 20); the phone streams 1280x720@30 by default.</summary>
    public int Fps { get; init; } = 30;
}

/// <summary>
/// The phone's camera as a computer webcam: the agent reads the phone's MJPEG stream — per frame a 4-byte
/// big-endian length then that many JPEG bytes (plan §3, the one transport every sink consumes) — keeps the
/// newest frames in a bounded queue and hands them to the platform sink (T2b: ffmpeg into v4l2loopback on
/// Linux, a Media Foundation source on Windows, the CMIO extension on macOS). Reconnects by itself with
/// PhoneMic's backoff; a stream that goes silent trips the 5 s stall watchdog (finding 9) into error, a tear
/// down and a retry. No scrcpy: the phone app streams its own camera (plan §1).
/// </summary>
public partial class PhoneCam : BackgroundService
{
    /// <summary>The phone's LAN listener port (finding 13); the USB forward uses its own free loopback port.</summary>
    public const int LanPort = 38999;
    /// <summary>The frames per second the queue targets (finding 20).</summary>
    public const int TargetFps = 30;
    /// <summary>How many frames the queue holds: at 30 fps that is ~130 ms of slack, and latency never piles up.</summary>
    public const int QueueCapacity = 4;
    /// <summary>No complete frame for this long is a stall (finding 9): error, tear down, retry with a backoff.</summary>
    public const int StallTimeoutMs = 5000;
    internal const long MinLiveMs = 2000;
    /// <summary>How often the read loop looks at the settings (to stop when the camera is turned off), as PhoneMic does.</summary>
    internal const int ConfigCheckMs = 1000;

    private readonly Func<PhoneCamOptions> _config;
    /// <summary>Opens the stream to the phone. Tests point it at a fake MJPEG source on localhost; T2b wires the
    /// real connect (adb forward + socket for "usb", the phone's LAN listener for "lan").</summary>
    private readonly Func<CancellationToken, Task<Stream>>? _source;
    private readonly ILogger<PhoneCam> _log;
    private readonly int _stallTimeoutMs;
    private Stream? _stream;

    public PhoneCam(Func<PhoneCamOptions> config, Func<CancellationToken, Task<Stream>>? source, ILogger<PhoneCam> log)
        : this(config, source, log, StallTimeoutMs) { }

    internal PhoneCam(Func<PhoneCamOptions> config, Func<CancellationToken, Task<Stream>>? source, ILogger<PhoneCam> log, int stallTimeoutMs)
    {
        _config = config; _source = source; _log = log; _stallTimeoutMs = stallTimeoutMs;
    }

    // ------------------------------------------------------------ state for the settings page and the panel
    private volatile string _state = "off";
    private volatile string? _problem;
    private long _liveSince, _lostAt, _lastFrameAt;
    public int Reconnects { get; private set; }
    /// <summary>How long the last reconnect took, from losing the stream to frames again (ms), or -1.</summary>
    public long LastRecoveryMs { get; private set; } = -1;

    /// <summary>off, waiting (no source to connect to), connecting, live or error.</summary>
    public string State => _state;

    /// <summary>The state in a few words (settings page, panel).</summary>
    public string StateText => _state switch
    {
        "off" => "Off",
        "waiting" => "No camera",
        "connecting" => "Connecting…",
        "error" => "Error",
        _ => "Live",
    };

    public bool Enabled => _config().Enabled;

    /// <summary>Tests: what <see cref="StateText"/> says for a state, without running a session.</summary>
    internal void SetStateForTest(string state) => SetState(state);

    private void SetState(string state, string? problem = null)
    {
        if (state == _state && problem == _problem) return;
        _state = state; _problem = problem;
        if (problem is not null) _log.LogWarning("phone cam: {State}: {Problem}", state, problem);
    }

    /// <summary>Tests and the snapshot: why the camera is not live, in a few words.</summary>
    internal string? Problem => _problem;

    // ------------------------------------------------------------ the frames: a bounded queue, drop-to-latest (finding 20)
    private readonly ConcurrentQueue<byte[]> _frames = new();
    private int _frameCount, _dropped;

    public int Frames => Volatile.Read(ref _frameCount);
    public int DroppedFrames => Volatile.Read(ref _dropped);
    public int QueueDepth => _frames.Count;

    /// <summary>
    /// The measured age of the newest complete frame (finding 20): reported, never promised. Null until the first
    /// frame of a session arrives.
    /// </summary>
    public long? FrameAgeMs => Interlocked.Read(ref _lastFrameAt) is var last and > 0 ? Environment.TickCount64 - last : null;

    /// <summary>
    /// The bounded queue between the parser and the sink: at the target 30 fps it never grows past
    /// <see cref="QueueCapacity"/>, so a slow sink never turns into growing latency — the oldest frames go and
    /// the consumer always sees the newest one (drop-to-latest).
    /// </summary>
    internal void Enqueue(byte[] frame)
    {
        _frames.Enqueue(frame);
        Interlocked.Increment(ref _frameCount);
        while (_frames.Count > QueueCapacity && _frames.TryDequeue(out _)) Interlocked.Increment(ref _dropped);
    }

    /// <summary>The next frame for the sink (T2b's writer pulls from here).</summary>
    internal bool TryDequeueFrame(out byte[]? frame) => _frames.TryDequeue(out frame);

    private void ClearFrames()
    {
        while (_frames.TryDequeue(out _)) { }
    }

    public object Snapshot() => new
    {
        enabled = _config().Enabled,
        state = _state,
        text = StateText,
        problem = _problem,
        frames = Frames,
        // the measured age of the newest complete frame (finding 20)
        frameAgeMs = FrameAgeMs,
        queueDepth = QueueDepth,
        droppedFrames = DroppedFrames,
        reconnects = Reconnects,
        lastRecoveryMs = LastRecoveryMs,
        liveForS = _state == "live" ? (Environment.TickCount64 - Interlocked.Read(ref _liveSince)) / 1000 : 0,
    };

    // ------------------------------------------------------------ the loops
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var o = _config();
                if (!o.Enabled)
                {
                    // a session after turning it back on is a first connection, not a reconnect
                    if (_state != "off") await StopSequenceAsync(ct);
                    SetState("off");
                    failures = 0;
                    Interlocked.Exchange(ref _lostAt, 0);
                    await Delay(1000, ct);
                    continue;
                }
                if (_source is null)
                {
                    // the connect itself (adb forward + socket, or the phone's LAN listener) is T2b's: until it
                    // lands there is nothing to connect to, and that reads as waiting, not error
                    SetState("waiting", "no camera source is wired yet");
                    await Delay(1000, ct);
                    continue;
                }
                if (AdbReverse.SessionEnding) { await Delay(2000, ct); continue; }
                long liveMs = -1;
                try { liveMs = await RunSession(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { SetState("error", ex.Message); }
                // a dead stream leaves no socket, writer or forward behind before the next try
                await TeardownAsync(ct);
                if (_state == "live") SetState("connecting");
                // recovery is timed from the first loss, across the failed attempts that may follow it
                if (liveMs >= 0 || Interlocked.Read(ref _lostAt) == 0) Interlocked.Exchange(ref _lostAt, Environment.TickCount64);
                failures = NextFailures(failures, liveMs);
                await Delay(RetryDelayMs(failures), ct);
            }
        }
        finally
        {
            await StopSequenceAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// One camera run: connect, read framed JPEGs until the stream ends or the watchdog trips, keep the newest
    /// frames in the queue. How long frames flowed (ms), or -1 if none did.
    /// </summary>
    private async Task<long> RunSession(CancellationToken ct)
    {
        SetState("connecting", _problem);
        var source = _source ?? throw new InvalidOperationException("no camera source is wired");
        var stream = await source(ct);
        _stream = stream;
        var started = Environment.TickCount64;
        Interlocked.Exchange(ref _lastFrameAt, 0);
        // the watchdog: a complete frame must arrive within _stallTimeoutMs of the previous one (finding 9)
        var deadline = started + _stallTimeoutMs;
        var checkedAt = started;
        long liveMs = -1;
        while (!ct.IsCancellationRequested)
        {
            var read = await PhoneCamFraming.ReadAsync(stream, deadline, ct);
            if (read.Result != PhoneCamRead.Frame)
            {
                if (read.Result == PhoneCamRead.PartialFrame)
                    // finding 19: a frame cut off by EOF is dropped, not an error — the connection is over either way
                    _log.LogInformation("phone cam: dropped a partial frame of {Bytes} bytes at the end of the stream", read.PartialBytes);
                else
                    _log.LogInformation("phone cam: the stream ended");
                return liveMs;
            }
            Interlocked.Exchange(ref _lastFrameAt, Environment.TickCount64);
            Enqueue(read.Frame!);
            deadline = Environment.TickCount64 + _stallTimeoutMs;
            if (liveMs < 0)
            {
                var lost = Interlocked.Exchange(ref _lostAt, 0);
                if (lost != 0) { LastRecoveryMs = Environment.TickCount64 - lost; Reconnects++; }
                Interlocked.Exchange(ref _liveSince, Environment.TickCount64);
                SetState("live");
                _log.LogInformation("phone cam: live after {Ms} ms{Recovery}", Environment.TickCount64 - started,
                    lost != 0 ? $", {LastRecoveryMs} ms after the stream was lost" : "");
            }
            liveMs = Environment.TickCount64 - Interlocked.Read(ref _liveSince);
            // the settings are looked at between frames (a silent stream is caught by the stall deadline instead)
            if (Environment.TickCount64 - checkedAt >= ConfigCheckMs)
            {
                checkedAt = Environment.TickCount64;
                if (!_config().Enabled) return liveMs;
            }
        }
        return liveMs;
    }

    /// <summary>
    /// The pause before the next try, as PhoneMic's: quick at first (a phone that was merely unplugged comes back
    /// fast), backing off to 5 s for a source that keeps failing.
    /// </summary>
    internal static int RetryDelayMs(int failures) =>
        failures == 0 ? 50 : failures <= 6 ? 100 : Math.Min(5000, 100 << Math.Min(failures - 6, 6));

    /// <summary>
    /// The failure count after a session that streamed for <paramref name="liveMs"/> (-1: never). Only a stream
    /// that ran for a while resets it, as PhoneMic's does: a connection that sends one frame and stalls backs off.
    /// </summary>
    internal static int NextFailures(int failures, long liveMs) => liveMs >= MinLiveMs ? 0 : failures + 1;

    private static async Task Delay(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }

    // ------------------------------------------------------------ the stop sequence (plan §4, finding 10)
    /// <summary>
    /// The full stop in the fixed order: close the socket → signal the writer to die → remove the adb forward →
    /// close the writer → state off. The platform steps are virtual for T2b's Linux sink (kill the ffmpeg,
    /// <c>adb forward --remove tcp:&lt;port&gt;</c>, close the pipe); closing the socket and turning the state off
    /// happen here.
    /// </summary>
    public async Task StopSequenceAsync(CancellationToken ct = default)
    {
        await TeardownAsync(ct);
        SetState("off");
    }

    /// <summary>The platform steps of the stop, in order, without the final state change: used between sessions
    /// too, so a dead stream leaves nothing behind before the next try.</summary>
    private async Task TeardownAsync(CancellationToken ct)
    {
        await CloseCameraSocketAsync(ct);
        SignalCameraWriterKill();
        await RemoveCameraForwardAsync(ct);
        CloseCameraWriter();
        ClearFrames();
    }

    /// <summary>Stop step 1: the stream to the phone. Closed here; T2b may add a drain before closing.</summary>
    protected virtual Task CloseCameraSocketAsync(CancellationToken ct)
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        try { stream?.Dispose(); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>Stop step 2: tell the decode writer to stop (the ffmpeg, T2b). Nothing to signal until then.</summary>
    protected virtual void SignalCameraWriterKill() { }

    /// <summary>Stop step 3: <c>adb forward --remove tcp:&lt;port&gt;</c> for the USB tunnel (PhoneMic.cs:405
    /// pattern). Nothing to remove until T2b wires the forward.</summary>
    protected virtual Task RemoveCameraForwardAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Stop step 4: close the writer's stdin once the writer has been signalled (T2b).</summary>
    protected virtual void CloseCameraWriter() { }
}

/// <summary>What one read produced: a whole frame, a clean end of stream, or a frame cut off by EOF (dropped).</summary>
internal enum PhoneCamRead
{
    Frame,
    EndOfStream,
    PartialFrame,
}

/// <summary>
/// The phone camera's wire format (plan §3): per frame a 4-byte big-endian length, then that many JPEG bytes.
/// Simple for every sink — ffmpeg's mjpeg demuxer consumes concatenated JPEGs once the prefixes are stripped
/// (T2b). The cap and the partial-frame handling are findings 19 and 10.
/// </summary>
internal static class PhoneCamFraming
{
    /// <summary>A frame past this is malformed (finding 19): the connection is dropped, not buffered.</summary>
    internal const int MaxFrameBytes = 5 * 1024 * 1024;
    internal const int LengthBytes = 4;

    /// <summary>
    /// Reads one frame from <paramref name="stream"/>. A whole frame → <see cref="PhoneCamRead.Frame"/> with its
    /// bytes; a clean EOF → <see cref="PhoneCamRead.EndOfStream"/>; EOF in the middle of a frame →
    /// <see cref="PhoneCamRead.PartialFrame"/> (the partial is dropped, not an error — finding 19). A length
    /// outside 1..<see cref="MaxFrameBytes"/> throws <see cref="InvalidDataException"/> (drop the connection);
    /// no complete frame by <paramref name="deadlineMs"/> throws <see cref="IOException"/> (the stall watchdog,
    /// finding 9).
    /// </summary>
    internal static async Task<(PhoneCamRead Result, byte[]? Frame, int PartialBytes)> ReadAsync(
        Stream stream, long deadlineMs, CancellationToken ct)
    {
        var header = new byte[LengthBytes];
        var got = await FillAsync(stream, header, deadlineMs, ct);
        if (got == 0) return (PhoneCamRead.EndOfStream, null, 0);
        if (got < LengthBytes) return (PhoneCamRead.PartialFrame, null, got);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes)
            throw new InvalidDataException(
                $"a camera frame of {length} bytes is outside the {MaxFrameBytes / (1024 * 1024)} MB cap — dropping the connection");
        var payload = new byte[length];
        got = await FillAsync(stream, payload, deadlineMs, ct);
        if (got < length) return (PhoneCamRead.PartialFrame, null, got);
        return (PhoneCamRead.Frame, payload, 0);
    }

    /// <summary>Fills the buffer until it is full or the stream ends; each read gives up at
    /// <paramref name="deadlineMs"/>, so a stream that never completes a frame ends the session (the watchdog).</summary>
    private static async Task<int> FillAsync(Stream stream, byte[] buffer, long deadlineMs, CancellationToken ct)
    {
        var got = 0;
        while (got < buffer.Length)
        {
            var remaining = (int)Math.Min(deadlineMs - Environment.TickCount64, int.MaxValue);
            if (remaining <= 0) throw new IOException("no complete camera frame from the phone for a while");
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(remaining);
            int n;
            try { n = await stream.ReadAsync(buffer.AsMemory(got), wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("no complete camera frame from the phone for a while");
            }
            if (n == 0) break; // EOF: what arrived is a partial frame (finding 19) — the caller drops it
            got += n;
        }
        return got;
    }
}
