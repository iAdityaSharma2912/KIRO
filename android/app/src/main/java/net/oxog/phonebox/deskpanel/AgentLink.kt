package net.oxog.phonebox.deskpanel

import android.content.Context
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.webkit.WebViewCompat
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.Executors
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocketFactory
import javax.net.ssl.X509TrustManager

/**
 * Connection to the PhoneBox agent on the PC.
 *
 * 1. USB: https://127.0.0.1:8765, tunnelled by "adb reverse" while the cable is plugged in. Every app on the phone can
 *    reach that address, so the TLS certificate is pinned (the agent writes the pin over adb) and each request carries
 *    this app's own key ([UsbKey]), which the agent reads over adb.
 * 2. Wi-Fi / Tailscale: https://<pc-address>:<port>. The address list, a token and the SHA-256 fingerprint of the
 *    agent's self-signed certificate are fetched over USB ("pairing") and stored. Only that exact certificate is
 *    trusted (pinning), and every request carries the token.
 *
 * The phone remembers every computer it was paired with; one is active over Wi-Fi (the one last plugged in, or the one
 * picked in the panel's page overview). A USB cable always wins: the plugged-in computer is used and becomes active.
 */
class AgentLink(private val context: Context) {

    /** [transportUnknown]: the request may or may not have reached the computer (a POST whose write or answer was cut). */
    class Reply(val code: Int, val contentType: String?, val body: InputStream, val headers: Map<String, String> = emptyMap(),
                val transportUnknown: Boolean = false)

    enum class Route { USB, WIFI, NONE }

    @Volatile var route: Route = Route.NONE
        private set

    private val prefs = context.getSharedPreferences(PAIRING_PREFS, Context.MODE_PRIVATE)

    /**
     * A computer this phone is paired with; the certificate fingerprint is its id. [macs] are the MAC addresses of its
     * LAN adapters ("AA:BB:CC:DD:EE:FF"), kept so the phone can wake it while its agent is not running; a computer
     * stored by an older version has none.
     */
    internal class Pc(val id: String, val name: String, val hosts: List<String>, val port: Int, val token: String, val macs: List<String> = emptyList()) {
        fun json(): JSONObject = JSONObject().put("id", id).put("name", name).put("hosts", JSONArray(hosts)).put("port", port).put("token", token)
            .put("macs", JSONArray(macs))
        companion object {
            fun from(j: JSONObject) = Pc(j.getString("id"), j.optString("name"),
                j.getJSONArray("hosts").let { a -> (0 until a.length()).map { a.getString(it) } }, j.getInt("port"), j.getString("token"),
                j.optJSONArray("macs")?.let { a -> (0 until a.length()).map { a.getString(it) } } ?: emptyList())
        }
    }

    @Volatile private var pcs: List<Pc> = loadPcs()
    @Volatile private var activeId: String? = prefs.getString("active", null)

    private fun loadPcs(): List<Pc> {
        // 0.6.x stored a single pairing in plain keys; move it into the list
        if (!prefs.contains("pcs") && prefs.getBoolean("enabled", false)) {
            val fp = prefs.getString("fingerprint", null)
            val token = prefs.getString("token", null)
            if (fp != null && token != null) {
                val pc = Pc(fp, prefs.getString("pc", "") ?: "", prefs.getString("hosts", "")!!.split(',').filter { it.isNotBlank() }, prefs.getInt("port", 8766), token)
                prefs.edit().clear().putString("pcs", JSONArray().put(pc.json()).toString()).putString("active", fp).apply()
            }
        }
        return try {
            val a = JSONArray(prefs.getString("pcs", "[]"))
            (0 until a.length()).mapNotNull { runCatching { Pc.from(a.getJSONObject(it)) }.getOrNull() }
        } catch (_: Exception) { emptyList() }
    }

    /**
     * Guards every read-modify-save of the computer list (USB re-pairing, a QR pairing, select, forget): each one
     * reads [pcs], filters it and saves it, and two at once would drop the other's change. Shared by every instance
     * ([PAIRING_LOCK]): the panel, the clipboard service and the notification listener each have an AgentLink, and a
     * search result written by one must not bring back a computer another one has just forgotten.
     */
    private val pcsLock = PAIRING_LOCK

    private fun savePcs(list: List<Pc>, active: String?) {
        // a computer that leaves the list (forgotten, Wi-Fi turned off on it, replaced by another certificate with the
        // same name) takes its typed and found addresses with it; a refresh of the same id keeps them
        val gone = pcs.map { it.id }.toSet() - list.map { it.id }.toSet()
        pcs = list
        activeId = active
        val edit = prefs.edit().putString("pcs", JSONArray().apply { list.forEach { put(it.json()) } }.toString()).putString("active", active)
        gone.forEach { edit.remove(manualKey(it)).remove(foundKey(it)) }
        edit.apply()
    }

    internal fun activePc(): Pc? = pcs.firstOrNull { it.id == activeId } ?: pcs.firstOrNull()
    internal fun getPinnedFactory(pin: String): SSLSocketFactory = pinnedFactory(pin)

    /** The paired computers for the panel: [{"id", "name", "active"}]. */
    fun pcsJson(): String {
        val active = activePc()?.id
        return JSONArray().apply { pcs.forEach { put(JSONObject().put("id", it.id).put("name", it.name).put("active", it.id == active)) } }.toString()
    }

    /** Makes another paired computer the one used over Wi-Fi. */
    fun select(id: String): Boolean = synchronized(pcsLock) {
        if (pcs.none { it.id == id }) return false
        savePcs(pcs, id)
        factory = null
        preferredHost = 0
        trackpadSocket.close()
        return true
    }

    fun forget(id: String) = synchronized(pcsLock) {
        val rest = pcs.filter { it.id != id }
        savePcs(rest, if (activeId == id) rest.firstOrNull()?.id else activeId)
        // also when this instance's list no longer had it (another instance forgot it first)
        prefs.edit().remove(manualKey(id)).remove(foundKey(id)).apply()
        trackpadSocket.close()
    }

    // ---------------------------------------------------------------- addresses beyond the pairing
    // The pairing stores the computer's addresses at that moment; on another Wi-Fi network the computer has another one.
    // Two more sources, kept apart from the pairing so a USB refresh never overwrites them: addresses typed on the phone
    // (Connection settings) and the last address found by searching the phone's own network. Read from the shared
    // preferences on every use, so every AgentLink instance (panel, clipboard service, notifications) sees a change.

    private fun manualKey(id: String) = "manual_hosts_$id"
    private fun foundKey(id: String) = "found_host_$id"

    private fun manualHosts(id: String): List<String> =
        prefs.getString(manualKey(id), "").orEmpty().split(',').map { it.trim() }.filter { it.isNotEmpty() }

    /** Every address to try for [pc]: typed ones first, then the one found on this network, then the paired ones. */
    internal fun addresses(pc: Pc): List<String> = (manualHosts(pc.id) + verifiedAddresses(pc)).distinct()

    /**
     * The addresses where [pc] showed its certificate: the one the search found (only an address with the pinned
     * certificate is stored), then the paired ones. Never the typed ones, which nothing has checked; Wake-on-LAN
     * uses only these.
     */
    private fun verifiedAddresses(pc: Pc): List<String> =
        (listOfNotNull(prefs.getString(foundKey(pc.id), null)) + pc.hosts).distinct()

