package net.oxog.phonebox.deskpanel

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.ImageFormat
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.media.ImageReader
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Size
import java.io.BufferedOutputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit

/** What the Phone bridge screen shows about the camera switch (the clipboard's [ClipboardState] is the pattern).
 *  [RECONNECTING] is the grace-window state: the last computer went away, and the service is waiting to see it
 *  back before it stops (plan §3, T6). */
enum class CameraState { OFF, WAITING, LIVE, RECONNECTING, ERROR }

/**
 * Streams the phone's back camera to the computer as MJPEG while the owner has the camera switch on (Phone bridge
 * screen): back camera only, one fixed landscape size chosen once (1280x720 when the camera has it), and each frame
 * on the wire as a 4-byte big-endian length followed by the JPEG bytes — the one transport every PC sink speaks.
 *
 * Two listeners serve the frames:
 *  - a loopback-only TCP listener on port 38998 (the USB path — the computer's agent forwards a free local port to
 *    tcp:38998 on the phone; bound to 127.0.0.1, so nothing on the network can reach it), created whenever
 *    streaming is on;
 *  - a TCP listener on port 38999 that binds ONLY while the owner has also turned on LAN sharing in-app for this
 *    session (a separate switch, off by default), so no unauthenticated camera server listens on the network unless
 *    they say so (plan §3, finding 2).
 *
 * A foreground service with the camera type: Android stops ordinary background work, and since Android 14 refuses
 * background camera access without it. The notification is planned and stays visible while the camera streams.
 * Android's system camera privacy indicator (the green dot, API 31+) appears by itself and cannot be suppressed —
 * that is a privacy plus, and nobody may try to work around it (plan §3, finding 12). If another app already holds
 * the camera, opening it fails and the screen shows a clear error instead of hanging.
 *
 * Stopping (plan §3, finding 10): the in-app switch going off stops the service and releases the camera within 5 s —
 * no camera left locked. When the computer's socket goes away instead (a clean disconnect, or an unplug that kills
 * it), the service does NOT stop right away: a 60 s reconnect grace window keeps the foreground service and the
 * camera alive, and the screen shows "Waiting for the computer back…" — an unplug/replug inside the window resumes
 * without the owner reopening this screen (plan §3, T6/A3.2; REVIEW-CODE finding 3). Only when the window expires
 * with no computer back does the stop sequence run. The watchdog below also covers a half-open socket (a cable
 * pulled without a goodbye), where the write only fails once the TCP stack gives up: after 5 s without a frame
 * getting through, the sockets are closed on purpose.
 *
 * Screen off: the camera keeps streaming under this foreground service — Android permits camera use under a
 * camera-type FGS. OEM caveat: some manufacturers kill camera services when the screen turns off (battery
 * management); T6 documents the per-device result rather than assuming it survives, and the PC side covers a dead
 * stream with its own stall watchdog (plan §3, finding 9).
 */
class CameraStreamerService : Service() {
    private val main = Handler(Looper.getMainLooper())

    /** All camera work happens on this one thread — opening, the session callbacks and the JPEG listener — so none of
     *  them race, and the release in [shutdown] runs in order with anything still going on there. */
    private val cameraThread = HandlerThread("phone-cam").apply { start() }
    private val cameraHandler = Handler(cameraThread.looper)

    /** The newest frame only: a computer that cannot keep up gets the latest picture, never a backlog (the PC side
     *  drops to latest too, so the two ends agree on what "slow" means). */
    private val frames = ArrayBlockingQueue<ByteArray>(1)
    private val clients = ArrayList<Client>()
    private var usbServer: ServerSocket? = null
    private var lanServer: ServerSocket? = null
    private var sender: Thread? = null
    private var camera: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var reader: ImageReader? = null

