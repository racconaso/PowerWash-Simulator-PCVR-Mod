namespace PowerWashVR;

// Troubleshooting detail in the log: off unless DetailedLog is set in the
// mod's preferences.
internal static class Diag
{
    internal static bool Verbose;

    // While VR is starting: each step of the frame is logged the first few
    // times, so a native crash shows where it happened (the last step logged).
    internal static MelonLoader.MelonLogger.Instance? Log;
    internal static bool Tracing;
    private static readonly Dictionary<string, int> seen = new();
    private static int total;

    internal static bool Step2(string name)
    {
        Step(name);
        return true;
    }

    // Every step is logged for this many frames after VR starts.
    internal static int FullUntilFrame = -1;
    private static float nextBeat;

    // Once a second: the game is still alive (a crash between two beats
    // happened in that second).
    internal static void Heartbeat(string state)
    {
        if (!Tracing || Log is null || UnityEngine.Time.unscaledTime < nextBeat)
            return;
        nextBeat = UnityEngine.Time.unscaledTime + 1f;
        Log.Msg($"alive: frame {UnityEngine.Time.frameCount}, state {state}");
    }

    // Every step, written straight to disk (UserData/PowerWashVR/last-steps.txt)
    // until VR has run a while: after a native crash its last lines show
    // where the game was. Rewritten each start.
    // Only the game's start-up is traced unless VR starts: a player without
    // a headset kept writing (and flushing) every step of every frame for the
    // whole session, which took a modded flat player from 60 to 20 fps once
    // a VR player joined (2026-11-30).
    internal static int TraceUntilFrame = 3000;

    internal static void KeepTracing(int untilFrame)
    {
        Tracing = true;
        if (untilFrame > TraceUntilFrame)
            TraceUntilFrame = untilFrame;
    }
    private static System.IO.StreamWriter? trace;
    private static int traceLines;

    internal static void Trace(string name)
    {
        if (!Tracing)
            return;
        try
        {
            var frame = UnityEngine.Time.frameCount;
            if (traceLines > 150000 && frame <= TraceUntilFrame)
            {
                // A long session without VR: the file starts over (the last
                // one kept as last-steps.old.txt), so it always ends at the crash.
                trace?.Dispose();
                trace = null;
                traceLines = 0;
                var folder = System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PowerWashVR");
                var current = System.IO.Path.Combine(folder, "last-steps.txt");
                var old = System.IO.Path.Combine(folder, "last-steps.old.txt");
                if (System.IO.File.Exists(old))
                    System.IO.File.Delete(old);
                if (System.IO.File.Exists(current))
                    System.IO.File.Move(current, old);
            }

            if (frame > TraceUntilFrame)
            {
                if (trace is not null)
                {
                    trace.Dispose();
                    trace = null;
                }

                // VR has run a while: tracing is over, and every step call
                // from here on returns at once.
                Tracing = false;
                Log?.Msg("trace: start-up tracing finished (the alive lines stop here)");
                return;
            }

            if (trace is null)
            {
                var directory = System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PowerWashVR");
                System.IO.Directory.CreateDirectory(directory);
                trace = new System.IO.StreamWriter(new System.IO.FileStream(System.IO.Path.Combine(directory, "last-steps.txt"),
                    System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite));
            }

            traceLines++;
            trace.WriteLine($"{System.DateTime.Now:HH:mm:ss.fff} f{frame} {name}");
            trace.Flush();
        }
        catch
        {
            // Tracing only.
        }
    }

    // Frame time, and how much of it the mod's own work takes: a line every
    // 30 s of VR play, so a "framerate was worse" report can be told apart
    // (the mod's work, or the game's drawing).
    private static readonly System.Diagnostics.Stopwatch modWork = new();
    private static double frameSum, frameWorst;
    private static int frames, slowFrames;
    private static float nextPerf = -1f;

    internal static void WorkBegin() => modWork.Start();
    internal static void WorkEnd() => modWork.Stop();

    internal static void FrameDone()
    {
        var now = UnityEngine.Time.unscaledTime;
        var milliseconds = UnityEngine.Time.unscaledDeltaTime * 1000.0;
        if (nextPerf < 0f)
        {
            nextPerf = now + 30f;
            modWork.Reset();
            return;
        }

        frames++;
        frameSum += milliseconds;
        if (milliseconds > frameWorst)
            frameWorst = milliseconds;
        if (milliseconds > 16.0)
            slowFrames++;
        if (now < nextPerf)
            return;
        nextPerf = now + 30f;
        if (frames > 0 && Log is not null)
        {
            var average = frameSum / frames;
            Log.Msg($"perf: {1000.0 / average:0} fps average ({average:0.0} ms), worst frame {frameWorst:0} ms, {slowFrames} of {frames} over 16 ms; "
                + $"the mod's own work {modWork.Elapsed.TotalMilliseconds / frames:0.00} ms a frame; "
                + $"cap {UnityEngine.Application.targetFrameRate}, vsync {UnityEngine.QualitySettings.vSyncCount}");
        }

        frames = slowFrames = 0;
        frameSum = frameWorst = 0;
        modWork.Reset();
    }

    internal static void Step(string name)
    {
        Trace(name);
        if (!Tracing || Log is null || total > 3000)
            return;
        if (UnityEngine.Time.frameCount <= FullUntilFrame)
        {
            total++;
            Log.Msg($"step: {name} (frame {UnityEngine.Time.frameCount})");
            return;
        }
        seen.TryGetValue(name, out var count);
        if (count >= 2)
            return;
        seen[name] = count + 1;
        total++;
        Log.Msg($"step: {name} (frame {UnityEngine.Time.frameCount})");
    }
}