    /**
     * The switch for the automatic search (Connection settings), off by default: probing every address of a network
     * can trip alarms on office and school networks. "Search this Wi-Fi" and the typed addresses work without it.
     * One switch for the app, read on every use so every AgentLink instance sees a change.
     */
    var autoSearch: Boolean
        get() = prefs.getBoolean(AUTO_SEARCH, false)
        set(on) { prefs.edit().putBoolean(AUTO_SEARCH, on).apply() }

    /**
     * True only for the panel's AgentLink while the panel is on screen (MainActivity sets it). The clipboard service,
     * the notification listener and a closed panel never start an automatic search.
     */
    @Volatile var searchesAutomatically = false

    /**
     * What the connection settings dialog shows; null when the phone is not paired. [id] ties the dialog's Save and
     * Search to the computer it shows, even if another one becomes active while it is open.
     */
    class ConnectionInfo(val id: String, val name: String, val paired: List<String>, val manual: List<String>, val found: String?)

    fun connectionInfo(): ConnectionInfo? =
        activePc()?.let { ConnectionInfo(it.id, it.name, it.hosts, manualHosts(it.id), prefs.getString(foundKey(it.id), null)) }

    /**
     * Whether computer [id] is still paired. Read from the stored list, not this instance's copy: each AgentLink (panel,
     * clipboard service, notifications) loads the list once, and another one may have forgotten the computer since.
     */
    private fun stillPaired(id: String): Boolean = try {
        val a = JSONArray(prefs.getString("pcs", "[]"))
        (0 until a.length()).any { a.getJSONObject(it).optString("id") == id }
    } catch (_: Exception) { false }

    /**
     * Stores the addresses typed for computer [id] (IPv4 or host names, separated by commas, spaces or semicolons;
     * empty clears them). Returns the stored list, or null when that computer is no longer paired or an entry is not
     * an address. Any address is safe to try: the computer must still show the pinned certificate before the token
     * is sent.
     */
    fun setManualHosts(id: String, text: String): List<String>? {
        val list = parseManualHosts(text) ?: return null
        synchronized(pcsLock) {
            if (closed || !stillPaired(id)) return null
            prefs.edit().putString(manualKey(id), list.joinToString(",")).apply()
        }
        if (activePc()?.id == id) { preferredHost = 0; trackpadSocket.close() }
        return list
    }

    // The search state (searchLock, search, backOff) is in the companion object: one search and one schedule for the
    // whole app, across AgentLink instances and activity restarts.

    /**
     * After every address of the active computer failed: search the network in the background, but only with the
     * switch on ([autoSearch]), only from the panel while it is on screen ([searchesAutomatically]), and only when
     * [SearchBackOff] allows it (45 s after the previous search, up to 10 minutes after repeated misses).
     */
    private fun maybeDiscover(pc: Pc) {
        if (!searchesAutomatically || !autoSearch) return
        startSearch(pc, automatic = true)
    }

    /**
     * Searches the phone's network for computer [id] now (the dialog's button; works with the switch off). When a
     * search for it is already running, waits for that one instead; when another computer's search is running, waits
     * for it to end and then searches for [id]. So "not found" is only said after a search for [id] finished. Blocks:
     * call it off the main thread.
     */
    fun discover(id: String): String? {
        val pc = pcs.firstOrNull { it.id == id } ?: return null
        // a few turns at most: an automatic search for another computer may start again in between
        repeat(3) {
            startSearch(pc, automatic = false)?.let { mine -> return try { mine.get() } catch (_: Exception) { null } }
            val other = synchronized(searchLock) { search?.second?.takeUnless { it.isDone } } ?: return@repeat
            try { other.get() } catch (_: Exception) {}
        }
        return null
    }

    /**
     * Starts a search for [pc] unless one is running. An automatic search waits for [SearchBackOff]; one the user
     * asked for does not. Returns the search running for [pc] (new or already running), or null when none is.
     */
    private fun startSearch(pc: Pc, automatic: Boolean): java.util.concurrent.FutureTask<String?>? {
        val links = lanLinks()
        val network = networkKey(links)
        val task = java.util.concurrent.FutureTask { runSearch(pc, links, network) }
        synchronized(searchLock) {
            val running = search?.takeIf { !it.second.isDone }
            if (running != null) return if (running.first == pc.id) running.second else null
            val now = System.currentTimeMillis()
            // not for a computer another AgentLink has forgotten (this instance's list may still have it)
            if (closed || !stillPaired(pc.id) || (automatic && (links.isEmpty() || !backOff.mayStart(network, now)))) return null
            backOff.started(now)
            search = pc.id to task
        }
        Thread(task, "phonebox-discover").start()
        return task
    }

    /**
     * Looks for [pc] on the phone's own Wi-Fi/Ethernet subnets [links] ([searchCandidates]: private addresses only,
     * the link's own subnet and never more than the /24 around the phone's address): every address with the
     * computer's port open is asked for its certificate, and only the one matching the pinned fingerprint counts. The
     * token is never sent while searching. [SEARCH_PROBES] addresses at a time, each with a short time limit. Each
     * probe is bound to the Android network of its subnet, so the search reaches the Wi-Fi even while mobile data or a
     * VPN is the default network. Returns the address found, also stored for the computer if it is still paired.
     */
    private fun runSearch(pc: Pc, links: List<LanLink>, network: String): String? {
        val host = try { probe(pc, links) } catch (_: Exception) { null }
        synchronized(searchLock) { backOff.finished(network, host != null) }
        if (host == null) return null
        synchronized(pcsLock) {
            // forgotten while the search ran: its addresses must not come back. A closed instance still stores the
            // result: the search is shared, and a newer instance may be waiting for it.
            if (!stillPaired(pc.id)) return null
            prefs.edit().putString(foundKey(pc.id), host).apply()
        }
        if (activePc()?.id == pc.id) { preferredHost = 0; trackpadSocket.close() }
        return host
    }

    private fun probe(pc: Pc, links: List<LanLink>): String? {
        val own = links.mapNotNull { it.address.hostAddress }.toSet()
        val candidates = links.flatMap { link ->
            val network = networkOwning(link)
            searchCandidates(link.address.hostAddress ?: "", link.prefixLength, pc.hosts).filter { it !in own }.map { it to network }
        }.distinct() // a host and its network together: two links may use the same subnet numbers
        if (candidates.isEmpty()) return null
        val f = pinnedFactory(pc.id)
        val pool = Executors.newFixedThreadPool(SEARCH_PROBES)
        try {
            val done = java.util.concurrent.ExecutorCompletionService<String?>(pool)
            candidates.forEach { (host, network) ->
                done.submit(java.util.concurrent.Callable { if (answersAs(host, pc.port, f, network)) host else null })
            }
            repeat(candidates.size) {
                done.poll(15, java.util.concurrent.TimeUnit.SECONDS)?.get()?.let { return it }
            }
            return null
        } finally {
            pool.shutdownNow()
        }
    }

