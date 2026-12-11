package net.oxog.phonebox.deskpanel

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class HaVoiceRequestTest {
    @Test
    fun onlyTheConversationRouteAndValidRequestIdsAreAccepted() {
        assertTrue(HaVoiceRequest.accepted(1, "/api/conversation/process?widget=home%2Fvoice", "{\"text\":\"hello\"}", 40000))
        assertFalse(HaVoiceRequest.accepted(0, "/api/conversation/process?widget=home%2Fvoice", "{\"text\":\"hello\"}", 40000))
        assertFalse(HaVoiceRequest.accepted(1, "/api/state", "{\"text\":\"hello\"}", 40000))
        assertFalse(HaVoiceRequest.accepted(1, "/api/conversation/process?widget=home%2Fvoice", "{\"text\":\"hello\"}", 1000))
    }

    @Test
    fun theCallbackCarriesOneRequestIdAndEscapesItsBody() {
        val script = HaVoiceRequest.resultScript(7, 200, "{\"reply\":\"say \\\"hello\\\"\"}")
        assertTrue(script.contains("\"requestId\":7"))
        assertTrue(script.contains("\"status\":200"))
        assertTrue(script.contains("\"body\""))
        assertTrue(script.contains("hello"))
    }
}
