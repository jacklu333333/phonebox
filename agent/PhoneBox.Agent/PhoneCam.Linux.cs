using System.Diagnostics;
using System.Net.Sockets;

namespace PhoneBox.Agent;

/// <summary>
/// PhoneCam's Linux half (plan §4, T2b): the real camera source — for "usb", an adb forward to the phone's
/// abstract <c>phonebox_cam</c> socket (PhoneMic.cs:340-342's pattern: a free loopback port from
/// <see cref="UsbLink.FreeLoopbackPort"/>, never the phone's 38999, finding 13) and a TCP connect through it;
/// for "lan", a TCP connect to the phone's own listener — and the Linux sink: ffmpeg (resolved the repo's way,
/// <see cref="CameraFeeds.FindFfmpeg"/> with the <c>Cameras.Ffmpeg</c> override, finding 17: a clear error when
/// absent, never a silent hang) decoding the phone's JPEG frames into a v4l2loopback device, so any V4L2 app
/// sees the phone as a webcam. The stop sequence's platform steps (finding 10) are the four hook overrides
/// below, in T2a's fixed order: close socket → kill the writer → <c>adb forward --remove</c> → close the
/// writer, whether the camera is turned off or the stream is lost.
///
/// A derived class rather than a partial of <see cref="PhoneCam"/>: C# partial classes cannot redeclare or
/// override members declared in another part, and T2a's stop hooks are virtual precisely so a platform sink can
/// override them — the pattern PhoneCamTests' RecordingCam already uses to record the stop sequence.
///
/// Platform note (the "stub" for other platforms): the csproj compiles every .cs on every platform, so this file
/// builds green everywhere; off Linux the connect factory answers with an explicit
/// <see cref="PlatformNotSupportedException"/> — PhoneCam shows it as an error with that problem text, never a
/// hang and never a fake live. The real Windows/macOS sinks are PhoneCam.Windows.cs / PhoneCam.Mac.cs — phases
/// B/C (plan §4), not this task.
/// </summary>
internal sealed class PhoneCamLinux : PhoneCam
{
    /// <summary>The phone app's abstract socket name (plan §3): the USB forward's remote end
    /// (<c>localabstract:phonebox_cam</c>, as the PhoneBox app's CameraStreamerService listens on it).</summary>
    internal const string SocketName = "phonebox_cam";

    /// <summary>
    /// The pixel format ffmpeg writes the loopback device in. Decided by PLAN-v2 §5.2: if the device's output
    /// formats include YU12/I420 → <c>yuv420p</c>, otherwise → <c>yuyv420p</c>. The plan's default
    /// (<c>yuv420p</c>) applies as of 2026-12-30 — /dev/video9 did not exist yet for the check — and the spike
    /// harness (run-linux.sh) re-derives it from <c>v4l2-ctl --list-formats-out -d /dev/video9</c> before every
    /// A1 run. This is the same constant bridge.py uses (spike script, T1); if §5.2 ever says otherwise, change
    /// it here, in bridge.py and in PLAN-v2 §5.2 together.
    /// </summary>
    internal const string PixFmt = "yuv420p";

    /// <summary>How long a connect waits for the phone (LAN or the forward's local end): a black-holed address
    /// or a phone that is not streaming yet ends the session with a clear error, never a hang.</summary>
    internal const int ConnectTimeoutMs = 5000;

    /// <summary>How often the writer loop looks for a frame. There is no signal between T2a's queue and the
    /// sink, so it polls; 5 ms is invisible against the 33 ms a 30 fps frame takes and costs almost nothing.</summary>
    internal const int WriterPollMs = 5;

    private readonly ConfigStore _cfg;
    private readonly ILogger<PhoneCam> _log;

    // --- per-session sink state: set by ConnectSourceAsync/StartSink, cleared by the stop hooks; null/0 when idle
    private Process? _ffmpeg;
    private CancellationTokenSource? _writerKill;
    private TcpClient? _tcp;
    // --- the USB tunnel's adb state ("lan" mode has none): RemoveCameraForwardAsync needs it after the session
    private string? _adbPath;
    private string? _adbSerial;
    private int _forwardPort;