    /**
     * True when [host] accepts a TLS connection on [port] with the pinned certificate ([f] rejects any other). The
     * socket is bound to [network] where Android allows it (API 23+), as the Wake button's packets are.
     */
    private fun answersAs(host: String, port: Int, f: SSLSocketFactory, network: android.net.Network?): Boolean = try {
        java.net.Socket().use { raw ->
            // inside use: a bind that fails (Wi-Fi gone since the lookup) still closes the socket
            if (network != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) network.bindSocket(raw)
            raw.connect(java.net.InetSocketAddress(host, port), 400)
            (f.createSocket(raw, host, port, true) as javax.net.ssl.SSLSocket).use { s ->
                s.soTimeout = 2000
                s.startHandshake()
                true
            }
        }
    } catch (_: Exception) { false }
    private val appVersion = context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: ""
    // Identifies this phone to the agent (several phones can show different pages): a short hash of the app-scoped
    // Android id, and the model name.
    private val deviceId = MessageDigest.getInstance("SHA-256")
        .digest((Settings.Secure.getString(context.contentResolver, Settings.Secure.ANDROID_ID) ?: "unknown").toByteArray())
        .take(6).joinToString("") { "%02x".format(it) }
    private val deviceModel = "${Build.MANUFACTURER} ${Build.MODEL}".filter { it in ' '..'~' }.trim().take(40)
    private val webViewInfo = runCatching {
        WebViewCompat.getCurrentWebViewPackage(context)?.let { p ->
            "${p.packageName}/${p.versionName ?: ""}".filter { it in ' '..'~' }.trim().take(80)
        } ?: ""
    }.getOrDefault("")
    private val background = Executors.newSingleThreadExecutor()
    @Volatile private var lastPair = 0L
    @Volatile private var preferredHost = 0
    @Volatile private var factory: Pair<String, SSLSocketFactory>? = null
    @Volatile private var usbFactory: Pair<String, SSLSocketFactory>? = null // its own: the USB agent's pin may differ from the Wi-Fi PC's

    /** An open stream: its [route], the [reply] and which computer answered ([computer]: the certificate it was pinned to). */
    class Stream(val route: Route, val reply: Reply, val computer: String)

    /**
     * Opens a long-lived GET (the live stream) over the best route; null when the PC is unreachable. [readTimeoutMs]: how
     * long a silent stream may stay open before the read gives up (the panel's stream sends every second). [resumeFor]: the
     * bridge stream's Last-Event-ID for the computer an attempt is about to reach (USB is tried first and may lead to a
     * different computer than Wi-Fi does, so one id for both could be another computer's); null sends none, as the panel's does.
     */
    fun stream(path: String, readTimeoutMs: Int = STREAM_READ_TIMEOUT, resumeFor: (String) -> String? = { null }): Stream? {
        fun resume(computer: String) = resumeFor(computer)?.let { mapOf("Last-Event-ID" to it) } ?: emptyMap()
        val wifiPc = activePc()
        var usbRefusal: Stream? = null
        UsbKey.pin(context)?.let { pin ->
            usb("GET", path, readTimeoutMs, null, null, resume(pin), pin)?.let { reply ->
                val attempt = Stream(Route.USB, reply, pin)
                if (reply.code == 200 || path != "/api/bridge/stream" || wifiPc == null || wifiPc.id == pin) {
                    route = Route.USB
                    return attempt
                }
                usbRefusal = attempt
            }
        }
        if (wifiPc != null) {
            val reply = wifi("GET", path, readTimeoutMs, null, null, target = wifiPc, headers = resume(wifiPc.id))
            if (reply != null) {
                usbRefusal?.reply?.body?.close()
                route = Route.WIFI
                return Stream(Route.WIFI, reply, wifiPc.id)
            }
        }
        if (usbRefusal != null) route = Route.USB
        return usbRefusal
    }

    /**
     * Forwards a request (method + path with query) to the agent over the best available route. [readTimeoutMs]: how
     * long the agent may take to answer once connected; the panel passes its own deadline (see [panelReadTimeout]).
     */
    fun request(method: String, pathAndQuery: String, readTimeoutMs: Int = REQUEST_READ_TIMEOUT): Reply =
        request(method, pathAndQuery, null, null, readTimeoutMs)

    /** A notification batch and its config check must address the same paired computer. */
    internal class NotificationTarget(val paired: Pc?, val usbPin: String?) {
        val identity: String? get() = paired?.id ?: usbPin
    }

    internal fun notificationTarget(): NotificationTarget {
        val paired = activePc()
        return NotificationTarget(paired, UsbKey.pin(context)?.takeIf { paired == null || paired.id == it })
    }

    internal fun requestNotification(target: NotificationTarget, body: ByteArray?): Reply {
        val method = if (body == null) "GET" else "POST"
        val path = if (body == null) "/api/config" else "/api/bridge/notification"
        val contentType = if (body == null) null else "application/json"
        val wired = target.usbPin?.let { usb(method, path, 4000, body, contentType, pin = it) }
        if (wired != null) return wired
        val wireless = target.paired?.let { wifi(method, path, 4000, body, contentType, target = it) }
        return wireless ?: Reply(503, "application/json", ByteArrayInputStream(ByteArray(0)))
    }

    fun request(method: String, pathAndQuery: String, body: ByteArray?, contentType: String?,
                readTimeoutMs: Int = REQUEST_READ_TIMEOUT): Reply {
        if (method == "POST" && pathAndQuery == "/api/bridge/clipboard")
            return sendBridgeClipboard(pathAndQuery, body, contentType)
        // USB is tried first; a tunnel that accepts and then stalls must leave the Wi-Fi attempt time to answer inside
        // the panel's deadline, so USB gets that deadline minus the usual 4 s (never less than 4 s itself)
        usb(method, pathAndQuery, usbReadTimeout(readTimeoutMs), body, contentType)?.let {
            route = Route.USB
            maybePair()
            return it
        }
        wifi(method, pathAndQuery, readTimeoutMs, body, contentType)?.let {
            route = Route.WIFI
            maybeRefreshMacs()
            return it
        }
        route = Route.NONE
        return Reply(503, "application/json", ByteArrayInputStream("""{"error":"offline"}""".toByteArray()))
    }

    private fun sendBridgeClipboard(path: String, body: ByteArray?, contentType: String?): Reply {
        val usbPin = UsbKey.pin(context)
        val paired = activePc()
        val wired = usbPin?.let { usb("POST", path, 4000, body, contentType, pin = it) }
        if (wired != null && (paired == null || paired.id == usbPin || !BridgeClip.canFallBackFromUsb(wired.code))) {
            route = Route.USB
            return wired
        }
        val wireless = paired?.let { wifi("POST", path, 4000, body, contentType, target = it) }
        if (wireless != null) {
            try { wired?.body?.close() } catch (_: Exception) {}
            route = Route.WIFI
            return wireless
        }
        if (wired != null) {
            route = Route.USB
            return wired
        }
        route = Route.NONE
        return Reply(503, "application/json", ByteArrayInputStream("{\"error\":\"offline\"}".toByteArray()))
    }

    val trackpadSocket = TrackpadSocket(this)

    private class TrackpadEvent(val type: String, var dx: Float, var dy: Float, var delta: Float)
    private var inFlight = false
    private val pendingEvents = java.util.ArrayDeque<TrackpadEvent>()
    private val httpTrackpadLock = Any()

    fun sendTrackpad(type: String, dx: Float, dy: Float, delta: Float) {
        if (route == Route.USB || !trackpadSocket.send(type, dx, dy, delta)) {
            coalesceHttpTrackpad(type, dx, dy, delta)
        }
    }

    private fun coalesceHttpTrackpad(type: String, dx: Float, dy: Float, delta: Float) {
        synchronized(httpTrackpadLock) {
            if (inFlight) {
                val last = pendingEvents.peekLast()
                if (last != null && last.type == type && (type == "move" || type == "scroll")) {
                    last.dx += dx
                    last.dy += dy
                    last.delta += delta
                } else {
                    pendingEvents.addLast(TrackpadEvent(type, dx, dy, delta))
                }
                return
            }
            inFlight = true
        }
        dispatchHttpTrackpad(type, dx, dy, delta)
    }

