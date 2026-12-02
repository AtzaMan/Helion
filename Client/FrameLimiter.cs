using System;
using System.Diagnostics;
using System.Threading;

namespace Helion.Client;

public sealed class FrameLimiter : IDisposable
{
    // Pure spin-wait for <= 9 ms covers all >= 112 Hz displays (120/144/165/240/360 Hz) without
    // yielding to the OS scheduler. For lower FPS caps (e.g. 60 Hz), wait with a Windows high-resolution
    // waitable timer (~0.5 ms accuracy) down to a 2.5 ms spin tail, avoiding Thread.Sleep's 15-32+ ms stalls.
    private const double PureSpinThresholdMs = 9.0;
    private const double HighResSpinTailMs = 2.5;

    private readonly Stopwatch m_stopwatch = Stopwatch.StartNew();
    private nint m_highResTimer;
    private double m_drift;

    public FrameLimiter()
    {
        if (OperatingSystem.IsWindows())
            m_highResTimer = WinNative.CreateHighResolutionWaitableTimer();
    }

    public void Limit(int targetFps)
    {
        if (targetFps > 0)
        {
            var target = 1000.0 / targetFps;
            var driftTarget = Math.Max(target - m_drift, 0);
            m_drift = 0;

            if (m_highResTimer != 0)
            {
                var remaining = driftTarget - m_stopwatch.Elapsed.TotalMilliseconds;
                if (remaining > PureSpinThresholdMs)
                    WinNative.WaitHighResolutionTimer(m_highResTimer, remaining - HighResSpinTailMs);
            }

            while (true)
            {
                var elapsed = m_stopwatch.Elapsed.TotalMilliseconds;
                if (elapsed >= driftTarget)
                {
                    m_drift = Math.Clamp(elapsed - driftTarget, 0, target);
                    break;
                }

                var sleepTime = driftTarget - elapsed;
                if (sleepTime <= 0)
                    break;

                if (m_highResTimer == 0 && sleepTime > PureSpinThresholdMs)
                    Thread.Sleep(1);
                else
                    Thread.SpinWait(20);
            }
        }

        m_stopwatch.Restart();
    }

    public void Dispose()
    {
        if (m_highResTimer != 0)
        {
            WinNative.CloseWinHandle(m_highResTimer);
            m_highResTimer = 0;
        }
    }
}
