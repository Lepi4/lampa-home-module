package top.rootu.lampa.player

import android.content.Intent

/** Result of the documented ViMu activity contract, in milliseconds. */
internal data class ViMuResult(val url: String?, val position: Int, val duration: Int, val completed: Boolean) {
    companion object {
        fun parse(intent: Intent, code: Int): ViMuResult? {
            if (code !in -1..3) return null
            @Suppress("DEPRECATION")
            fun milliseconds(key: String) = (intent.extras?.get(key) as? Number)?.toLong()
                ?.takeIf { it in 1..Int.MAX_VALUE.toLong() }?.toInt() ?: 0
            val position = milliseconds("position")
            val duration = milliseconds("duration")
            if (code == 3 && position == 0) return null // Start notification
            if (code != 1 && position == 0) return null // Aborted before playback, or no timing data
            val url = intent.getStringExtra("url")?.takeIf { it.isNotBlank() }
                ?: intent.data?.toString()?.takeIf { it.isNotBlank() }
            return ViMuResult(url, position, duration, code == 1)
        }
    }
}