    private fun dispatchHttpTrackpad(type: String, dx: Float, dy: Float, delta: Float) {
        background.execute {
            try {
                val json = """{"type":"$type","dx":$dx,"dy":$dy,"delta":$delta}""".toByteArray(Charsets.UTF_8)
                val reply = request("POST", "/api/trackpad", body = json, contentType = "application/json")
                try { reply.body.close() } catch (_: Exception) {}
            } finally {
                var nextType = ""
                var nextDx = 0f
                var nextDy = 0f
                var nextDelta = 0f
                var hasNext = false
                synchronized(httpTrackpadLock) {
                    val next = pendingEvents.pollFirst()
                    if (next != null) {
                        nextType = next.type
                        nextDx = next.dx
                        nextDy = next.dy
                        nextDelta = next.delta
                        hasNext = true
                    } else {
                        inFlight = false
                    }
                }
                if (hasNext) {
                    dispatchHttpTrackpad(nextType, nextDx, nextDy, nextDelta)
                }
            }
        }
    }

    private fun usb(method: String, pathAndQuery: String, readTimeout: Int = 4000): Reply? =
        usb(method, pathAndQuery, readTimeout, null, null)

    private fun usb(method: String, pathAndQuery: String, readTimeout: Int, body: ByteArray?, contentType: String?,
                    headers: Map<String, String> = emptyMap(), pin: String? = UsbKey.pin(context)): Reply? = try {
        if (pin == null || !usbWorthTrying(pin)) null
        else {
            val c = usbConnection(pathAndQuery, pin)
            c.connectTimeout = 400 // refused instantly when no adb reverse tunnel exists
            headers.forEach { (name, value) -> c.setRequestProperty(name, value) }
            val r = send(c, method, readTimeout, body, contentType)
            // a POST cut off on the way says nothing good about the tunnel: the next request checks it again
            if (r.transportUnknown) usbHealth.unsure() else usbHealth.ok()
            if (r.code == 401) {
                // the agent doesn't know this app's key yet (it reads it over adb within seconds): nothing ran, try Wi-Fi
                try { r.body.close() } catch (_: Exception) {}
                null
            } else r
        }
    } catch (e: Exception) {
        usbHealth.unsure()
        null
    }

    private val usbHealth = UsbHealth()

    /**
     * Whether a request should go over USB now (#750): a tunnel that worked a moment ago is used at once; otherwise a short
     * handshake (at most about 2 s) decides, instead of a request that waits out its whole read timeout on a silent tunnel.
     */
    private fun usbWorthTrying(pin: String): Boolean {
        usbHealth.decide()?.let { return it }
        return when (UsbProbe.check(usbFactoryFor(pin), "127.0.0.1", USB_PORT)) {
            UsbProbe.Result.REACHABLE -> { usbHealth.ok(); true }
            UsbProbe.Result.STALLED -> { usbHealth.down(); false }
            UsbProbe.Result.REFUSED -> false
        }
    }

    private fun usbFactoryFor(pin: String): SSLSocketFactory =
        usbFactory?.takeIf { it.first == pin }?.second ?: pinnedFactory(pin).also { usbFactory = pin to it }

    /** A USB request: TLS pinned to the agent's certificate, then the key. Without a pin yet, USB is not used at all. */
    private fun usbConnection(pathAndQuery: String, pin: String? = UsbKey.pin(context)): HttpURLConnection {
        if (pin == null) throw java.io.IOException("no USB pin yet")
        val f = usbFactoryFor(pin)
        return (URL("$USB_BASE$pathAndQuery").openConnection() as HttpsURLConnection).apply {
            sslSocketFactory = f
            hostnameVerifier = PINNED_HOSTNAME_VERIFIER // identity is the pinned certificate
            setRequestProperty("Authorization", "Bearer ${UsbKey.get(context)}")
        }
    }

    private fun wifi(method: String, pathAndQuery: String, readTimeout: Int = 4000): Reply? =
        wifi(method, pathAndQuery, readTimeout, null, null)

    /** Over Wi-Fi to the active computer, or to [target] when a caller must reach one particular computer. */
    private fun wifi(method: String, pathAndQuery: String, readTimeout: Int, body: ByteArray?, contentType: String?, target: Pc? = null,
                     headers: Map<String, String> = emptyMap()): Reply? {
        val pc = target ?: activePc() ?: return null
        val hosts = addresses(pc)
        val token = pc.token
        val pin = pc.id
        val port = pc.port
        val isActive = target == null || target.id == activePc()?.id
        if (hosts.isEmpty()) {
            // paired while the computer had no eligible address (hosts: []): the search is the only way to find it
            if (isActive) maybeDiscover(pc)
            return null
        }
        // Reuse one socket factory per pinned certificate so HTTPS connections are kept alive between requests.
        val f = factory?.takeIf { it.first == pin }?.second ?: pinnedFactory(pin).also { factory = pin to it }
        // Start with the address that worked last time.
        // (preferredHost indexes the active computer's addresses, so another computer neither uses nor sets it)
        val order = hosts.indices.sortedBy { if (target == null && it == preferredHost) -1 else it }
        for (i in order) {
            try {
                val c = URL("https://${hosts[i]}:$port$pathAndQuery").openConnection() as HttpsURLConnection
                c.sslSocketFactory = f
                c.hostnameVerifier = PINNED_HOSTNAME_VERIFIER // identity is the pinned certificate
                c.connectTimeout = 1500
                c.setRequestProperty("Authorization", "Bearer $token")
                headers.forEach { (name, value) -> c.setRequestProperty(name, value) }
                val r = send(c, method, readTimeout, body, contentType)
                if (target == null) preferredHost = i
                return r
            } catch (e: Exception) {
                // try the next address
            }
        }
        // none answered: the computer may have another address on this network (a different Wi-Fi), look for it
        if (isActive) maybeDiscover(pc)
        return null
    }

    private fun send(c: HttpURLConnection, method: String, readTimeout: Int = 4000): Reply =
        send(c, method, readTimeout, null, null)

    private fun send(c: HttpURLConnection, method: String, readTimeout: Int, body: ByteArray?, contentType: String?): Reply = try {
        exchange(c, method, readTimeout, body, contentType)
    } catch (e: Exception) {
        // A failed request frees its socket now instead of when the garbage collector gets to it: on Android 6 each
        // TLS socket also holds two pipe descriptors, and the system's TLS code aborts the app once 1024 are open (#389).
        c.disconnect()
        throw e
    }

