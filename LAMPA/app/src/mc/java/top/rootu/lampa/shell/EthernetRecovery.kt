package top.rootu.lampa.shell

import android.app.AlarmManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.SystemClock
import android.provider.Settings

/** The two Android 11 TV Settings implementations write different Global settings. */
internal object EthernetRecovery {
    private const val RESTORE = "restore_pending"
    private val lock = Any()

    private fun prefs(context: Context) = context.getSharedPreferences("ethernet_recovery", Context.MODE_PRIVATE)
    private fun setting(context: Context, key: String) = Settings.Global.getInt(context.contentResolver, key, -1)
    private fun key(context: Context): String? {
        if (Build.VERSION.SDK_INT != Build.VERSION_CODES.R) return null
        val name = when {
            Build.MANUFACTURER.equals("NVIDIA", true) && Build.MODEL.contains("SHIELD", true) -> "ethernet_enabled"
            Build.MANUFACTURER.equals("TOX3", true) && Build.MODEL == "TOX3_Plus" -> "ethernet_on"
            else -> return null
        }
        return name.takeIf { setting(context, it) in 0..1 }
    }

    fun supported(context: Context): Boolean = key(context) != null
    fun autoSupported(context: Context): Boolean = key(context) == "ethernet_enabled"

    fun describe(context: Context): String {
        val known = key(context)
        val flags = listOf("ethernet_on", "ethernet_enabled").mapNotNull { name ->
            Settings.Global.getString(context.contentResolver, name)?.let { "$name=$it" }
        }
        val detected = flags.joinToString(" · ").ifEmpty { "Настройки Ethernet не обнаружены" }
        return if (known == null) "$detected · управление не подтверждено" else "$detected · выбран $known"
    }

    fun granted(context: Context): Boolean =
        context.checkSelfPermission(android.Manifest.permission.WRITE_SECURE_SETTINGS) == PackageManager.PERMISSION_GRANTED

    fun requested(context: Context): Boolean = prefs(context).getBoolean("enabled", false)

    fun setRequested(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean("enabled", enabled).apply()
    }

    @Suppress("DEPRECATION")
    fun takePermissionPrompt(context: Context): Boolean {
        if (!supported(context) || granted(context)) return false
        val install = context.packageManager.getPackageInfo(context.packageName, 0).lastUpdateTime
        val prefs = prefs(context)
        if (prefs.getLong("prompted_install", Long.MIN_VALUE) == install) return false
        prefs.edit().putLong("prompted_install", install).apply()
        return true
    }

    fun ready(context: Context, manual: Boolean = false): Boolean {
        val key = key(context) ?: return false
        return (manual || (key == "ethernet_enabled" && requested(context))) &&
            granted(context) && setting(context, key) == 1
    }

    fun restart(context: Context, manual: Boolean = false): Boolean = synchronized(lock) {
        val prefs = prefs(context)
        val key = key(context) ?: return@synchronized false
        if (!ready(context, manual) || prefs.contains(RESTORE)) return@synchronized false
        val alarm = context.getSystemService(AlarmManager::class.java) ?: return@synchronized false
        if (!prefs.edit().putString(RESTORE, key).commit()) return@synchronized false
        val switchedOff = try {
            // Schedule restoration before switching off. It survives an ordinary process kill.
            alarm.setExact(AlarmManager.ELAPSED_REALTIME_WAKEUP, SystemClock.elapsedRealtime() + 6_000L, restoreIntent(context))
            Settings.Global.putInt(context.contentResolver, key, 0).also { if (it) SystemClock.sleep(1200L) }
        } catch (_: RuntimeException) { false }
        // The worker never depends on a working network or a foreground Activity to turn Ethernet back on.
        restoreLocked(context) && switchedOff
    }

    fun restorePending(context: Context) = synchronized(lock) { restoreLocked(context) }

    private fun restoreLocked(context: Context): Boolean {
        val prefs = prefs(context)
        val pending = prefs.getString(RESTORE, null) ?: return true
        if (key(context) != pending) return false
        return try {
            if (setting(context, pending) != 1 &&
                (!granted(context) || !Settings.Global.putInt(context.contentResolver, pending, 1)))
                return false
            if (!prefs.edit().remove(RESTORE).commit()) return false
            context.getSystemService(AlarmManager::class.java)?.cancel(restoreIntent(context))
            true
        } catch (_: RuntimeException) { false }
    }

    private fun restoreIntent(context: Context): PendingIntent = PendingIntent.getBroadcast(
        context, 16, Intent(context, EthernetRestoreReceiver::class.java),
        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
    )
}

class EthernetRestoreReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        EthernetRecovery.restorePending(context)
    }
}