    /** Bumped on every stop: a callback that belongs to an older stream does nothing (ClipboardService's pattern). */
    @Volatile private var generation = 0
    /** The service is on its way down: every stop path funnels through [shutdown], which runs once. */
    @Volatile private var shuttingDown = false
    @Volatile private var streaming = false
    /** A computer has connected at least once: when the last one is gone afterwards, the reconnect grace window
     *  starts ([clientsEmptySinceMs]); only when it expires with nobody back does the stream end (plan §3, T6). */
    @Volatile private var everConnected = false
    /** When the client list went empty (0 = nobody has noticed an empty list yet): the grace-window start stamp the
     *  watchdog counts [GRACE_WINDOW_MS] from. An unplug/replug inside the window reconnects here, so the camera
     *  does not have to be re-opened for it (plan §3, REVIEW-CODE finding 3). */
    @Volatile private var clientsEmptySinceMs = 0L
    /** The last moment a frame got through to somebody; the watchdog reads it to spot a half-open socket. */
    @Volatile private var lastFrameMs = 0L

    /** One connected computer. [lan] says which listener brought it, so the LAN switch can drop just those. */
    private class Client(val socket: Socket, val out: DataOutputStream, val lan: Boolean)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Android wants startForeground soon after startForegroundService, even when we are about to stop again
        try { goForeground() } catch (e: Exception) {
            shutdown(CameraState.ERROR, e.javaClass.simpleName)
            return START_NOT_STICKY
        }
        if (!BridgePrefs.cameraEnabled(this)) {
            shutdown(CameraState.OFF, null)
            return START_NOT_STICKY
        }
        if (shuttingDown) return START_NOT_STICKY // the service is already on its way down; do not invite a restart
        if (!streaming) {
            streaming = true
            BridgePrefs.cameraError = null
            lastFrameMs = SystemClock.uptimeMillis()
            openUsbListener()
            openLanListener() // only when the LAN switch is on; a bind failure here does not stop the USB path
            startSender()
            main.post(watchdog)
            cameraHandler.post { openBackCamera() }
        } else {
            // the LAN switch flipped while streaming: bind or unbind the TCP listener now
            syncLanListener()
        }
        return START_STICKY
    }

    /** The USB path: a loopback-only TCP listener the agent's adb forward (tcp:free → tcp:38998) connects to.
     *  Created whenever streaming is on; bound to 127.0.0.1 so no network peer can reach it. */
    private fun openUsbListener() {
        if (usbServer != null) return
        try {
            val server = ServerSocket()
            server.reuseAddress = true
            server.bind(InetSocketAddress("127.0.0.1", USB_PORT))
            usbServer = server
            Thread({
                while (streaming) {
                    val socket = try { server.accept() } catch (_: Exception) { break } // the server closed: stopping
                    addClient(socket, lan = false)
                }
            }, "phone-cam-usb").apply { isDaemon = true }.start()
        } catch (e: Exception) {
            shutdown(CameraState.ERROR, e.javaClass.simpleName)
        }
    }

    /**
     * The LAN path: TCP 0.0.0.0:38999, bound only while the owner has LAN sharing on for this session. A bind
     * failure (the port taken, say) is noted for the screen but does not stop the USB path — the camera itself is
     * what the owner came to share.
     */
    private fun openLanListener() {
        if (lanServer != null || !BridgePrefs.cameraLanEnabled(this)) return
        try {
            val server = ServerSocket()
            server.reuseAddress = true
            server.bind(InetSocketAddress(LAN_PORT))
            lanServer = server
            Thread({
                while (streaming) {
                    val socket = try { server.accept() } catch (_: Exception) { break }
                    addClient(socket, lan = true)
                }
            }, "phone-cam-lan").apply { isDaemon = true }.start()
        } catch (e: Exception) {
            BridgePrefs.cameraError = "LAN: ${e.javaClass.simpleName}"
        }
    }

    /** The LAN switch is a session switch: on binds the TCP listener while streaming, off closes it and drops the
     *  computers it brought. If that was the last computer connected, the watchdog notices the empty list and starts
     *  the reconnect grace window like any other disconnect — the camera does not keep running for nobody past it. */
    private fun syncLanListener() {
        if (BridgePrefs.cameraLanEnabled(this) && lanServer == null) openLanListener()
        if (!BridgePrefs.cameraLanEnabled(this) && lanServer != null) {
            val server = lanServer
            lanServer = null
            closeQuietly(server)
            dropLanClients()
        }
    }

    private fun dropLanClients() {
        val gone = synchronized(clients) {
            val list = clients.filter { it.lan }
            clients.removeAll(list)
            list
        }
        gone.forEach { closeQuietly(it.socket) }
    }

    /** Runs on an accept thread: the computer is welcome; its frames follow from the sender thread. */
    private fun addClient(socket: Socket, lan: Boolean) {
        try {
            socket.tcpNoDelay = true // small frames: no batching delay
            val client = Client(socket, DataOutputStream(BufferedOutputStream(socket.outputStream)), lan)
            synchronized(clients) { clients.add(client) }
            everConnected = true
            lastFrameMs = SystemClock.uptimeMillis()
            main.post { if (streaming && !shuttingDown) BridgePrefs.cameraState = CameraState.LIVE }
        } catch (_: Exception) {
            closeQuietly(socket)
        }
    }

    /** Writes frames to every connected computer. The camera thread only drops the newest frame into [frames], so a
     *  computer that cannot keep up never stalls the camera. */
    private fun startSender() {
        if (sender != null) return
        val t = Thread({
            while (streaming) {
                val frame = try { frames.poll(250, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) { null }
                if (frame != null) writeFrame(frame)
            }
        }, "phone-cam-send")
        t.isDaemon = true
        t.start()
        sender = t
    }

    private fun writeFrame(frame: ByteArray) {
        val snapshot = synchronized(clients) { ArrayList(clients) }
        val dead = ArrayList<Client>()
        var delivered = false
        for (c in snapshot) {
            try {
                c.out.writeInt(frame.size) // the wire format: 4-byte big-endian length, then the JPEG bytes
                c.out.write(frame)
                c.out.flush()
                delivered = true
            } catch (_: Exception) {
                dead.add(c) // the computer is gone (cable pulled, forward removed): drop it
            }
        }
        if (dead.isNotEmpty()) {
            synchronized(clients) { clients.removeAll(dead) }
            dead.forEach { closeQuietly(it.socket) }
        }
        if (delivered) lastFrameMs = SystemClock.uptimeMillis()
    }

    /** Once a second while streaming: notices the computer's socket closing, a half-open one (the write would only
     *  fail when the TCP stack gives up, minutes later), and runs the reconnect grace window after the last computer
     *  is gone (plan §3, T6). */
    private val watchdog = object : Runnable {
        override fun run() {
            if (!streaming || shuttingDown) return
            val empty = synchronized(clients) { clients.isEmpty() }
            if (everConnected && empty) {
                if (clientsEmptySinceMs == 0L) {
                    // The last computer is gone. Instead of stopping right away, start the grace window (plan §3,
                    // T6/A3.2): an unplug/replug must reconnect without the owner reopening this screen, so the
                    // foreground service and the camera stay alive for GRACE_WINDOW_MS. The in-app line becomes
                    // "Waiting for the computer back…" (CameraState.RECONNECTING) while the window runs; the
                    // notification and the system green dot stay visible the whole time — the camera is only ever
                    // open while the owner's switch is on, and the window is bounded.
                    clientsEmptySinceMs = SystemClock.uptimeMillis()
                    BridgePrefs.cameraError = null
                    BridgePrefs.cameraState = CameraState.RECONNECTING
                } else if (SystemClock.uptimeMillis() - clientsEmptySinceMs >= GRACE_WINDOW_MS) {
                    // The window expired with no computer back: stop the service and release the camera (plan §3's
                    // stop sequence — the disconnect path, deferred by the grace window and nothing more).
                    shutdown(CameraState.ERROR, getString(R.string.phonecam_error_gone))
                    return
                }
            } else if (!empty) {
                // A computer is here (or came back inside the window — addClient already flipped the state to
                // LIVE); the window is over, only its start stamp needs resetting.
                clientsEmptySinceMs = 0L
            }
            if (!empty && SystemClock.uptimeMillis() - lastFrameMs > 5_000) {
                // nothing got through for 5 s: close the sockets on purpose — the sender's blocked write then throws,
                // the clients drop, and the empty check above starts (or continues) the grace window on the next tick
                forceCloseClients()
            }
            main.postDelayed(this, 1_000)
        }
    }

    /** Back camera only (the plan's cut-line, finding 16): the first camera that faces back. The output is fixed
     *  landscape — one size chosen once, nothing rotates frames mid-stream; the owner holds the phone. */
    private fun openBackCamera() {
        val mine = generation
        val manager = getSystemService(Context.CAMERA_SERVICE) as? CameraManager
        if (manager == null) {
            // no camera service at all: the screen says so instead of waiting for ever
            fail(CameraState.ERROR, getString(R.string.phonecam_error_nocamera))
            return
        }
        val id = try {
            manager.cameraIdList.firstOrNull {
                manager.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK
            }
        } catch (e: Exception) {
            null // characteristics unreadable: treated as "no back camera", with the same visible error
        }
        if (id == null) {
            fail(CameraState.ERROR, getString(R.string.phonecam_error_nocamera))
            return
        }
        try {
            val characteristics = manager.getCameraCharacteristics(id) // the id came from cameraIdList: valid by construction
            manager.openCamera(id, object : CameraDevice.StateCallback() {
                override fun onOpened(camera: CameraDevice) {
                    if (mine != generation || !streaming) { closeQuietly(camera); return }
                    openJpegSession(camera, mine, characteristics)
                }

                override fun onDisconnected(camera: CameraDevice) {
                    if (mine == generation) fail(CameraState.ERROR, getString(R.string.phonecam_error_setup))
                }

                override fun onError(camera: CameraDevice, error: Int) {
                    if (mine == generation) fail(CameraState.ERROR, cameraErrorMessage(error))
                }
            }, cameraHandler)
        } catch (e: SecurityException) {
            fail(CameraState.ERROR, getString(R.string.phonecam_error_permission))
        } catch (e: Exception) {
            fail(CameraState.ERROR, e.javaClass.simpleName)
        }
    }

    /** The plan asks for a clear visible error when another app holds the camera, not a hang (finding 12). */
    private fun cameraErrorMessage(error: Int): String = when (error) {
        CameraDevice.StateCallback.ERROR_CAMERA_IN_USE -> getString(R.string.phonecam_error_in_use)
        CameraDevice.StateCallback.ERROR_MAX_CAMERAS_IN_USE -> getString(R.string.phonecam_error_max_in_use)
        else -> "camera error $error"
    }

    /** The one fixed capture size for the whole session: 1280x720 when the camera has it, otherwise the smallest
     *  landscape size that covers it. Chosen once, never negotiated mid-stream (the plan's cut-line). */
    private fun pickJpegSize(characteristics: CameraCharacteristics): Size {
        val wanted = Size(1280, 720)
        val sizes = characteristics
            .get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
            ?.getOutputSizes(ImageFormat.JPEG)
        if (sizes == null || sizes.isEmpty()) return wanted // the ImageReader fails loudly if truly unsupported
        val exact = sizes.firstOrNull { it == wanted }
        if (exact != null) return exact
        val bigEnough = sizes.filter { it.width >= wanted.width && it.height >= wanted.height }
        return bigEnough.minByOrNull { it.width * it.height } ?: sizes.minByOrNull { it.width * it.height }!!
    }

    /** A JPEG capture session over an ImageReader: a repeating preview request makes the camera encode a JPEG per
     *  frame (the camera's own JPEG output — hardware, low CPU, as the plan asks). */
    /** The sizes the JPEG session tries, in order: the pick from the HAL's own list first, then the common
     *  ones. A HAL that refuses one of them (the S10 threw IllegalArgumentException on the session) used to
     *  stop the whole stream; now the next size gets its turn, and logcat carries the exact failure. */
    private fun jpegSizeCandidates(characteristics: CameraCharacteristics): List<Size> {
        val preferred = pickJpegSize(characteristics)
        val list = ArrayList<Size>()
        list.add(preferred)
        for (s in listOf(Size(1280, 720), Size(1920, 1080), Size(640, 480))) if (s != preferred) list.add(s)
        return list
    }

    private fun openJpegSession(camera: CameraDevice, mine: Int, characteristics: CameraCharacteristics) {
        val candidates = jpegSizeCandidates(characteristics)
        for ((index, size) in candidates.withIndex()) {
            val imageReader = try {
                ImageReader.newInstance(size.width, size.height, ImageFormat.JPEG, 2)
            } catch (e: Exception) {
                android.util.Log.w("PhoneCam", "ImageReader ${size.width}x${size.height}: ${e.javaClass.simpleName}: ${e.message}")
                continue
            }
            imageReader.setOnImageAvailableListener({ r ->
                if (mine != generation || !streaming) return@setOnImageAvailableListener
                try {
                    val image = r.acquireLatestImage() ?: return@setOnImageAvailableListener
                    try {
                        val buffer = image.planes[0].buffer
                        buffer.position(0)
                        buffer.limit(buffer.capacity())
                        val jpeg = ByteArray(buffer.remaining())
                        buffer.get(jpeg)
                        // drop to latest: a full queue means the computer is slow; the newest frame replaces the old one
                        while (!frames.offer(jpeg)) frames.poll()
                    } finally {
                        image.close()
                    }
                } catch (_: Exception) {} // the reader closed under us while stopping: nothing to do
            }, cameraHandler)
            try {
                reader = imageReader
                this.camera = camera
                camera.createCaptureSession(listOf(imageReader.surface), object : CameraCaptureSession.StateCallback() {
                    override fun onConfigured(s: CameraCaptureSession) {
                        if (mine != generation || !streaming) { closeQuietly(s); return }
                        session = s
                        try {
                            s.setRepeatingRequest(camera.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW).build(), null, null)
                            // only "waiting" when nobody is connected: a computer that connected while the camera was
                            // still opening has already put the state at LIVE, and that is the truth
                            main.post { if (mine == generation && streaming && !shuttingDown && synchronized(clients) { clients.isEmpty() }) BridgePrefs.cameraState = CameraState.WAITING }
                        } catch (e: Exception) {
                            android.util.Log.w("PhoneCam", "repeating request: ${e.javaClass.simpleName}: ${e.message}")
                            fail(CameraState.ERROR, e.javaClass.simpleName)
                        }
                    }

                    override fun onConfigureFailed(s: CameraCaptureSession) {
                        android.util.Log.w("PhoneCam", "configure failed for ${size.width}x${size.height}")
                        fail(CameraState.ERROR, getString(R.string.phonecam_error_setup))
                    }

                    override fun onClosed(s: CameraCaptureSession) {}
                }, cameraHandler)
                return // the HAL accepted this size: stop trying
            } catch (e: Exception) {
                android.util.Log.w("PhoneCam", "createCaptureSession ${size.width}x${size.height}: ${e.javaClass.simpleName}: ${e.message}")
                closeQuietly(reader)
                reader = null
                if (index == candidates.size - 1) fail(CameraState.ERROR, e.javaClass.simpleName)
            }
        }
    }

    /** Releases the camera. The close calls are quick and non-blocking, so the plan's 5 s bound is met with room to
     *  spare; each is wrapped because a session may already be gone when an error path gets here. */
    private fun releaseCamera() {
        runCatching { session?.close() }
        runCatching { camera?.close() }
        runCatching { reader?.close() }
        session = null
        camera = null
        reader = null
    }

    /** Something went wrong: the screen says so (with the detail) instead of waiting for ever (plan §3, finding 12). */
    private fun fail(state: CameraState, detail: String?) {
        main.post { if (!shuttingDown) shutdown(state, detail) }
    }

    private fun forceCloseClients() {
        val all = synchronized(clients) {
            val list = ArrayList(clients)
            clients.clear()
            list
        }
        all.forEach { closeQuietly(it.socket) }
    }

    private fun closeQuietly(closeable: AutoCloseable?) {
        try { closeable?.close() } catch (_: Exception) {}
    }

    /**
     * The one stop path (plan §3's stop sequence): listeners closed, computers dropped, camera released, service
     * stopped — all within well under the 5 s the plan asks for. Runs once; every caller funnels through here, and
     * [onDestroy] uses it too, so Android stopping the service cannot leave the camera locked.
     */
    private fun shutdown(state: CameraState, detail: String?) {
        if (shuttingDown) return
        shuttingDown = true
        streaming = false
        generation++
        main.removeCallbacks(watchdog)
        closeQuietly(usbServer); usbServer = null
        closeQuietly(lanServer); lanServer = null
        forceCloseClients()
        frames.clear()
        // the camera work happens on its own thread, in order with anything still running there; quitSafely on the
        // thread lets the posted release run first (Handler itself has no quit — the thread does)
        cameraHandler.post { releaseCamera() }
        cameraThread.quitSafely()
        BridgePrefs.cameraState = state
        BridgePrefs.cameraError = detail
        stopSelf()
    }

    override fun onDestroy() {
        shutdown(CameraState.OFF, null)
        super.onDestroy()
    }

    private fun goForeground() {
        val notification = notification()
        if (Build.VERSION.SDK_INT >= 29) startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA)
        else startForeground(NOTIFICATION_ID, notification)
    }

    /** The foreground service's notification: planned and visible while the camera streams (the Android 14 rule for
     *  background camera access), opening the Phone bridge screen where the switch lives. */
    private fun notification(): Notification {
        val immutable = if (Build.VERSION.SDK_INT >= 23) PendingIntent.FLAG_IMMUTABLE else 0
        val open = PendingIntent.getActivity(this, 0, Intent(this, BridgeActivity::class.java), immutable or PendingIntent.FLAG_UPDATE_CURRENT)
        val builder = if (Build.VERSION.SDK_INT >= 26) {
            val manager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            manager.createNotificationChannel(NotificationChannel(CHANNEL, getString(R.string.phonecam_notification_channel), NotificationManager.IMPORTANCE_LOW))
            Notification.Builder(this, CHANNEL)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this).setPriority(Notification.PRIORITY_MIN)
        }
        return builder.setSmallIcon(R.drawable.ic_tile)
            .setContentTitle(getString(R.string.phonecam_notification_title))
            .setContentIntent(open)
            .setOngoing(true)
            .build()
    }

    companion object {
        /** The USB path's port: the phone listens on 127.0.0.1 only, and the agent's adb forward (tcp:free →
         *  tcp:38998) reaches it through the device. Loopback-only: no network peer can connect (plan §1, finding 2). */
        const val USB_PORT = 38998

        /** The LAN listener's port, bound only while LAN sharing is on (plan §1, finding 13 — never the USB forward's port). */
        const val LAN_PORT = 38999

        private const val CHANNEL = "camera"
        private const val NOTIFICATION_ID = 8

        /** The reconnect grace window (plan §3, T6/A3.2 — REVIEW-CODE finding 3): after the last computer
         *  disconnects, the foreground service and the camera stay alive this long so an unplug/replug reconnects
         *  without the owner reopening the phone screen; only when the window expires with no client back does the
         *  stop sequence run (service stopped, camera released). */
        private const val GRACE_WINDOW_MS = 60_000L

        /** Starts or stops the service to match the phone's switch. Safe to call often; the panel calls it on every
         *  resume, and a stream that is already running is kept (cutting it would cost the camera a close and a re-open). */
        fun sync(context: Context) {
            val app = context.applicationContext
            val intent = Intent(app, CameraStreamerService::class.java)
            if (!BridgePrefs.cameraEnabled(app)) {
                app.stopService(intent) // nothing happens when it is not running
                BridgePrefs.cameraState = CameraState.OFF
                BridgePrefs.cameraError = null // a stale error must not sit beside the "Off" line
                return
            }
            try {
                if (Build.VERSION.SDK_INT >= 26) app.startForegroundService(intent) else app.startService(intent)
            } catch (e: Exception) { // Android 12+ refuses a foreground start from the background
                BridgePrefs.cameraError = e.javaClass.simpleName
                BridgePrefs.cameraState = CameraState.ERROR
            }
        }
    }
}