    private fun exchange(c: HttpURLConnection, method: String, readTimeout: Int, body: ByteArray?, contentType: String?): Reply {
        // every POST acts on the computer (a container restart, a Home Assistant switch, a macro): none may run twice
        val controlPost = method == "POST"
        c.instanceFollowRedirects = false
        c.requestMethod = method
        c.setRequestProperty("X-PhoneBox-App", appVersion) // lets the agent offer updates
        c.setRequestProperty("X-PhoneBox-Device", deviceId)
        c.setRequestProperty("X-PhoneBox-Model", deviceModel)
        if (webViewInfo.isNotEmpty()) c.setRequestProperty("X-PhoneBox-WebView", webViewInfo)
        // A workflow or service restart can take longer than a state poll.
        c.readTimeout = if (controlPost) 30000 else readTimeout
        c.useCaches = false
        if (method == "POST") {
            c.doOutput = true
            if (contentType != null && body != null) c.setRequestProperty("Content-Type", contentType)
            c.setFixedLengthStreamingMode(body?.size ?: 0)
            val output = c.outputStream
            try { output.use { if (body != null) it.write(body) } }
            catch (_: java.io.IOException) { return unknownPost(c) }
        }
        val code = try { c.responseCode } catch (e: java.io.IOException) {
            if (!controlPost) throw e
            return unknownPost(c)
        }
        if (code !in 100..599 || code in 300..399) {
            try { (if (code >= 400) c.errorStream else c.inputStream)?.close() } catch (_: Exception) {}
            c.disconnect()
            return Reply(502, "application/json", ByteArrayInputStream("""{"error":"unexpected response"}""".toByteArray()))
        }
        val body = (if (code >= 400) c.errorStream else c.inputStream) ?: ByteArrayInputStream(ByteArray(0))
        val headers = listOf("Content-Security-Policy", "X-Content-Type-Options")
            .mapNotNull { name -> c.getHeaderField(name)?.let { name to it } }.toMap()
        return Reply(code, c.contentType, body, headers)
    }

    private fun unknownPost(c: HttpURLConnection): Reply {
        // A write may have reached the computer. Do not try any other route or address.
        c.disconnect()
        return Reply(504, "application/json", ByteArrayInputStream(
            """{"ok":false,"error":"The command result is unknown; check the computer before retrying"}""".toByteArray()),
            transportUnknown = true)
    }

    private val macRefreshThrottle = RefreshThrottle(10 * 60_000)

    /**
     * Over Wi-Fi only (no USB refresh of the pairing), asks the agent for its MACs at most every 10 minutes for each
     * computer, so a replaced network card does not leave the Wake button sending to the old address, and one
     * computer's refresh does not hold another's back. The answer replaces the list.
     */
    private fun maybeRefreshMacs() {
        // the computer is fixed here, on the calling thread: the worker must not look the active one up again, or a
        // switch in between would send the request to (and save the answer for) another computer
        val pc = activePc() ?: return
        if (!macRefreshThrottle.allow(pc.id, System.currentTimeMillis())) return
        try {
            background.execute {
                try { refreshMacs(pc) } catch (_: Exception) {}
            }
        } catch (_: java.util.concurrent.RejectedExecutionException) {
        }
    }

    /** Asks [pc] (not whichever computer is active now) for its MACs and replaces the stored list of that same computer. */
    private fun refreshMacs(pc: Pc) {
        val r = wifi("GET", "/api/wake/macs", 4000, null, null, pc) ?: return
        if (r.code != 200) { r.body.close(); return }
        val macs = r.body.use { WakePacket.macsFrom(JSONObject(it.bufferedReader().readText()).optJSONArray("macs")) } ?: return
        synchronized(pcsLock) {
            val current = pcs.firstOrNull { it.id == pc.id }
            if (!closed && current != null && current.macs != macs)
                savePcs(pcs.map { if (it.id == pc.id) Pc(it.id, it.name, it.hosts, it.port, it.token, macs) else it }, activeId)
        }
    }

    /**
     * Where a packet can leave from, read from the network interfaces themselves: the interface name, the address and
     * the subnet's broadcast address are not something Android's ConnectivityManager gives. The Android network that
     * runs on the interface is looked up separately by [networkOwning]. Private addresses only.
     */
    private fun lanLinks(): List<LanLink> = try {
        (java.net.NetworkInterface.getNetworkInterfaces()?.toList() ?: emptyList())
            .filter { it.isUp && !it.isLoopback && (it.name.startsWith("wlan") || it.name.startsWith("eth")) }
            .flatMap { ni ->
                ni.interfaceAddresses.mapNotNull { ia ->
                    (ia.address as? java.net.Inet4Address)?.takeIf { it.isSiteLocalAddress }?.let { LanLink(it, ia.broadcast, ni.name, ia.networkPrefixLength.toInt()) }
                }
            }
    } catch (_: Exception) { emptyList() }

    /**
     * The Android network that runs on [link]'s interface and holds its address (for a Wi-Fi link, the Wi-Fi network).
     * Needs ACCESS_NETWORK_STATE; null when none matches or Android refuses the lookup.
     */
    @Suppress("DEPRECATION") // allNetworks: still the only way to list every network on API 21-30
    private fun networkOwning(link: LanLink): android.net.Network? = try {
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as android.net.ConnectivityManager
        WakePacket.networkOwning(link, cm.allNetworks.map { n ->
            val properties = cm.getLinkProperties(n)
            NetCandidate(n, properties?.interfaceName, properties?.linkAddresses?.map { it.address } ?: emptyList())
        })
    } catch (_: Exception) { null }

