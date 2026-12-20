package org.sharpite.nativeplugin

import android.os.Handler
import android.os.Looper

class PluginFixture {
    private val callbacks = Handler(Looper.getMainLooper())

    // Match the Java ABI and dispatch completions from Android's main looper.
    fun calculate(value: Int, completion: Completion) {
        callbacks.post { completion.onCompleted("kotlin:${value * 2}") }
    }

    fun scheduleNotice(completion: Completion) {
        callbacks.postDelayed({ completion.onCompleted("kotlin:plugin-signal") }, 50)
    }

    fun stop() {
        callbacks.removeCallbacksAndMessages(null)
    }
}