    /// <summary>
    /// The source factory is passed in (it is <see cref="ConnectSourceAsync"/> here, late-bound by Program.cs:
    /// the base constructor runs before this instance exists, so a method group cannot be named there — a C#
    /// rule, not a choice). Tests pass null and call <see cref="ConnectSourceAsync"/> directly.
    /// </summary>
    public PhoneCamLinux(Func<PhoneCamOptions> config, ConfigStore cfg, ILogger<PhoneCam> log, Func<CancellationToken, Task<Stream>>? source)
        : base(config, source, log)
    {
        _cfg = cfg; _log = log;
    }

    // ------------------------------------------------------------ the source (plan §3, §4)

    /// <summary>
    /// The real connect (T2b): "usb" sets up an adb forward to the phone's abstract camera socket and connects
    /// through it; "lan" connects to the phone's own listener. Everything is bounded — a missing adb, no device,
    /// an unreachable phone or a missing ffmpeg ends the session with a clear error (PhoneCam's error state plus
    /// its backoff), never a hang. The forward is recorded as soon as it exists, so a failure after it still
    /// tears it down in the stop sequence.
    /// </summary>
    internal async Task<Stream> ConnectSourceAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException(
                "the phone camera's sink is Linux-only so far (v4l2loopback); the Windows and macOS sinks are phases B/C");

        var c = _cfg.Get().PhoneCam;
        // the settings are checked first, before anything is spawned or forwarded: a bad setting fails with its
        // own clear error, and the checks need no adb, no ffmpeg and no device
        if ((c.SourceMode ?? "usb") == "lan" && string.IsNullOrWhiteSpace(c.LanHost))
            throw new InvalidOperationException("the phone camera's source mode is \"lan\" but no phone address is set (Settings › Phone camera)");
        if (string.IsNullOrWhiteSpace(c.DevicePath))
            throw new InvalidOperationException("the phone camera's video device path is empty (Settings › Phone camera)");

        // ffmpeg first (finding 17): the repo's own resolver, with the Cameras.Ffmpeg override — not PATH behind
        // the resolver's back — and a clear error when it is absent, before any socket or forward exists
        var ffmpeg = CameraFeeds.FindFfmpeg(_cfg.Get().Cameras.Ffmpeg)
            ?? throw new FileNotFoundException(
                "ffmpeg was not found: install it, or set its path in Settings › General › Cameras (the phone camera decodes its JPEG frames with ffmpeg)");

        Stream stream;
        if ((c.SourceMode ?? "usb") == "lan")
        {
            var tcp = await ConnectTcpAsync(c.LanHost!, c.Port, ct);
            _tcp = tcp;
            stream = tcp.GetStream();
        }
        else
        {
            var adb = AdbReverse.FindAdb(_cfg.Get().AdbPath)
                ?? throw new IOException("adb was not found: install Android platform-tools, or set the adb path in Settings › Phone connection");
            var serial = await FirstAdbSerialAsync(adb, ct)
                ?? throw new IOException("no adb device: connect the phone over USB with USB debugging on (or switch the source mode to \"lan\")");
            var port = UsbLink.FreeLoopbackPort(); // finding 13: the forward's own free port, never the phone's 38999
            // PhoneMic.cs:342's pattern; recorded before connecting so a connect failure still removes it
            await AdbReverse.Adb(adb, $"-s {serial} forward tcp:{port} localabstract:{SocketName}", ct);
            Interlocked.Exchange(ref _adbPath, adb);
            Interlocked.Exchange(ref _adbSerial, serial);
            Interlocked.Exchange(ref _forwardPort, port);
            var tcp = await ConnectTcpAsync("127.0.0.1", port, ct);
            _tcp = tcp;
            stream = tcp.GetStream();
        }