    /**
     * Where a packet for [pc] may leave from: a link on a network the computer is on (its subnet holds one of the
     * computer's paired or certificate-verified addresses, never a typed one, so never a café's or a hotel's network)
     * whose Android network can be named, because the socket is bound to that network and nothing is sent without
     * it. Below API 22 a DatagramSocket cannot be bound to a network, so there is no link there at all.
     */
    private fun wakeTargets(pc: Pc): List<Pair<LanLink, android.net.Network>> {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.LOLLIPOP_MR1) return emptyList()
        return WakePacket.linksOnOwnNetwork(verifiedAddresses(pc), lanLinks()).mapNotNull { link -> networkOwning(link)?.let { link to it } }
    }

    /** True when the active computer's MACs are known and the phone is on that computer's own network, where a packet can be sent. */
    fun canWake(): Boolean = activePc()?.let { it.macs.isNotEmpty() && wakeTargets(it).isNotEmpty() } == true

    /**
     * Sends the magic packet for the stored computer [id] (3 times, 100 ms apart) to its MACs, on the phone's links to
     * that computer's own network, to the subnet's broadcast address and to 255.255.255.255. The page only ever passes
     * an id. Returns false when nothing can be sent (unknown id, no MAC stored, not on the computer's network); true
     * once it is queued.
     */
    fun wake(id: String): Boolean {
        val pc = pcs.firstOrNull { it.id == id } ?: return false
        val macs = pc.macs.mapNotNull { WakePacket.parseMac(it) }
        val targets = wakeTargets(pc)
        if (macs.isEmpty() || targets.isEmpty()) return false
        val networks = targets.toMap() // looked up once per burst, not for every packet
        return try {
            background.execute {
                WakePacket.burst(macs, targets.map { it.first }, send = { link, target, packet ->
                    val network = networks.getValue(link)
                    java.net.DatagramSocket().use {
                        // inside use: a bind that fails (Wi-Fi gone since the lookup) must still close the socket
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP_MR1) network.bindSocket(it)
                        it.broadcast = true
                        it.send(java.net.DatagramPacket(packet, packet.size, target, WakePacket.PORT))
                    }
                })
            }
            true
        } catch (_: java.util.concurrent.RejectedExecutionException) { false }
    }

    /** While on USB, refresh the Wi-Fi pairing data about once a minute. */
    private fun maybePair() {
        val now = System.currentTimeMillis()
        if (now - lastPair < 60_000) return
        lastPair = now
        try {
            background.execute {
                try {
                    refreshPairing(usbConnection("/api/pair"))
                } catch (_: Exception) {
                }
            }
        } catch (_: java.util.concurrent.RejectedExecutionException) {
        }
    }

    private fun refreshPairing(c: HttpURLConnection) {
        // released on every way out, a header read that throws included
        try { readPairing(c) } finally { c.disconnect() }
    }

    private fun readPairing(c: HttpURLConnection) {
        c.instanceFollowRedirects = false
        c.connectTimeout = 800
        c.readTimeout = 3000
        val code = c.responseCode
        if (code != 200) {
            // a redirect or error body is not the agent's pairing answer: it must not add or forget a computer
            try { (if (code >= 400) c.errorStream else c.inputStream)?.close() } catch (_: Exception) {}
            return
        }
        val j = JSONObject(c.inputStream.bufferedReader().use { it.readText() })
        val name = j.optString("pc")
        if (j.optBoolean("enabled")) {
            // add or refresh this computer and make it the active one
            val hosts = j.getJSONArray("hosts")
            val fingerprint = j.getString("fingerprint")
            val reportedMacs = WakePacket.macsFrom(j.optJSONArray("macs"))
            synchronized(pcsLock) {
                if (!closed) {
                    // an older agent sends no list: keep the MACs already stored instead of forgetting them
                    val pc = Pc(fingerprint, name, (0 until hosts.length()).map { hosts.getString(it) }, j.getInt("port"), j.getString("token"),
                        reportedMacs ?: pcs.firstOrNull { it.id == fingerprint }?.macs ?: emptyList())
                    savePcs(pcs.filter { it.id != pc.id && !(name.isNotEmpty() && it.name == name) } + pc, pc.id)
                }
            }
        } else if (name.isNotEmpty()) {
            // Wi-Fi was turned off on this computer: forget its pairing, keep the others
            synchronized(pcsLock) {
                val rest = pcs.filter { it.name != name }
                if (!closed && rest.size != pcs.size) savePcs(rest, rest.firstOrNull { it.id == activeId }?.id ?: rest.firstOrNull()?.id)
            }
        }
    }

    /**
     * Set by [close] under [pcsLock]. shutdownNow() does not wait for a refresh already running; one that reaches the
     * lock after close() must not save this instance's list over a newer instance's change (e.g. a forgotten computer).
     */
    private var closed = false

    fun close() {
        synchronized(pcsLock) { closed = true }
        trackpadSocket.close()
        background.shutdownNow()
    }

    fun pairedPc(): String? = activePc()?.name

    /** Why a pairing failed, so the shell can say it in the phone's language instead of English inside a dialog. */
    sealed class PairFailure {
        /** No address answered: not the same network, or the firewall blocked PhoneBox. */
        data class Unreachable(val pc: String, val hosts: List<String>) : PairFailure()

        /** The agent refused the one-time code (it works once, for five minutes). */
        data class CodeRejected(val pc: String) : PairFailure()

        /** The agent answered, but with an HTTP status the pairing flow does not know. */
        data class BadAnswer(val pc: String, val code: Int) : PairFailure()

        /** The certificate is not the one in the QR code, so this is not the computer the user confirmed. */
        data class WrongCertificate(val pc: String) : PairFailure()

        fun message(context: Context): String = when (this) {
            is Unreachable -> context.getString(R.string.pair_failed_unreachable, pc, hosts.joinToString())
            is CodeRejected -> context.getString(R.string.pair_failed_code, pc)
            is BadAnswer -> context.getString(R.string.pair_failed_answer, pc, code)
            is WrongCertificate -> context.getString(R.string.pair_failed_certificate)
        }
    }

    /**
     * Pairing without USB: the computer's settings page shows a QR code with this link, and the phone trades the
     * one-time code for the Wi-Fi key. The certificate fingerprint in the link is pinned from the first connection,
     * as with USB pairing, so the key only ever goes to that computer.
     */
    class PairLink(val pc: String, val fingerprint: String, val port: Int, val hosts: List<String>, val code: String) {
        /**
         * The start of the certificate fingerprint, shown on the computer next to the QR code and in the phone's
         * confirmation: a link from anyone else (another computer, a message) shows a different code.
         */
        val check: String get() = fingerprint.take(8).uppercase().chunked(4).joinToString(" ")

        companion object {
            private val FINGERPRINT = Regex("^[0-9a-f]{64}$")
            private val CODE = Regex("^[A-Za-z0-9_-]{16,64}$")

            /**
             * Only the addresses the agent offers: private network (10/8, 172.16/12, 192.168/16) and Tailscale
             * (100.64/10) IPv4. A link pointing anywhere else is not a PhoneBox pairing link.
             */
            /** An IPv4 address or a DNS host name (letters, digits, '-' and '.'), as typed in the connection settings. */
            fun isHostName(host: String): Boolean =
                host.length in 1..253 && Regex("^[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\\.[A-Za-z0-9]([A-Za-z0-9-]{0,62}))*\\.?$").matches(host)

            fun isLocalAddress(host: String): Boolean {
                val p = host.split('.')
                if (p.size != 4) return false
                val b = p.map { s -> s.toIntOrNull()?.takeIf { s.length in 1..3 && it in 0..255 } ?: return false }
                return b[0] == 10 || (b[0] == 172 && b[1] in 16..31) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] in 64..127)
            }

            /**
             * Reads https://ersinkoc.github.io/phonebox/pair/#v=1&... (the QR code; the data is in the fragment so it
             * never reaches a web server) or phonebox://pair?v=1&... (the "Open in PhoneBox" button on that page).
             * Anything malformed returns null.
             */
            fun parse(uri: Uri?): PairLink? {
                if (uri == null) return null
                val raw = when {
                    uri.scheme == "https" && uri.host == "ersinkoc.github.io" && uri.path?.startsWith("/phonebox/pair") == true -> uri.encodedFragment
                    uri.scheme == "phonebox" && uri.host == "pair" -> uri.encodedQuery
                    else -> null
                } ?: return null
                val q = raw.split('&').mapNotNull { part ->
                    val i = part.indexOf('=')
                    if (i <= 0) null else part.substring(0, i) to Uri.decode(part.substring(i + 1))
                }.toMap()
                if (q["v"] != "1") return null
                val fp = q["fp"]?.lowercase()?.takeIf { FINGERPRINT.matches(it) } ?: return null
                val port = q["port"]?.toIntOrNull()?.takeIf { it in 1..65535 } ?: return null
                val code = q["c"]?.takeIf { CODE.matches(it) } ?: return null
                val hosts = q["h"].orEmpty().split(',').map { it.trim() }.filter { isLocalAddress(it) }.take(8)
                if (hosts.isEmpty()) return null
                val pc = q["pc"].orEmpty().filter { it >= ' ' }.take(64).ifBlank { "your computer" }
                return PairLink(pc, fp, port, hosts, code)
            }
        }
    }

    /**
     * Trades the link's one-time code for the Wi-Fi key and makes that computer the active one. Blocks (network):
     * call it off the main thread. Returns null when paired, otherwise why it failed, which the shell shows in the
     * phone's language.
     */
    fun claim(link: PairLink): PairFailure? {
        val pinned = pinnedFactory(link.fingerprint)
        var problem: PairFailure = PairFailure.Unreachable(link.pc, link.hosts)
        for (host in link.hosts) {
            try {
                val c = URL("https://$host:${link.port}/api/pair/claim").openConnection() as HttpsURLConnection
                c.instanceFollowRedirects = false
                c.sslSocketFactory = pinned
                c.hostnameVerifier = PINNED_HOSTNAME_VERIFIER // identity is the pinned certificate
                c.connectTimeout = 3000
                c.readTimeout = 8000
                c.requestMethod = "POST"
                c.doOutput = true
                c.setRequestProperty("Content-Type", "application/json")
                c.setRequestProperty("X-PhoneBox-Model", deviceModel)
                c.outputStream.use { it.write(JSONObject().put("code", link.code).toString().toByteArray()) }
                when (c.responseCode) {
                    200 -> {}
                    403 -> return PairFailure.CodeRejected(link.pc)
                    else -> { problem = PairFailure.BadAnswer(link.pc, c.responseCode); continue }
                }
                val j = JSONObject(c.inputStream.bufferedReader().readText())
                if (!j.optString("fingerprint").equals(link.fingerprint, ignoreCase = true)) return PairFailure.WrongCertificate(link.pc)
                val hosts = j.optJSONArray("hosts")?.let { a -> (0 until a.length()).map { a.getString(it) } }
                    ?.filter { PairLink.isLocalAddress(it) }?.takeIf { it.isNotEmpty() } ?: link.hosts
                // the name the user confirmed; only an entry for this very certificate is replaced, never one that
                // merely has the same name
                val reportedMacs = WakePacket.macsFrom(j.optJSONArray("macs"))
                synchronized(pcsLock) {
                    // an empty report (an adapter briefly not eligible) must not wipe the MACs already stored for it
                    val id = link.fingerprint.lowercase()
                    val pc = Pc(id, link.pc, hosts, j.optInt("port", link.port), j.getString("token"),
                        reportedMacs ?: pcs.firstOrNull { it.id == id }?.macs ?: emptyList())
                    savePcs(pcs.filter { it.id != pc.id } + pc, pc.id)
                    factory = null
                    preferredHost = 0
                }
                return null
            } catch (e: javax.net.ssl.SSLException) {
                problem = PairFailure.WrongCertificate(link.pc)
            } catch (e: Exception) {
                // try the next address
            }
        }
        return problem
    }

    private fun pinnedFactory(pin: String): SSLSocketFactory {
        val tm = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) = throw CertificateException()
            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                val fp = MessageDigest.getInstance("SHA-256").digest(chain[0].encoded).joinToString("") { "%02x".format(it) }
                if (!fp.equals(pin, ignoreCase = true)) throw CertificateException("certificate does not match the paired PC")
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = arrayOf()
        }
        return SSLContext.getInstance("TLS").apply { init(null, arrayOf(tm), SecureRandom()) }.socketFactory
    }

    companion object {
        // Android pools HTTPS connections by the hostname verifier as well as the socket factory: a new lambda per
        // request means no reuse, and on Android 6 each new TLS connection costs descriptors until the app is killed
        // (#389, #508). Only for the pinned factories: the pinned certificate, not the host name, is the identity.
        private val PINNED_HOSTNAME_VERIFIER = javax.net.ssl.HostnameVerifier { _, _ -> true }

        /**
         * Guards [search] and [backOff]. Process-wide: several threads fail requests at once (panel, standby probe,
         * trackpad), and a recreated activity must not start the schedule over.
         */
        private val searchLock = Any()

        /** The pairing lock of every AgentLink (see [pcsLock]). */
        private val PAIRING_LOCK = Any()
        private var search: Pair<String, java.util.concurrent.FutureTask<String?>>? = null
        private val backOff = SearchBackOff()

        /** The preference behind [autoSearch]. */
        private const val AUTO_SEARCH = "auto_search"
        /** How many addresses the search tries at a time. */
        const val SEARCH_PROBES = 8

        private const val USB_PORT = 8765
        private const val USB_BASE = "https://127.0.0.1:$USB_PORT"
        /** The agent sends "state" every second, so a silent connection for this long is dead. */
        const val STREAM_READ_TIMEOUT = 8000
        /** A request without a deadline of its own: most answers take milliseconds. */
        const val REQUEST_READ_TIMEOUT = 4000
        /** The longest wait a panel request can ask for (see [panelReadTimeout]). */
        const val MAX_REQUEST_READ_TIMEOUT = 20_000

        /**
         * The read timeout for a panel request: the deadline its `api()` call gives itself (X-PhoneBox-Timeout, in
         * ms), at least [REQUEST_READ_TIMEOUT] and at most [MAX_REQUEST_READ_TIMEOUT]. Without it a slow but working
         * endpoint (the Control Deck's audio devices can take several seconds, #720) was cut off at 4 s while the
         * panel was still willing to wait 15, and the widget said the computer was unreachable.
         */
        /** USB's share of a request's read timeout: room is left for the Wi-Fi attempt after a stalled tunnel. */
        fun usbReadTimeout(readTimeoutMs: Int): Int =
            (readTimeoutMs - REQUEST_READ_TIMEOUT).coerceAtLeast(REQUEST_READ_TIMEOUT)

        /**
         * The addresses typed in the connection settings: IPv4 addresses or host names separated by commas, semicolons
         * or spaces, duplicates dropped. Empty text clears the list. Null when an entry is not an address or there are
         * more than 8.
         */
        fun parseManualHosts(text: String): List<String>? {
            val list = text.split(',', ';', ' ', '\n', '\t').map { it.trim() }.filter { it.isNotEmpty() }.distinct()
            return if (list.size > 8 || list.any { !PairLink.isHostName(it) }) null else list
        }

        /**
         * True for an IPv4 address in a private range (10/8, 172.16/12, 192.168/16). The search looks nowhere else:
         * not on a public network, not on Tailscale's 100.64/10.
         */
        fun isPrivateIpv4(host: String): Boolean {
            val p = host.split('.').map { it.toIntOrNull() ?: return false }
            if (p.size != 4 || p.any { it !in 0..255 }) return false
            return p[0] == 10 || (p[0] == 172 && p[1] in 16..31) || (p[0] == 192 && p[1] == 168)
        }

        /**
         * Where to look for the computer from the phone's address [own] on a subnet of [prefixLength] bits: every
         * other address of that subnet, and never more than the /24 around [own] (a /16 is not searched whole). None
         * when [own] is not a private address ([isPrivateIpv4]) or the subnet has no other host. The last numbers of
         * the paired addresses ([paired]) come first, since routers often give a computer the same one on every
         * network.
         */
        fun searchCandidates(own: String, prefixLength: Int, paired: List<String>): List<String> {
            if (!isPrivateIpv4(own)) return emptyList()
            val bits = prefixLength.coerceAtLeast(24)
            if (bits > 30) return emptyList()
            val p = own.split('.').map { it.toInt() }
            val size = 1 shl (32 - bits)
            val first = p[3] - p[3] % size
            val likely = paired.mapNotNull { it.substringAfterLast('.').toIntOrNull() }.toSet()
            // not the subnet's own address, nor its broadcast address, nor the phone
            return (first + 1 until first + size - 1).filter { it != p[3] }
                .sortedBy { if (it in likely) 0 else 1 }.map { "${p[0]}.${p[1]}.${p[2]}.$it" }
        }

        /** The phone's networks as the search sees them: an automatic search starts its back-off over when they change. */
        internal fun networkKey(links: List<LanLink>): String =
            links.map { "${it.address.hostAddress}/${it.prefixLength}" }.sorted().joinToString(",")

        fun panelReadTimeout(header: String?): Int =
            header?.trim()?.toIntOrNull()?.coerceIn(REQUEST_READ_TIMEOUT, MAX_REQUEST_READ_TIMEOUT) ?: REQUEST_READ_TIMEOUT
        /** The paired computers' preferences. Each AgentLink reads them once, so the clipboard service watches them for changes. */
        const val PAIRING_PREFS = "pairing"
    }
}

