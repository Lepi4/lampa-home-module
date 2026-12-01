package top.rootu.lampa.player

import android.app.NotificationManager
import android.content.ComponentName
import android.content.Context
import android.media.MediaMetadata
import android.media.session.MediaSessionManager
import android.media.session.PlaybackState
import android.os.Build
import android.service.notification.NotificationListenerService
import top.rootu.lampa.BuildConfig

/** Uses Android's opt-in permission to read the media session. Notification contents are unused. */
internal class ViMuSessionReader(private val context: Context) {
    class Listener : NotificationListenerService()

    data class Sample(val title: String, val url: String?, val position: Int, val duration: Int, val elapsed: Long)

    fun read(packageName: String, after: Long): Sample? {
        val manager = context.getSystemService(Context.MEDIA_SESSION_SERVICE) as MediaSessionManager
        val component = listenerComponent(context)
        return try {
            manager.getActiveSessions(component).filter { it.packageName == packageName }.mapNotNull { controller ->
                val state = controller.playbackState ?: return@mapNotNull null
                val meta = controller.metadata ?: return@mapNotNull null
                if (state.state != PlaybackState.STATE_PLAYING && state.state != PlaybackState.STATE_PAUSED)
                    return@mapNotNull null
                if (state.lastPositionUpdateTime < after || state.position !in 1..Int.MAX_VALUE.toLong())
                    return@mapNotNull null
                val duration = meta.getLong(MediaMetadata.METADATA_KEY_DURATION)
                    .takeIf { it in 1..Int.MAX_VALUE.toLong() }?.toInt() ?: 0
                Sample(meta.getString(MediaMetadata.METADATA_KEY_TITLE).orEmpty(),
                    meta.getString(MediaMetadata.METADATA_KEY_MEDIA_URI), state.position.toInt(), duration,
                    state.lastPositionUpdateTime)
            }.maxByOrNull { it.elapsed }
        } catch (_: SecurityException) { null }
    }

    companion object {
        private const val DISABLED_FOR_INSTALL = "disabled_for_install"
        private const val PROMPTED_FOR_INSTALL = "prompted_for_install"
        private val packages = listOf("net.gtvbox.videoplayer", "net.gtvbox.vimuhd", "net.gtvbox.vimu")
        fun listenerComponent(context: Context) = ComponentName(context, Listener::class.java)

        private fun preferences(context: Context) =
            context.getSharedPreferences("vimu_progress", Context.MODE_PRIVATE)

        private fun installation(context: Context): Long {
            @Suppress("DEPRECATION")
            val updated = try { context.packageManager.getPackageInfo(context.packageName, 0).lastUpdateTime }
            catch (_: android.content.pm.PackageManager.NameNotFoundException) { 0L }
            return updated.takeIf { it > 0L } ?: BuildConfig.VERSION_CODE.toLong()
        }

        fun requested(context: Context): Boolean =
            preferences(context).getLong(DISABLED_FOR_INSTALL, 0L) != installation(context)

        fun setRequested(context: Context, enabled: Boolean) {
            val editor = preferences(context).edit()
            if (enabled) editor.remove(DISABLED_FOR_INSTALL)
            else editor.putLong(DISABLED_FOR_INSTALL, installation(context))
            editor.apply()
        }

        fun hasAccess(context: Context): Boolean {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O_MR1) return false
            val manager = context.getSystemService(NotificationManager::class.java)
            return manager?.isNotificationListenerAccessGranted(listenerComponent(context)) == true
        }

        fun enabled(context: Context): Boolean = requested(context) && hasAccess(context)

        fun takeAccessPrompt(context: Context): Boolean {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O_MR1 || !requested(context) || hasAccess(context)) return false
            val preferences = preferences(context)
            val installation = installation(context)
            if (preferences.getLong(PROMPTED_FOR_INSTALL, 0L) == installation) return false
            @Suppress("DEPRECATION")
            val installed = packages.any {
                try { context.packageManager.getPackageInfo(it, 0); true }
                catch (_: android.content.pm.PackageManager.NameNotFoundException) { false }
            }
            if (!installed) return false
            preferences.edit().putLong(PROMPTED_FOR_INSTALL, installation).apply()
            return true
        }
    }
}
