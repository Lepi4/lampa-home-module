package top.rootu.lampa.shell

import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.drawable.BitmapDrawable
import android.graphics.drawable.GradientDrawable
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Build
import android.os.SystemClock
import android.provider.Settings
import android.util.Base64
import android.util.LruCache
import android.view.KeyEvent
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.webkit.JavascriptInterface
import android.webkit.WebChromeClient
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import android.widget.TextView
import top.rootu.lampa.WakeTrace
import top.rootu.lampa.player.DLog
import org.json.JSONArray
import org.json.JSONObject
import top.rootu.lampa.MainActivity
import top.rootu.lampa.McHostApi
import top.rootu.lampa.R
import top.rootu.lampa.helpers.Prefs.appUrl
import java.io.ByteArrayOutputStream
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.URL
import java.util.UUID
import java.util.concurrent.Executors

// Lampa Media Center: домашний экран-оболочка внутри окна Lampa. Страница из assets лежит поверх WebView Lampa (тот же процесс,
// то же окно, одна задача): Lampa грузится и работает под оболочкой без прозрачных окон, порядок задач больше ни на что не влияет.
// Карточка, плеер, поиск открываются в самой Lampa: оболочка просто скрывается, «Назад»/выход возвращают её.
class ShellHost(private val a: MainActivity) : McHostApi {
    private val appUpdater by lazy { ServerAppUpdater(a) { shown } }
    private lateinit var web: WebView
    private val pool = Executors.newFixedThreadPool(16)
    private val fastPool = Executors.newFixedThreadPool(4)
    private val iconCache = LruCache<String, String>(200)
    private val iconWebpCache = LruCache<String, ByteArray>(200)
    private val iconDiskDir by lazy { java.io.File(a.cacheDir, "app-icons").apply { mkdirs() } }
    private val ui = android.os.Handler(android.os.Looper.getMainLooper())
    private var lastRestartAt = 0L
    private var destroyed = false
    private var pendingSearch: String? = null
    private var searchGeneration = 0L
    private var searchInFlight = false
    private var searchExpiresAt = 0L
    override var shown = true
        private set