/**
 * When the automatic search may run again: 45 s after the previous search, and after repeated misses twice as long
 * for each further one (90 s, 3 min, 6 min), then every 10 minutes. It starts over when the phone's network changes (another Wi-Fi,
 * another address) and once the computer is found. Not thread-safe: AgentLink uses it under its search lock.
 */
internal class SearchBackOff {
    private var last = Long.MIN_VALUE / 2 // when the previous search started; none yet
    private var misses = 0
    private var network: String? = null // the phone's networks the misses were counted on

    fun mayStart(network: String, nowMs: Long): Boolean {
        if (network != this.network) { this.network = network; misses = 0 }
        return nowMs - last >= waitMs(misses)
    }

    fun started(nowMs: Long) { last = nowMs }

    fun finished(network: String, found: Boolean) {
        if (found || network != this.network) { this.network = network; misses = 0 }
        if (!found) misses++
    }

    companion object {
        const val FIRST_WAIT_MS = 45_000L
        const val LONGEST_WAIT_MS = 600_000L

        /** The wait after [misses] searches in a row that found nothing on this network: 45 s for none or one. */
        fun waitMs(misses: Int): Long = minOf(FIRST_WAIT_MS shl (misses - 1).coerceIn(0, 4), LONGEST_WAIT_MS)
    }
}

