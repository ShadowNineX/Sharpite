package org.sharpite.nativeplugin;

import android.os.Handler;
import android.os.Looper;

public final class PluginFixture {
    private final Handler callbacks = new Handler(Looper.getMainLooper());

    // The managed caller can enqueue work from any thread. Android invokes Completion on its main looper.
    public void calculate(int value, Completion completion) {
        callbacks.post(() -> completion.onCompleted("java:" + value * 2));
    }

    public void scheduleNotice(Completion completion) {
        callbacks.postDelayed(() -> completion.onCompleted("java:plugin-signal"), 50);
    }

    public void stop() {
        callbacks.removeCallbacksAndMessages(null);
    }
}