    @SuppressLint("SetJavaScriptEnabled")
    override fun attach(startHidden: Boolean) {
        // Документ стартует вместе с оболочкой: watchdog восстановления должен видеть startedAt,
        // даже если корень Lampa не загрузился (сервер недоступен на холодном старте) — иначе
        // needsRecovery() не срабатывает и приложение не восстанавливается до ручного перезапуска.
        a.mcBeginDocument()
        EthernetRecovery.restorePending(a)
        val powerEvents = IntentFilter(Intent.ACTION_SCREEN_OFF).apply { addAction(Intent.ACTION_SCREEN_ON) }
        androidx.core.content.ContextCompat.registerReceiver(a, powerReceiver, powerEvents,
            androidx.core.content.ContextCompat.RECEIVER_NOT_EXPORTED)
        web = WebView(a)
        web.setBackgroundColor(Color.BLACK)
        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            allowFileAccess = true
            @Suppress("DEPRECATION") allowUniversalAccessFromFileURLs = true
            @Suppress("DEPRECATION") allowFileAccessFromFileURLs = true
            mixedContentMode = WebSettings.MIXED_CONTENT_ALWAYS_ALLOW
            cacheMode = WebSettings.LOAD_DEFAULT
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) web.setRendererPriorityPolicy(WebView.RENDERER_PRIORITY_IMPORTANT, false)
        web.settings.userAgentString = web.settings.userAgentString + " McShell"     // сервер по этой метке отличает оболочку от чужих страниц
        web.webChromeClient = WebChromeClient()
        web.webViewClient = shellClient
        web.addJavascriptInterface(Bridge(), "MC")
        a.addContentView(web, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))
        web.loadUrl("file:///android_asset/shell/index.html")
        if (startHidden) hide() else show()
    }

    private var hiddenAt = 0L
    private var rendererGone = false
    @Volatile private var wakeAttempt: String? = null
    @Volatile private var wakeAckSent = false
    private var wakeReloadAt = 0L
    private var lastShellReloadAt = 0L

    private fun iconWebpBytes(pkg: String): ByteArray? {
        if (pkg.isBlank() || pkg.contains('/') || pkg.contains("..")) return null
        iconWebpCache.get(pkg)?.let { return it }
        val disk = java.io.File(iconDiskDir, pkg.replace(Regex("[^a-zA-Z0-9._-]"), "_") + ".webp")
        if (disk.exists() && disk.length() > 0) {
            try {
                val bytes = disk.readBytes()
                iconWebpCache.put(pkg, bytes)
                return bytes
            } catch (_: Exception) {}
        }
        return try {
            val d = a.packageManager.getApplicationIcon(pkg)
            val sz = 72
            val bmp = Bitmap.createBitmap(sz, sz, Bitmap.Config.ARGB_8888)
            val bytes = try {
                val cv = Canvas(bmp)
                val paint = android.graphics.Paint(android.graphics.Paint.FILTER_BITMAP_FLAG or android.graphics.Paint.ANTI_ALIAS_FLAG)
                if (d is BitmapDrawable && d.bitmap != null) {
                    cv.drawBitmap(d.bitmap, null, android.graphics.Rect(0, 0, sz, sz), paint)
                } else {
                    d.setBounds(0, 0, sz, sz)
                    d.draw(cv)
                }
                val bo = ByteArrayOutputStream()
                @Suppress("DEPRECATION")
                val fmt = if (Build.VERSION.SDK_INT >= 30) Bitmap.CompressFormat.WEBP_LOSSY else Bitmap.CompressFormat.WEBP
                bmp.compress(fmt, 80, bo)
                bo.toByteArray()
            } finally {
                bmp.recycle()
            }
            iconWebpCache.put(pkg, bytes)
            try {
                val tmp = java.io.File(iconDiskDir, disk.name + ".tmp-" + Thread.currentThread().id)
                tmp.writeBytes(bytes)
                if (!tmp.renameTo(disk)) tmp.delete()
            } catch (_: Exception) {}
            bytes
        } catch (_: Exception) { null }
    }

    private val shellClient = object : WebViewClient() {
        override fun shouldInterceptRequest(view: WebView?, request: android.webkit.WebResourceRequest?): android.webkit.WebResourceResponse? {
            val uri = request?.url ?: return null
            if (uri.host == "mc-assets.local" && uri.path?.startsWith("/icon/") == true) {
                val pkg = uri.path!!.removePrefix("/icon/").removeSuffix(".webp")
                val bytes = iconWebpBytes(pkg) ?: return android.webkit.WebResourceResponse(
                    "image/webp", null, 404, "Not Found",
                    mapOf("Cache-Control" to "no-store"),
                    java.io.ByteArrayInputStream(ByteArray(0))
                )
                return android.webkit.WebResourceResponse(
                    "image/webp", null, 200, "OK",
                    mapOf("Cache-Control" to "public, max-age=86400"),
                    java.io.ByteArrayInputStream(bytes)
                )
            }
            return null
        }

        override fun onPageFinished(view: WebView?, url: String?) {
            if (destroyed || view == null || view !== web) return
            flushSearch()
            val id = wakeAttempt
            if (id != null && !wakeAckSent) {
                val q = org.json.JSONObject.quote(id)
                try { view.evaluateJavascript("try{MC.shellAck($q,!!(window.__mc&&window.__mc.resume))}catch(e){}", null) } catch (_: Exception) {}
            }
            if (shown) view.requestFocus()
        }

        override fun onRenderProcessGone(view: WebView, detail: android.webkit.RenderProcessGoneDetail): Boolean {
            rendererGone = true
            ui.post { if (!destroyed && view === web) replaceWeb() }
            return true
        }
    }

    // Процесс отрисовки умер: старую страницу не обновляем, тот же мост вешается на новый WebView.
    private fun replaceWeb() {
        val old = if (this::web.isInitialized) web else null
        val parent = old?.parent as? ViewGroup
        if (old != null) {
            parent?.removeView(old)
            try { old.destroy() } catch (_: Exception) {}
        }
        rendererGone = false
        web = WebView(a)
        web.setBackgroundColor(Color.BLACK)
        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            allowFileAccess = true
            @Suppress("DEPRECATION") allowUniversalAccessFromFileURLs = true
            @Suppress("DEPRECATION") allowFileAccessFromFileURLs = true
            mixedContentMode = WebSettings.MIXED_CONTENT_ALWAYS_ALLOW
            cacheMode = WebSettings.LOAD_NO_CACHE
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) web.setRendererPriorityPolicy(WebView.RENDERER_PRIORITY_IMPORTANT, false)
        web.settings.userAgentString = web.settings.userAgentString + " McShell"
        web.webChromeClient = WebChromeClient()
        web.webViewClient = shellClient
        web.addJavascriptInterface(Bridge(), "MC")
        val lp = ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT)
        if (parent != null) parent.addView(web, lp) else a.addContentView(web, lp)
        if (!shown) web.visibility = View.GONE
        web.loadUrl("file:///android_asset/shell/index.html")
    }

    private fun deviceId(): String {
        val sp = a.getSharedPreferences("mc", Context.MODE_PRIVATE)
        var id = sp.getString("dev", null)
        if (id == null) {
            id = "mc" + UUID.randomUUID().toString().replace("-", "").substring(0, 12)
            sp.edit().putString("dev", id).apply()
        }
        return id!!
    }

    // Сон дольше 30 с и оболочка уже на экране. Документ Lampa и плеер не трогаем. Повтор — не раньше минуты.
    private fun softReload(awaySec: Long) {
        if (awaySec <= 30 || destroyed) return
        val now = android.os.SystemClock.elapsedRealtime()
        if (now - lastShellReloadAt < 60_000L) return
        lastShellReloadAt = now
        wakeAckSent = false
        wakeReloadAt = now
        val id = UUID.randomUUID().toString().replace("-", "").substring(0, 12)
        wakeAttempt = id
        WakeTrace.begin(id, a.appUrl, deviceId(), awaySec)
        ui.post {
            if (destroyed) return@post
            if (rendererGone || !this::web.isInitialized) replaceWeb()
            else {
                try {
                    web.settings.cacheMode = WebSettings.LOAD_NO_CACHE
                    web.loadUrl("file:///android_asset/shell/index.html")
                    web.requestFocus()
                } catch (_: Exception) { replaceWeb() }
            }
        }
        ui.postDelayed({
            if (wakeAttempt == id && !wakeAckSent) {
                wakeAckSent = true
                WakeTrace.mark("ack", -1, 0)
            }
        }, 8_000)
    }

    private class Reconnect(val away: Long?, val server: String, val document: Long, val test: Boolean) {
        var attempts = 0
        var running = false
        var transportFailures = 0
        var ethernetCycles = 0
    }

    private data class ServerHealth(val ok: Boolean, val detail: String, val ethernetFailure: Boolean = false)
    private val reconnectDelays = longArrayOf(350L, 1000L, 3000L, 8000L)
    private var reconnect: Reconnect? = null
    private var screenOffAt = 0L
    private var wokeAt = 0L
    private var asleepFor = 0L
    private val powerReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            val now = SystemClock.elapsedRealtime()
            when (intent.action) {
                Intent.ACTION_SCREEN_OFF -> { screenOffAt = now; wokeAt = 0L }
                Intent.ACTION_SCREEN_ON -> {
                    if (screenOffAt == 0L) return
                    asleepFor = now - screenOffAt
                    screenOffAt = 0L
                    wokeAt = now
                    if (a.lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED))
                        reconnectAfterSleep()
                }
            }
        }
    }
    private val clearStatus = Runnable { connectionStatus(null) }
    private var statusView: TextView? = null
    private val connectivity by lazy {
        a.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
    }
    private var networkRegistered = false
    private val wakeProbe = Runnable { reconnect?.let(::checkConnection) }
    private val networkCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onLinkPropertiesChanged(network: Network, properties: android.net.LinkProperties) {
            ui.post {
                val current = reconnect ?: return@post
                if (!destroyed && shown && !current.running && current.attempts == reconnectDelays.size) {
                    current.attempts = 0
                    current.transportFailures = 0
                    ui.postDelayed(wakeProbe, reconnectDelays.first())
                }
            }
        }
    }

    override fun noteWake(awaySec: Long) {
        ui.post {
            if (!reconnectAfterSleep() && reconnect == null && shown)
                js("window.__mc && window.__mc.resume && window.__mc.resume(${minOf(awaySec, 120L)})")
        }
    }

    private fun reconnectAfterSleep(): Boolean {
        if (destroyed || !shown || wokeAt == 0L || asleepFor < 120_000L ||
            SystemClock.elapsedRealtime() - wokeAt > 20_000L) return false
        beginReconnect(asleepFor / 1000)
        wokeAt = 0L
        return true
    }

    private fun beginReconnect(awaySec: Long?, test: Boolean = false) {
        if (destroyed || reconnect?.running == true) return
        reconnect = Reconnect(awaySec, a.appUrl, MainActivity.mcDocument.generation, test)
        ui.removeCallbacks(wakeProbe)
        ui.postDelayed(wakeProbe, reconnectDelays.first())
    }

    private fun checkConnection(current: Reconnect) {
        if (destroyed || !shown || current.running || current.attempts >= reconnectDelays.size) return
        current.running = true
        val attempt = ++current.attempts
        val total = reconnectDelays.size
        val restartEthernet = if (current.test)
            attempt == 1 && current.ethernetCycles == 0 && EthernetRecovery.ready(a, manual = true)
            else current.away != null && current.transportFailures >= 2 && current.ethernetCycles < 2 &&
                EthernetRecovery.ready(a)
        if (restartEthernet) {
            current.ethernetCycles++
            connectionStatus(if (current.test) "Тест · переключаем Ethernet"
                else "Перезапуск Ethernet · ${current.ethernetCycles} из 2")
        } else connectionStatus(if (attempt == 1) "Проверка соединения с сервером…"
            else "Подключение к серверу · попытка $attempt из $total")
        Thread {
            if (restartEthernet) {
                val restored = EthernetRecovery.restart(a, manual = current.test)
                android.util.Log.i("MediaCenter", "Ethernet cycle restored=$restored; manual=${current.test}")
                ui.post {
                    if (reconnect === current) connectionStatus(if (restored) "Ethernet включён · ждём подключения"
                        else "Не удалось переключить Ethernet · проверяем подключение")
                }
                if (restored) android.os.SystemClock.sleep(3500L)
            }
            val health = probeHealth(current.server, bindToNetwork = attempt > 1)
            ui.post {
                if (destroyed || reconnect !== current) return@post
                current.running = false
                if (!shown || current.server != a.appUrl || current.document != MainActivity.mcDocument.generation) {
                    cancelReconnect()
                    return@post
                }
                if (health.ok) {
                    reconnect = null
                    connectionStatus(if (attempt > 1 || current.away == null) "Сервер доступен · обновляем Лампу" else null)
                    ui.postDelayed(clearStatus, 3500L)
                    current.away?.let(::softReload)
                        ?: js("window.__mc && window.__mc.refreshConnection && window.__mc.refreshConnection()")
                    if (attempt > 1 || current.away == null || !MainActivity.mcReady) a.mcReloadUnderShell()
                    DLog.flush()
                } else {
                    if (health.ethernetFailure) current.transportFailures++ else current.transportFailures = 0
                    android.util.Log.w("MediaCenter", "server check $attempt/$total: ${health.detail}")
                    DLog.log("w", "wake_network", "attempt_$attempt", health.detail)
                    if (attempt < total) {
                        connectionStatus("${health.detail} · повторяем подключение")
                        ui.postDelayed(wakeProbe, reconnectDelays[attempt])
                    } else {
                        connectionStatus("${health.detail} · проверка $attempt из $total")
                    }
                }
            }
        }.apply { isDaemon = true }.start()
    }

    private fun connectionStatus(message: String?) {
        ui.removeCallbacks(clearStatus)
        if (message == null || !shown) {
            statusView?.visibility = View.GONE
            return
        }
        val view = statusView ?: TextView(a).apply {
            val density = resources.displayMetrics.density
            fun dp(value: Int) = (value * density).toInt()
            textSize = 17f
            setTextColor(Color.WHITE)
            gravity = Gravity.CENTER
            setPadding(dp(18), dp(10), dp(18), dp(10))
            background = GradientDrawable().apply { setColor(0xe6222222.toInt()); cornerRadius = dp(8).toFloat() }
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            val lp = FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT,
                Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL)
            lp.setMargins(dp(24), 0, dp(24), dp(20))
            a.addContentView(this, lp)
            statusView = this
        }
        view.text = message
        view.visibility = View.VISIBLE
        view.bringToFront()
    }

    private fun cancelReconnect() {
        reconnect = null
        ui.removeCallbacks(wakeProbe)
        connectionStatus(null)
    }

    override fun show() {
        MainActivity.mcShellHidden = false
        MainActivity.mcRestoreLast = false
        a.runVoidJsFunc("(function(){try{localStorage.removeItem('mc_last_activity')}catch(e){}})()", "")
        ui.post {
            val was = shown
            shown = true
            web.visibility = View.VISIBLE
            web.requestFocus()
            try { web.resumeTimers() } catch (_: Exception) {}
            // вернулись на оболочку после Lampa/плеера: пусть обновит ленты («Продолжить», «Мои сериалы»)
            if (!was && hiddenAt > 0 && android.os.SystemClock.elapsedRealtime() - lastShellReloadAt > 2_000)
                js("window.__mc && window.__mc.resume && window.__mc.resume(${(android.os.SystemClock.elapsedRealtime() - hiddenAt) / 1000})")
        }
    }

    override fun hide() {
        MainActivity.mcHiddenAt = android.os.SystemClock.elapsedRealtime()
        MainActivity.mcShellHidden = true
        hiddenAt = MainActivity.mcHiddenAt
        ui.post {
            shown = false
            cancelReconnect()
            web.visibility = View.GONE
            try { a.findViewById<View>(R.id.webView)?.requestFocus() } catch (_: Exception) {}
        }
    }

    override fun onHome() { pendingSearch = null; searchGeneration++; show(); js("window.__mc && window.__mc.home && window.__mc.home()") }

    override fun search(query: String) {
        android.util.Log.i("MediaCenter", "launcher_search_queued chars=${query.length}")
        searchGeneration++
        pendingSearch = query
        searchExpiresAt = android.os.SystemClock.elapsedRealtime() + 20_000
        show()
        ui.post { flushSearch() }
    }

    private fun flushSearch() {
        val query = pendingSearch ?: return
        if (destroyed || !this::web.isInitialized || searchInFlight) return
        if (android.os.SystemClock.elapsedRealtime() > searchExpiresAt) { pendingSearch = null; return }
        val generation = searchGeneration
        val encoded = JSONObject.quote(query)
        searchInFlight = true
        web.evaluateJavascript("(function(){if(!window.__mc||!window.__mc.search)return false;window.__mc.search($encoded);return true;})()") { opened ->
            if (opened == "true") android.util.Log.i("MediaCenter", "launcher_search_opened")
            searchInFlight = false
            if (destroyed) return@evaluateJavascript
            if (opened == "true" && generation == searchGeneration) pendingSearch = null
            if (pendingSearch != null) ui.postDelayed({ flushSearch() }, 100)
        }
    }

    // A recovery decision belongs to the current document and a fresh health
    // response, never to a cached success from before the profile/server change.
    private val probing = java.util.concurrent.atomic.AtomicBoolean(false)
    private var probeDelay = 15_000L
    @Volatile private var nextProbeAt = 0L

    private fun probeHealth(base: String, bindToNetwork: Boolean): ServerHealth {
        var link = "Сеть"
        return try {
            val network = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) connectivity.activeNetwork else null
            val caps = network?.let(connectivity::getNetworkCapabilities)
            link = when {
                caps?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true -> "Ethernet"
                caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true -> "Wi-Fi"
                else -> "Сеть"
            }
            if (bindToNetwork && network == null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.M)
                return ServerHealth(false, "Нет активной сети Android", ethernetFailure = true)
            val url = URL(base.trimEnd('/') + "/home/health")
            val connection = (if (bindToNetwork && network != null) network.openConnection(url)
                else url.openConnection()) as HttpURLConnection
            try {
                connection.connectTimeout = 4000
                connection.readTimeout = 4000
                connection.useCaches = false
                connection.instanceFollowRedirects = false
                connection.setRequestProperty("Connection", "close")
                connection.setRequestProperty("Cache-Control", "no-cache")
                val code = connection.responseCode
                if (code != 200) return ServerHealth(false, "Сервер ответил HTTP $code")
                val health = JSONObject(connection.inputStream.bufferedReader().use { it.readText() })
                if (health.optBoolean("ok") && health.optString("module") == "HomeMedia") ServerHealth(true, link)
                else ServerHealth(false, "Сервер вернул неверный статус")
            } finally { connection.disconnect() }
        } catch (_: org.json.JSONException) {
            ServerHealth(false, "Сервер вернул неверный статус")
        } catch (_: javax.net.ssl.SSLException) {
            ServerHealth(false, "$link · ошибка TLS")
        } catch (_: Exception) {
            ServerHealth(false, "$link · сервер недоступен", ethernetFailure = link == "Ethernet" || link == "Сеть")
        }
    }

    private fun probeServer(now: Long, generation: Long) {
        if (now < nextProbeAt || reconnect != null || !probing.compareAndSet(false, true)) return
        val base = a.appUrl
        Thread {
            val health = probeHealth(base, bindToNetwork = false)
            ui.post {
                probing.set(false)
                if (destroyed || reconnect != null || base != a.appUrl || generation != MainActivity.mcDocument.generation ||
                    !a.lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED)) return@post
                probeDelay = if (health.ok) 15_000L else (probeDelay * 2).coerceAtMost(120_000L)
                val checkedAt = android.os.SystemClock.elapsedRealtime()
                nextProbeAt = checkedAt + probeDelay
                if (health.ok && checkedAt - lastRestartAt > 60_000L && MainActivity.mcDocument.acceptsRecovery(generation, checkedAt)) {
                    val reason = if (MainActivity.mcReady) "no_pong" else "not_ready"
                    DLog.log("w", "watchdog_restart", reason, "fresh health; document=$generation")
                    DLog.flush()
                    Bridge().restartLampa()
                } else if (!health.ok) {
                    DLog.log("w", "watchdog_hold", "server_down", "document=$generation")
                }
            }
        }.apply { isDaemon = true }.start()
    }

    private val watchdog = object : Runnable {
        override fun run() {
            try {
                val now = android.os.SystemClock.elapsedRealtime()
                if (!destroyed && now - lastRestartAt > 60_000 && MainActivity.mcDocument.needsRecovery(now))
                    probeServer(now, MainActivity.mcDocument.generation)
            } catch (_: Exception) {}
            ui.postDelayed(this, 15_000)
        }
    }

    override fun onResume(awaySec: Long?) {
        appUpdater.resume()
        try { web.onResume() } catch (_: Exception) {}
        try { web.resumeTimers() } catch (_: Exception) {}
        ui.removeCallbacks(watchdog); ui.postDelayed(watchdog, 20_000)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N && !networkRegistered) {
            try { connectivity.registerDefaultNetworkCallback(networkCallback); networkRegistered = true } catch (_: Exception) {}
        }
        if (shown && awaySec != null) js("window.__mc && window.__mc.resume && window.__mc.resume($awaySec)")
    }

    override fun onPause() {
        appUpdater.pause()
        try { web.onPause() } catch (_: Exception) {}
        try { DLog.flush() } catch (_: Exception) {}
        cancelReconnect()
        if (networkRegistered) {
            try { connectivity.unregisterNetworkCallback(networkCallback) } catch (_: Exception) {}
            networkRegistered = false
        }
        ui.removeCallbacks(watchdog)
    }

    override fun trimMemory(level: Int) {
        iconCache.evictAll()
        iconWebpCache.evictAll()
        if (level >= android.content.ComponentCallbacks2.TRIM_MEMORY_UI_HIDDEN || !shown) {
            try { web.onPause() } catch (_: Exception) {}
            js("window.__mc && window.__mc.trim && window.__mc.trim()")
        }
    }

    override fun onResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == 7702 || requestCode == 7703) { appUpdater.result(requestCode); return }
        if (requestCode == 7701) {
            val t = if (resultCode == android.app.Activity.RESULT_OK) data?.getStringArrayListExtra(android.speech.RecognizerIntent.EXTRA_RESULTS)?.firstOrNull() ?: "" else ""
            js("window.__mc && window.__mc.onVoice && window.__mc.onVoice(${JSONObject.quote(t)})")
        }
    }

    override fun back() { pendingSearch = null; searchGeneration++; a.mcCancelNavigation();js("window.__mc && window.__mc.back && window.__mc.back()") }

    override fun dispatchKey(event: KeyEvent): Boolean = web.dispatchKeyEvent(event)

    override fun destroy() {
        destroyed = true
        appUpdater.destroy()
        ui.removeCallbacks(watchdog)
        pool.shutdownNow()
        fastPool.shutdownNow()
        cancelReconnect()
        try { a.unregisterReceiver(powerReceiver) } catch (_: IllegalArgumentException) {}
        if (networkRegistered) try { connectivity.unregisterNetworkCallback(networkCallback) } catch (_: Exception) {}
        try { web.destroy() } catch (_: Exception) {}
    }

    private fun js(code: String) {
        a.runOnUiThread { try { web.evaluateJavascript(code, null) } catch (_: Exception) {} }
    }

    inner class Bridge {
        @JavascriptInterface fun profileBoot(pin: String): String {
            val previous = top.rootu.lampa.ProfileRuntime.snapshot()
            val result = top.rootu.lampa.ProfileRuntime.bootstrap(a, a.appUrl, pin)
            val next=top.rootu.lampa.ProfileRuntime.snapshot()
            if (next.optBoolean("ready", false)&&(!previous.optBoolean("ready",false)||previous.optString("token")!=next.optString("token"))) a.mcUserChanged()
            return result
        }
        @JavascriptInterface fun profileRefresh(): String = top.rootu.lampa.ProfileRuntime.refresh(a.appUrl)
        private val refreshing=java.util.concurrent.atomic.AtomicBoolean(false)
        @JavascriptInterface fun iconUrl(pkg: String): String =
            "https://mc-assets.local/icon/" + android.net.Uri.encode(pkg) + ".webp"

        @JavascriptInterface fun profileBootAsync(pin: String) {
            pool.execute {
                val res = profileBoot(pin)
                js("window.__mc&&window.__mc.profileBooted&&window.__mc.profileBooted($res)")
            }
        }

        @JavascriptInterface fun profileRefreshAsync(generation:Int) {
            if(!refreshing.compareAndSet(false,true))return
            pool.execute {
                try { val next=top.rootu.lampa.ProfileRuntime.refresh(a.appUrl)
                    js("window.__mc&&window.__mc.profileRefreshed&&window.__mc.profileRefreshed($next,$generation)")
                } finally {refreshing.set(false)}
            }
        }
        @JavascriptInterface fun profileContext(): String = top.rootu.lampa.ProfileRuntime.contextJson()
        @JavascriptInterface fun profileSwitch(id: String, pin: String): String {
            val result = top.rootu.lampa.ProfileRuntime.switch(a, a.appUrl, id, pin)
            if (try { JSONObject(result).optString("token").isNotBlank() } catch (_: Exception) { false }) a.mcUserChanged()
            return result
        }

        @JavascriptInterface fun server(): String = a.appUrl
        @JavascriptInterface fun appVersion(): String =
            top.rootu.lampa.BuildConfig.VERSION_NAME + " / " + top.rootu.lampa.BuildConfig.VERSION_CODE
        @JavascriptInterface fun setAfrMode(enabled: Boolean) {
            top.rootu.lampa.player.PlayerSettingsStore.acceptAfr(a, enabled)
        }
        @JavascriptInterface fun afrMode(): Boolean = top.rootu.lampa.player.PlayerSettingsStore.afr(a)
        @JavascriptInterface fun chooseAfrMode(enabled: Boolean) = top.rootu.lampa.player.PlayerSettingsStore.chooseAfr(a, enabled)
        @JavascriptInterface fun syncAfrPending() = top.rootu.lampa.player.PlayerSettingsStore.syncAfr(a)
        @JavascriptInterface fun tunneling(): Boolean = a.getSharedPreferences("home_player", Context.MODE_PRIVATE).getBoolean("tunnel", false)
        @JavascriptInterface fun setTunneling(enabled: Boolean) { a.getSharedPreferences("home_player", Context.MODE_PRIVATE).edit().putBoolean("tunnel", enabled).apply() }

        // диагностический журнал оболочки (тот же буфер, что у плеера и страницы Lampa)
        @JavascriptInterface fun dlog(lvl: String, code: String, key: String, x: String) {
            try { DLog.init(a); DLog.setBase(a.appUrl); DLog.log(lvl, code, key, x) } catch (_: Exception) {}
        }

        @JavascriptInterface fun setServer(url: String) { val u = url.trim().trimEnd('/'); if (u != a.appUrl) top.rootu.lampa.ProfileRuntime.resetServer(); a.appUrl = u; a.mcServerChanged(u) }

        // постоянный идентификатор этого устройства для записи на сервере
        @JavascriptInterface fun deviceId(): String = this@ShellHost.deviceId()

        @JavascriptInterface fun shellAck(attempt: String, alive: Boolean) {
            if (attempt != wakeAttempt || wakeAckSent) return
            wakeAckSent = true
            val ms = (android.os.SystemClock.elapsedRealtime() - wakeReloadAt).coerceIn(0, 60_000)
            WakeTrace.mark("ack", ms, if (alive) 1 else 0)
        }

        @JavascriptInterface fun deviceName(): String = Build.MODEL ?: "Android"

        // То, что watch.kino кладёт в профиль: модель, выпуск Android, Build ID и ANDROID_ID.
        @JavascriptInterface fun deviceFacts(): String {
            val id = Settings.Secure.getString(a.contentResolver, Settings.Secure.ANDROID_ID) ?: ""
            val model = (Build.MODEL ?: "").replace("\n", "").replace("\r", "").replace("\u00a0", "")
            return JSONObject()
                .put("model", model)
                .put("release", Build.VERSION.RELEASE ?: "")
                .put("build", Build.ID ?: "")
                .put("android_id", id.uppercase())
                .toString()
        }

        // Префиксы /24 всех текущих IPv4, не только активной сети: на первом запуске activeNetwork часто ещё пуст.
        private fun lanPrefixes(): LinkedHashSet<String> {
            val prefixes = LinkedHashSet<String>()
            try {
                val cm = a.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
                val nets = LinkedHashSet<android.net.Network>()
                cm.activeNetwork?.let { nets.add(it) }
                cm.allNetworks?.forEach { nets.add(it) }
                for (n in nets) {
                    cm.getLinkProperties(n)?.linkAddresses?.forEach { la ->
                        val ad = la.address
                        if (ad is Inet4Address && !ad.isLoopbackAddress && !ad.isLinkLocalAddress) {
                            val host = ad.hostAddress ?: return@forEach
                            prefixes.add(host.substringBeforeLast('.'))
                        }
                    }
                }
            } catch (_: Exception) {}
            return prefixes
        }

        // Поиск сервера: адрес из подсказки, затем все адреса своей подсети /24 по порту 9118. Находки приходят по одной.
        // На первой установке сеть часто поднимается на пару секунд позже экрана — без ожидания список адресов пуст и поиск сразу «ничего не нашёл».
        @JavascriptInterface fun discover(hintsJson: String) {
            pool.execute {
                val found = HashSet<String>()
                val hosts = LinkedHashSet<String>()
                try { JSONArray(hintsJson).let { arr -> for (i in 0 until arr.length()) hosts.add(arr.getString(i)) } } catch (_: Exception) {}
                var prefixes = lanPrefixes()
                var waited = 0
                while (prefixes.isEmpty() && waited < 8) {
                    try { Thread.sleep(1000) } catch (_: Exception) {}
                    waited++
                    prefixes = lanPrefixes()
                }
                for (p in prefixes) for (i in 1..254) hosts.add("http://$p.$i:9118")
                val total = hosts.size
                val latch = java.util.concurrent.CountDownLatch(total)
                for (h in hosts) try { pool.execute {
                    try {
                        val base = if (h.startsWith("http")) h else "http://$h"
                        val c = URL("$base/home/whoami").openConnection() as HttpURLConnection
                        try {
                            c.connectTimeout = 800; c.readTimeout = 1200
                            c.setRequestProperty("Accept", "application/json")
                            if (c.responseCode == 200) {
                                val o = JSONObject(c.inputStream.bufferedReader().use { it.readText() })
                                if (o.optString("app") == "lampa-home" && found.add(o.optString("id"))) {
                                    o.put("url", base)
                                    js("window.__mc && window.__mc.onFound(${o})")
                                }
                            }
                        } finally { c.disconnect() }
                    } catch (_: Exception) {
                    } finally { latch.countDown() }
                } } catch (_: java.util.concurrent.RejectedExecutionException) { latch.countDown() }
                try { latch.await(40, java.util.concurrent.TimeUnit.SECONDS) } catch (_: Exception) {}
                js("window.__mc && window.__mc.onScanDone(${found.size})")
            }
        }

        // Список приложений: [{p: пакет, l: название}]
        @JavascriptInterface fun apps(): String = appsWithPins("[]")

        @JavascriptInterface fun appsWithPins(pins: String): String {
            return try {
                val pm = a.packageManager
                val out = JSONArray()
                val seen = HashSet<String>()
                fun add(cat: String) {
                    val i = Intent(Intent.ACTION_MAIN).addCategory(cat)
                    for (ri in pm.queryIntentActivities(i, 0)) {
                        try {
                            val p = ri.activityInfo.packageName
                            if (p == a.packageName || !seen.add(p)) continue
                            out.put(JSONObject().put("p", p).put("l", ri.loadLabel(pm).toString()))
                        } catch (_: Exception) {}
                    }
                }
                add(Intent.CATEGORY_LEANBACK_LAUNCHER)
                add(Intent.CATEGORY_LAUNCHER)
                // A package can resolve individually before it appears in the bulk list.
                val requested = JSONArray(pins)
                for (i in 0 until minOf(requested.length(), 100)) {
                    val pkg = requested.optString(i)
                    if (pkg.isBlank() || pkg == a.packageName || pkg in seen) continue
                    try {
                        if (pm.getLeanbackLaunchIntentForPackage(pkg) == null && pm.getLaunchIntentForPackage(pkg) == null) continue
                        val label = pm.getApplicationLabel(pm.getApplicationInfo(pkg, 0)).toString()
                        if (seen.add(pkg)) out.put(JSONObject().put("p", pkg).put("l", label))
                    } catch (_: Exception) {}
                }
                out.toString()
            } catch (_: Exception) { "[]" }
        }

        // Иконка приложения: PNG 96 пикселей в base64 (с кэшем)
        @JavascriptInterface fun icon(pkg: String): String {
            iconCache.get(pkg)?.let { return it }
            return try {
                val d = a.packageManager.getApplicationIcon(pkg)
                val bmp = Bitmap.createBitmap(96, 96, Bitmap.Config.ARGB_8888)
                val cv = Canvas(bmp)
                if (d is BitmapDrawable && d.bitmap != null) cv.drawBitmap(Bitmap.createScaledBitmap(d.bitmap, 96, 96, true), 0f, 0f, null)
                else { d.setBounds(0, 0, 96, 96); d.draw(cv) }
                val bo = ByteArrayOutputStream()
                bmp.compress(Bitmap.CompressFormat.PNG, 100, bo)
                val s = Base64.encodeToString(bo.toByteArray(), Base64.NO_WRAP)
                iconCache.put(pkg, s); s
            } catch (_: Exception) { "" }
        }

        @JavascriptInterface fun launch(pkg: String) {
            a.runOnUiThread {
                val i = a.packageManager.getLeanbackLaunchIntentForPackage(pkg) ?: a.packageManager.getLaunchIntentForPackage(pkg)
                if (i != null) try { a.startActivity(i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) {}
            }
        }

        // «ТВ»: тот же вход, что у автоматизации (TvLaunchActivity включает эфир на последнем канале)
        @JavascriptInterface fun tv() {
            WakeTrace.mark("tv")
            a.runOnUiThread { try { a.startActivity(Intent("app.lampac.home.action.TV").setPackage(a.packageName)) } catch (_: Exception) {} }
        }

        @JavascriptInterface fun drcMode(): Int =
            a.getSharedPreferences("home_player", Context.MODE_PRIVATE).getInt("drc", 0).coerceIn(0, 2)

        @JavascriptInterface fun audioPassthrough(): Boolean =
            a.getSharedPreferences("home_player", Context.MODE_PRIVATE).getBoolean("audio_passthrough", false)

        @JavascriptInterface fun setAudioPassthrough(enabled: Boolean) {
            a.getSharedPreferences("home_player", Context.MODE_PRIVATE).edit().putBoolean("audio_passthrough", enabled).apply()
        }

        @JavascriptInterface fun setDrcMode(mode: Int): Int {
            val value = mode.coerceIn(0, 2)
            a.getSharedPreferences("home_player", Context.MODE_PRIVATE).edit().putInt("drc", value).apply()
            return value
        }

        @JavascriptInterface fun settings() {
            a.runOnUiThread { try { a.startActivity(Intent(Settings.ACTION_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) {} }
        }

        // Прогрев больше не нужен: Lampa грузится в этом же окне под оболочкой
        @JavascriptInterface fun warm() {}

        // Открыть Lampa. cmd: {} — главная, {id,media,source} — карточка, {q:"текст"} — поиск, {js:"функция", arg:"аргументы"} — вызвать функцию страницы
        @JavascriptInterface fun lampa(cmd: String) {
            a.runOnUiThread {
                val o = try { JSONObject(cmd) } catch (_: Exception) { JSONObject() }
                top.rootu.lampa.TvLaunch.channel = -1   // «Lampa», карточка и поиск не включают эфир: ждущая команда ТВ сбрасывается
                val i = Intent(a, MainActivity::class.java)
                if (o.has("id")) {
                    i.putExtra("id", o.optString("id")); i.putExtra("media", o.optString("media", "movie")); i.putExtra("source", o.optString("source", "tmdb"))
                    // карточка открыта из оболочки: «Назад» вернёт на неё
                    if (!o.has("js")) { i.putExtra("mc_js", "(function(){window.__mc_ret=1})"); i.putExtra("mc_arg", "") }
                }
                if (o.has("q")) i.putExtra(android.app.SearchManager.QUERY, o.optString("q"))
                if (o.has("js")) { i.putExtra("mc_js", o.optString("js")); i.putExtra("mc_arg", o.optString("arg", "")) }
                // запуск ролика/плеера: оболочка остаётся на экране, пока не откроется плеер, и возвращается после него
                if (o.optBoolean("keep")) {MainActivity.mcReturnToShell = true;i.putExtra("mc_keep_shell",true)}
                else if(o.has("id")||o.has("q")||o.has("js"))i.putExtra("mc_hold_shell",true)
                else hide()
                a.mcOpen(i)
            }
        }

        @JavascriptInterface fun vimuProgressEnabled(): Boolean =
            top.rootu.lampa.player.ViMuSessionReader.enabled(a)

        @JavascriptInterface fun vimuProgressRequested(): Boolean =
            top.rootu.lampa.player.ViMuSessionReader.requested(a)

        @JavascriptInterface fun hasVimuProgressAccess(): Boolean =
            top.rootu.lampa.player.ViMuSessionReader.hasAccess(a)

        @JavascriptInterface fun setVimuProgress(enabled: Boolean) =
            top.rootu.lampa.player.ViMuSessionReader.setRequested(a, enabled)

        @JavascriptInterface fun takeVimuAccessPrompt(): Boolean =
            top.rootu.lampa.player.ViMuSessionReader.takeAccessPrompt(a)

        @JavascriptInterface fun vimuProgressSettings() {
            a.runOnUiThread {
                val component = top.rootu.lampa.player.ViMuSessionReader.listenerComponent(a).flattenToString()
                val intents = mutableListOf<Intent>()
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    intents.add(Intent(Settings.ACTION_NOTIFICATION_LISTENER_DETAIL_SETTINGS)
                        .putExtra(Settings.EXTRA_NOTIFICATION_LISTENER_COMPONENT_NAME, component))
                }
                intents.add(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS))
                for (intent in intents) {
                    try {
                        a.startActivity(intent)
                        return@runOnUiThread
                    } catch (_: android.content.ActivityNotFoundException) {
                        // Some Android TV firmware versions ship neither Settings activity.
                    } catch (_: SecurityException) {
                        // Try the list if the details screen is private.
                    }
                }
                val shellComponent = component.replace("$", "\\$")
                val command = "adb shell 'cmd notification allow_listener $shellComponent 0'"
                js("window.__mc && window.__mc.vimuAccessUnavailable(${JSONObject.quote(command)})")
            }
        }

        @JavascriptInterface fun retryServerConnection() {
            a.runOnUiThread { beginReconnect(null) }
        }

        @JavascriptInterface fun openNetworkSettings() {
            a.runOnUiThread {
                try { a.startActivity(Intent(Settings.ACTION_WIFI_SETTINGS)) }
                catch (_: android.content.ActivityNotFoundException) { settings() }
            }
        }

        @JavascriptInterface fun shieldEthernetSupported() = EthernetRecovery.autoSupported(a)
        @JavascriptInterface fun shieldEthernetGranted() = EthernetRecovery.granted(a)
        @JavascriptInterface fun shieldEthernetRequested() = EthernetRecovery.requested(a)
        @JavascriptInterface fun setShieldEthernetRecovery(enabled: Boolean) = EthernetRecovery.setRequested(a, enabled)
        @JavascriptInterface fun takeEthernetPrompt() = EthernetRecovery.takePermissionPrompt(a)
        @JavascriptInterface fun ethernetSettingsInfo() = EthernetRecovery.describe(a)
        @JavascriptInterface fun canTestEthernet() = EthernetRecovery.supported(a) && EthernetRecovery.granted(a)

        @JavascriptInterface fun testEthernet() {
            a.runOnUiThread {
                if (!shown || destroyed || reconnect?.running == true) return@runOnUiThread
                val issue = when {
                    !EthernetRecovery.supported(a) -> "Переключение Ethernet: прошивка не поддерживается"
                    !EthernetRecovery.granted(a) -> "Переключение Ethernet: нужен доступ через ADB"
                    !EthernetRecovery.ready(a, manual = true) -> "Для проверки сначала включите Ethernet в Android"
                    else -> null
                }
                if (issue == null) beginReconnect(null, test = true)
                else top.rootu.lampa.App.toast(issue, true)
            }
        }

        // Пересоздаёт окно лаунчера и оба WebView, сохраняя настройки и прогресс.
        @JavascriptInterface fun restartLampa() {
            a.runOnUiThread {
                if (destroyed) return@runOnUiThread
                val now = android.os.SystemClock.elapsedRealtime()
                if (lastRestartAt != 0L && now - lastRestartAt < 2_000L) return@runOnUiThread
                lastRestartAt = now
                a.mcBeginDocument()
                // пересозданное окно стартует с главной оболочки, а не с последней команды Lampa
                try { a.intent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME); a.recreate() } catch (_: Exception) {}
            }
        }

        @JavascriptInterface fun reloadLampa() { a.mcReloadUnderShell() }
        @JavascriptInterface fun cancelNavigation(){a.runOnUiThread{a.mcCancelNavigation()}}

        // Голосовой поиск: системное окно распознавания, результат придёт в window.__mc.onVoice(текст)
        @JavascriptInterface fun voice() {
            a.runOnUiThread {
                try {
                    val i = Intent(android.speech.RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
                        .putExtra(android.speech.RecognizerIntent.EXTRA_LANGUAGE_MODEL, android.speech.RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
                        .putExtra(android.speech.RecognizerIntent.EXTRA_LANGUAGE, "ru-RU")
                        .putExtra(android.speech.RecognizerIntent.EXTRA_PROMPT, "Что искать?")
                    a.startActivityForResult(i, 7701)
                } catch (_: Exception) { js("window.__mc && window.__mc.onVoice && window.__mc.onVoice('')") }
            }
        }

        // Lampa загружена и готова принять команду (карточка откроется без заставки)
        @JavascriptInterface fun lampaReady(): Boolean = MainActivity.mcReady

        @JavascriptInterface fun log(msg: String) { android.util.Log.i("MediaCenter", msg) }
    }
}