class TrackpadSocket(private val link: AgentLink) {
    @Volatile private var socket: java.net.Socket? = null
    @Volatile private var out: java.io.OutputStream? = null
    @Volatile private var connecting = false
    private val lock = Any()
    private val random = java.util.Random()

    fun send(type: String, dx: Float, dy: Float, delta: Float): Boolean {
        synchronized(lock) {
            val s = socket
            val o = out
            if (s != null && o != null && !s.isClosed) {
                try {
                    val json = """{"type":"$type","dx":$dx,"dy":$dy,"delta":$delta}"""
                    val payload = json.toByteArray(Charsets.UTF_8)
                    if (payload.size > 125) return false
                    val mask = ByteArray(4).also { random.nextBytes(it) }
                    val frame = ByteArray(6 + payload.size)
                    frame[0] = 0x81.toByte()
                    frame[1] = (0x80 or payload.size).toByte()
                    frame[2] = mask[0]
                    frame[3] = mask[1]
                    frame[4] = mask[2]
                    frame[5] = mask[3]
                    for (i in payload.indices) {
                        frame[6 + i] = (payload[i].toInt() xor mask[i % 4].toInt()).toByte()
                    }
                    o.write(frame)
                    o.flush()
                    return true
                } catch (_: Exception) {
                    close()
                }
            }
        }
        ensureConnected()
        return false
    }

    @Volatile private var lastAttempt = 0L

    fun ensureConnected() {
        if (connecting || link.route == AgentLink.Route.USB) return
        val now = System.currentTimeMillis()
        if (now - lastAttempt < 3000L) return
        val pc = link.activePc() ?: return
        connecting = true
        lastAttempt = now
        Thread({
            try {
                connect(pc)
            } finally {
                connecting = false
            }
        }, "trackpad-ws").start()
    }

    private fun b64(b: ByteArray): String {
        val t = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
        val sb = java.lang.StringBuilder()
        var i = 0
        while (i < b.size) {
            val b0 = b[i++].toInt() and 0xFF
            if (i < b.size) {
                val b1 = b[i++].toInt() and 0xFF
                if (i < b.size) {
                    val b2 = b[i++].toInt() and 0xFF
                    sb.append(t[b0 ushr 2])
                    sb.append(t[((b0 and 3) shl 4) or (b1 ushr 4)])
                    sb.append(t[((b1 and 0xF) shl 2) or (b2 ushr 6)])
                    sb.append(t[b2 and 0x3F])
                } else {
                    sb.append(t[b0 ushr 2])
                    sb.append(t[((b0 and 3) shl 4) or (b1 ushr 4)])
                    sb.append(t[(b1 and 0xF) shl 2])
                    sb.append('=')
                }
            } else {
                sb.append(t[b0 ushr 2])
                sb.append(t[(b0 and 3) shl 4])
                sb.append("==")
            }
        }
        return sb.toString()
    }

    private fun connect(pc: AgentLink.Pc) {
        val hosts = link.addresses(pc)
        val port = pc.port
        val token = pc.token
        val pin = pc.id
        val f = link.getPinnedFactory(pin)

        for (host in hosts) {
            var raw: java.net.Socket? = null
            try {
                raw = f.createSocket()
                raw.tcpNoDelay = true
                raw.connect(java.net.InetSocketAddress(host, port), 2000)
                val s = raw as javax.net.ssl.SSLSocket
                s.soTimeout = 3000
                s.startHandshake()

                val nonce = ByteArray(16).also { random.nextBytes(it) }
                val secKey = b64(nonce)
                val sha = java.security.MessageDigest.getInstance("SHA-1").digest((secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII))
                val expectedAccept = b64(sha)

                val writer = java.io.BufferedWriter(java.io.OutputStreamWriter(s.outputStream, Charsets.US_ASCII))
                writer.write("GET /api/trackpad HTTP/1.1\r\n")
                writer.write("Host: $host:$port\r\n")
                writer.write("Upgrade: websocket\r\n")
                writer.write("Connection: Upgrade\r\n")
                writer.write("Sec-WebSocket-Key: $secKey\r\n")
                writer.write("Sec-WebSocket-Version: 13\r\n")
                writer.write("Authorization: Bearer $token\r\n\r\n")
                writer.flush()

                val reader = java.io.BufferedReader(java.io.InputStreamReader(s.inputStream, Charsets.US_ASCII))
                val status = reader.readLine() ?: throw java.io.IOException("No status")
                if (!status.contains("101")) throw java.io.IOException("Upgrade failed: $status")

                var hasAccept = false
                while (true) {
                    val line = reader.readLine() ?: break
                    if (line.isEmpty()) break
                    if (line.startsWith("Sec-WebSocket-Accept:", ignoreCase = true) && line.substringAfter(':').trim() == expectedAccept) {
                        hasAccept = true
                    }
                }
                if (!hasAccept) throw java.io.IOException("Sec-WebSocket-Accept mismatch")
                s.soTimeout = 0

                synchronized(lock) {
                    if (link.activePc()?.id != pin) {
                        try { s.close() } catch (_: Exception) {}
                        return
                    }
                    socket = s
                    out = s.outputStream
                }
                Thread({
                    try {
                        val input = s.inputStream
                        val buf = ByteArray(64)
                        while (input.read(buf) != -1) { /* ignore incoming websocket frames */ }
                    } catch (_: Exception) {}
                    close(s)
                }, "trackpad-ws-in").start()
                return
            } catch (_: Exception) {
                try { raw?.close() } catch (_: Exception) {}
            }
        }
    }

    fun close(target: java.net.Socket? = null) {
        val s = socket
        if (target == null || s === target) {
            socket = null
            out = null
            try { s?.close() } catch (_: Exception) {}
        }
    }
}
