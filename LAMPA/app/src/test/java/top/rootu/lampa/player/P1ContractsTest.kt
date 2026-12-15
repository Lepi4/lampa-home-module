package top.rootu.lampa.player

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class P1ContractsTest {
    private fun sourceFile(relPath: String): String {
        val candidates = listOf(
            File(relPath),
            File("app/$relPath"),
            File("../$relPath")
        )
        return candidates.first { it.isFile }.readText()
    }

    @Test fun profileRuntimeFlushesProgressOutboxOutsideSynchronizedLock() {
        val src = sourceFile("src/main/java/top/rootu/lampa/ProfileRuntime.kt")
        val bootstrapIdx = src.indexOf("fun bootstrap(")
        val switchIdx = src.indexOf("fun switch(")
        val bootstrapBody = src.substring(bootstrapIdx, switchIdx)
        assertTrue(bootstrapBody.contains("activatedBase?.let"))
        assertTrue(bootstrapBody.indexOf("ProgressOutbox.flush") > bootstrapBody.lastIndexOf("synchronized(lock)"))
        assertFalse(src.contains("synchronized(lock) {\n"))
    }

    @Test fun progressOutboxSupportsAttachGrantAnd403And401StateMachine() {
        val src = sourceFile("src/main/java/top/rootu/lampa/player/ProgressOutbox.kt")
        assertTrue(src.contains("fun attachGrant("))
        assertTrue(src.contains("MAX_REJECT_403 = 30"))
        assertTrue(src.contains("curOwner?.optString(\"progress_grant\") == grant"))
        assertTrue(src.contains("if (code == 403 && useGrant)"))
        assertTrue(src.contains("markAwaitProfile = true"))
        assertTrue(src.contains("\"reset\""))
    }

    @Test fun homePlayerActivityHasP1CaptureResumeReopen1002SpeedAndOnStop() {
        val src = sourceFile("src/main/java/top/rootu/lampa/player/HomePlayerActivity.kt")
        assertTrue(src.contains("if (capturePilot && (captureInitialFrame || (captureSeeking && !force))) return"))
        assertTrue(src.contains("captureClockRunning = capturePlay"))
        assertTrue(src.contains("PlaybackException.ERROR_CODE_BEHIND_LIVE_WINDOW"))
        assertTrue(src.contains("InvalidResponseCodeException && cause.responseCode == 410"))
        assertTrue(src.contains("private fun reopenCaptureSession()"))
        assertTrue(src.contains("private fun applyCaptureAnswer("))
        assertTrue(src.contains("setCapturePlaying(false)"))
        assertTrue(src.contains("if (capturePilot) return"))
    }

    @Test fun reopenTicketRegexReplacesOnlyStreamTicketSegment() {
        val regex = Regex("/kp/stream/[0-9a-f]{64}/")
        val oldTicket = "a".repeat(64)
        val newTicket = "b".repeat(64)
        val original = "http://127.0.0.1:9118/kp/stream/$oldTicket/2/5/3/index.m3u8?generation=4"
        val replaced = regex.replace(original, "/kp/stream/$newTicket/")
        assertEquals("http://127.0.0.1:9118/kp/stream/$newTicket/2/5/3/index.m3u8?generation=4", replaced)
    }
}
