package net.oxog.phonebox.deskpanel

import org.json.JSONObject

object HaVoiceRequest {
    const val MAX_REQUEST_ID = 1_000_000_000

    fun accepted(requestId: Int, pathAndQuery: String, body: String, timeout: Int): Boolean =
        requestId in 1..MAX_REQUEST_ID &&
            pathAndQuery.startsWith("/api/conversation/process?") &&
            body.length <= 4096 &&
            timeout in 4000..40000

    fun resultScript(requestId: Int, status: Int, body: String): String =
        "window.onHaVoiceResult && window.onHaVoiceResult(" +
            JSONObject()
                .put("requestId", requestId)
                .put("status", status)
                .put("body", body)
                .toString() +
            ")"
}