        StartSink(ffmpeg, c.DevicePath);
        return stream;
    }

    /// <summary>The first attached device's serial — one phone at a time (plan §8: first serial wins), as
    /// PhoneMic takes the first of adb's device list. Null when nothing is attached, unauthorized or offline.</summary>
    private static async Task<string?> FirstAdbSerialAsync(string adb, CancellationToken ct)
    {
        var output = await AdbReverse.Adb(adb, "devices", ct);
        foreach (var line in output.Split('\n').Skip(1))
        {
            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1] == "device") return parts[0];
        }
        return null;
    }

    /// <summary>A TCP connect bounded by <see cref="ConnectTimeoutMs"/> (a black-holed address must not hang the
    /// session) and by the agent's own token; NoDelay, as PhoneMic's connects are.</summary>
    private static async Task<TcpClient> ConnectTcpAsync(string host, int port, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ConnectTimeoutMs);
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(host, port, deadline.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            tcp.Dispose();
            if (ct.IsCancellationRequested) throw; // the agent is ending: let that flow through, it is not a fault
            throw new IOException($"could not reach the phone at {host}:{port}");
        }
        return tcp;
    }

    // ------------------------------------------------------------ the Linux sink (plan §4)

    /// <summary>
    /// What ffmpeg is told — mirrors the spike's bridge.py writer (T1): concatenated JPEGs in on stdin (ffmpeg's
    /// mjpeg demuxer consumes them once PhoneCam's framing has stripped the 4-byte prefixes), raw frames out to
    /// the v4l2loopback device in <see cref="PixFmt"/>.
    /// </summary>
    internal static string[] SinkArguments(string devicePath) =>
        ["-hide_banner", "-loglevel", "error", "-f", "mjpeg", "-i", "pipe:0", "-f", "v4l2", "-pix_fmt", PixFmt, devicePath];

    /// <summary>
    /// Starts the sink: ffmpeg decoding the MJPEG pipe into the video device, and the writer loop feeding it
    /// from PhoneCam's bounded queue. The queue is the only buffer — T2a's drop-to-latest bounds it (finding 20)
    /// and a slow ffmpeg simply blocks the writer's pipe write; no second buffer is added here.
    /// </summary>
    private void StartSink(string ffmpeg, string devicePath)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = AppPaths.NeutralCwd, // as every process this agent spawns (PhoneMic.StartServer)
        };
        foreach (var a in SinkArguments(devicePath)) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        _ffmpeg = p;

        // ffmpeg's diagnostics go to the log; the last few lines are kept for the fault message when the sink dies
        var errors = new Queue<string>();
        var gate = new object();
        _ = Task.Run(async () =>
        {
            try
            {
                while (await p.StandardError.ReadLineAsync() is { } line)
                {
                    if (line.Length == 0) continue;
                    lock (gate) { errors.Enqueue(line.Length > 2048 ? line[..2048] : line); while (errors.Count > 3) errors.Dequeue(); }
                }
            }
            catch { }
        });
        // the v4l2 muxer writes frames to the device, not to stdout; anything there is a diagnostic — drained so
        // a full pipe can never stall ffmpeg (FfmpegRun drains both pipes for the same reason)
        _ = Task.Run(async () =>
        {
            try { var buf = new byte[4096]; while (await p.StandardOutput.BaseStream.ReadAsync(buf) > 0) { } }
            catch { }
        });

        var kill = new CancellationTokenSource();
        _writerKill = kill;
        _ = Task.Run(() => WriteFramesAsync(p, kill.Token, errors, gate));
        _log.LogInformation("phone cam: the sink started — ffmpeg decoding into {Device} ({PixFmt})", devicePath, PixFmt);
    }

    /// <summary>
    /// The sink's writer loop: pulls the newest frames from PhoneCam's bounded queue and writes them to ffmpeg's
    /// stdin. A write that blocks on a full pipe is the backpressure: ffmpeg falls behind, the queue drops the
    /// oldest frames, latency never piles up. A dead ffmpeg ends the session (below) so PhoneCam's error state
    /// and backoff restart the sink — a silent stop would leave the camera "live" while writing nothing.
    /// </summary>
    private async Task WriteFramesAsync(Process p, CancellationToken sinkCt, Queue<string> errors, object gate)
    {
        try
        {
            // BaseStream: the pipe itself — whatever wrapper Process.StandardInput is, the write goes straight
            // to ffmpeg's stdin, and the (buffer, offset, count, token) write is the unambiguous overload
            var stdin = p.StandardInput.BaseStream;
            while (!sinkCt.IsCancellationRequested)
            {
                if (p.HasExited) { SinkFault(p, "ffmpeg exited", errors, gate); return; }
                if (TryDequeueFrame(out var frame))
                {
                    if (frame is not null) await stdin.WriteAsync(frame, 0, frame.Length, sinkCt);
                }
                else await Task.Delay(WriterPollMs, sinkCt);
            }
        }
        catch (OperationCanceledException) { } // told to stop by the stop sequence, or the agent is ending
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            SinkFault(p, $"the write to ffmpeg failed ({ex.Message})", errors, gate);
        }
    }

    /// <summary>
    /// Logs why the sink died and ends the session it belongs to — but only while it is still that session: a
    /// writer from a previous session, still winding down, must not touch the new one's connection. Ending the
    /// session is how the fault reaches PhoneCam's state machine (its error state and backoff then restart the
    /// sink); the ffmpeg's own last words go to the log.
    /// </summary>
    private void SinkFault(Process p, string reason, Queue<string> errors, object gate)
    {
        string said;
        lock (gate) said = errors.Count == 0 ? "" : " — ffmpeg said: " + string.Join(" | ", errors);
        _log.LogWarning("phone cam: the sink stopped writing: {Reason}{Said}; ending the session so it restarts", reason, said);
        if (!ReferenceEquals(Volatile.Read(ref _ffmpeg), p)) return; // torn down already, or a newer session runs
        var tcp = Interlocked.Exchange(ref _tcp, null);
        try { tcp?.Dispose(); } catch { } // the phone's stream ends with the socket; PhoneCam reads that as the session's end
    }

    // ------------------------------------------------------------ the stop sequence's platform steps (plan §4, finding 10)

    /// <summary>
    /// Stop step 1: the socket to the phone. The base closes PhoneCam's stream reference; the TcpClient
    /// underneath it is closed here too — a stream from <see cref="TcpClient.GetStream"/> does not own its
    /// socket, and the socket is what actually has to go for the phone (and any adb tunnel) to see the hang-up.
    /// </summary>
    protected override Task CloseCameraSocketAsync(CancellationToken ct)
    {
        var tcp = Interlocked.Exchange(ref _tcp, null);
        try { tcp?.Dispose(); } catch { }
        return base.CloseCameraSocketAsync(ct);
    }

    /// <summary>
    /// Stop step 2: tell the writer loop to stop. It checks the signal between frames; a write already blocked on
    /// a full stdin pipe is unblocked by step 4 closing it.
    /// </summary>
    protected override void SignalCameraWriterKill() => Interlocked.Exchange(ref _writerKill, null)?.Cancel();

    /// <summary>
    /// Stop step 3: <c>adb forward --remove tcp:&lt;port&gt;</c> for the USB tunnel — PhoneMic.cs:405's pattern
    /// exactly (<see cref="CancellationToken.None"/>, anyExit, swallowed): the forward must not survive the
    /// camera even if adb is unreachable at that moment. Nothing in "lan" mode, and nothing after the first
    /// teardown of a session (the fields are taken once).
    /// </summary>
    protected override async Task RemoveCameraForwardAsync(CancellationToken ct)
    {
        var port = Interlocked.Exchange(ref _forwardPort, 0);
        var adb = Interlocked.Exchange(ref _adbPath, null);
        var serial = Interlocked.Exchange(ref _adbSerial, null);
        if (adb is null || port == 0) return;
        try { await AdbReverse.Adb(adb, $"-s {serial} forward --remove tcp:{port}", CancellationToken.None, anyExit: true); }
        catch { }
    }

    /// <summary>
    /// Stop step 4: close the writer. ffmpeg's stdin gets EOF — it flushes the last frame and exits, which also
    /// releases the device fd: the loopback device is held open by ffmpeg, not by the agent, so with no writer
    /// v4l2loopback stops delivering and the device is free. The bounded synchronous wait is deliberate — this
    /// hook is void, and the stop checklist (finding 10) needs "no ffmpeg left" to be true when the sequence
    /// ends, not eventually; a ffmpeg that ignores EOF is killed.
    /// </summary>
    protected override void CloseCameraWriter()
    {
        var p = Interlocked.Exchange(ref _ffmpeg, null);
        if (p is null) return;
        try { p.StandardInput.Close(); } catch { } // EOF: ffmpeg flushes and exits
        if (!p.WaitForExit(1500))
            try { p.Kill(entireProcessTree: true); } catch { }
        try { p.Dispose(); } catch { }
    }
}
