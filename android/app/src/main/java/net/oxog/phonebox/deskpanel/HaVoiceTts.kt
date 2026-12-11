package net.oxog.phonebox.deskpanel

import android.content.Context
import android.os.Handler
import android.os.Looper
import android.speech.tts.TextToSpeech
import android.speech.tts.UtteranceProgressListener
import java.util.Locale

/** Native Android TTS for the optional Home Assistant voice widget response. */
class HaVoiceTts(private val context: Context, private val speechChanged: (Boolean) -> Unit) {
    private val main = Handler(Looper.getMainLooper())
    @Volatile private var tts: TextToSpeech? = null
    @Volatile private var initialized = false
    @Volatile private var utteranceGeneration = 0L
    private var pendingText: String? = null
    private var pendingLang: String? = null

    fun speak(text: String, lang: String): Boolean {
        val clean = text.trim().take(MAX_CHARS)
        if (clean.isEmpty()) return false
        main.post {
            val generation = ++utteranceGeneration
            pendingText = clean
            pendingLang = lang.take(20)
            val engine = tts
            if (initialized && engine != null) ready(engine, generation)
            else if (engine == null) {
                tts = TextToSpeech(context) { status ->
                    main.post {
                        val created = tts
                        if (status == TextToSpeech.SUCCESS) {
                            initialized = true
                            if (created != null) {
                                val generation = utteranceGeneration
                                ready(created, generation)
                            }
                        } else {
                            created?.shutdown()
                            if (tts === created) tts = null
                            initialized = false
                            pendingText = null
                            pendingLang = null
                            val generation = utteranceGeneration
                            main.post { if (utteranceGeneration == generation) speechChanged(false) }
                        }
                    }
                }
            }
        }
        return true
    }

    fun stop() = main.post {
        utteranceGeneration++
        tts?.stop()
        pendingText = null
        pendingLang = null
        speechChanged(false)
    }

    fun destroy() {
        main.post {
            utteranceGeneration++
            tts?.stop()
            tts?.shutdown()
            tts = null
            initialized = false
            pendingText = null
            pendingLang = null
        }
    }

    private fun ready(engine: TextToSpeech, generation: Long) {
        val text = pendingText ?: return
        val lang = pendingLang?.trim().orEmpty()
        pendingText = null
        pendingLang = null
        val requested = if (lang.isNotEmpty()) Locale.forLanguageTag(lang) else null
        val fallback = Locale.getDefault()
        val selected = if (requested != null && engine.isLanguageAvailable(requested) >= 0) requested else fallback
        var languageResult = engine.setLanguage(selected)
        if (languageResult < 0 && selected != fallback) {
            languageResult = engine.setLanguage(fallback)
        }
        if (languageResult < 0) {
            main.post { if (utteranceGeneration == generation) speechChanged(false) }
            return
        }
        val utteranceId = "phonebox-ha-voice-$generation"
        val expectedUtteranceId = utteranceId
        engine.setOnUtteranceProgressListener(object : UtteranceProgressListener() {
            override fun onStart(utteranceId: String?) {
                main.post { if (utteranceGeneration == generation && utteranceId == expectedUtteranceId) speechChanged(true) }
            }
            override fun onDone(utteranceId: String?) {
                main.post { if (utteranceGeneration == generation && utteranceId == expectedUtteranceId) speechChanged(false) }
            }
            override fun onError(utteranceId: String?) {
                main.post { if (utteranceGeneration == generation && utteranceId == expectedUtteranceId) speechChanged(false) }
            }
        })
        if (utteranceGeneration == generation) {
            speechChanged(true)
            if (engine.speak(text, TextToSpeech.QUEUE_FLUSH, null, utteranceId) != TextToSpeech.SUCCESS) {
                speechChanged(false)
            }
        }
    }

    companion object {
        private const val MAX_CHARS = 4000
    }
}
