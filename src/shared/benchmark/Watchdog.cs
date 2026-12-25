// When a game counts as hung or stuck, the same for a run from benchmark.sh (its program watches the game from outside)
// and one from the Mac Port tab (a thread of the game's own watches it). Hung: the director's heartbeat event, written
// every second while it plays (Events.cs), is older than the limit. Stuck: the heartbeats still come, but the script has
// stood at one moment for longer than the limit with nothing done there (no screenshot, checkpoint or part begun or
// ended): the game's clock stopped, so a checkpoint waits for ever. Before the first heartbeat (the game loading) nothing
// is hung or stuck, but a game that hardly uses the CPU for as long as the limit froze (LoadWatch).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace KsaPort.Common.Benchmark;

public static class Watchdog
{
    // A minute; three when time warp can stall a frame for most of a minute (a timed scenario), or a tool holds a
    // checkpoint for minutes (a frame capture, a pass dump)
    public static int Limit(bool slowFrames) => slowFrames ? 180 : 60;

    // The session's last heartbeat when it is older than the limit, else null
    public static RunEvent? Hung(IReadOnlyList<RunEvent> events, int session, double limit) =>
        EventLog.LastHeartbeat(events, session) is { } beat && (DateTime.UtcNow - beat.At).TotalSeconds > limit ? beat : null;

    // The first of the session's last heartbeats that all say the same moment of one scenario, with nothing done since
    // it, when they span more than the limit, else null
    public static RunEvent? Stuck(IReadOnlyList<RunEvent> events, int session, double limit)
    {
        RunEvent? last = null, first = null;
        for (int i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            if (e.Session != session)
                continue;
            if (e.Type is "shot" or "checkpoint" or "open" or "close" or "scenario")
                break;
            if (e.Type != "heartbeat")
                continue;
            if (last == null)
            {
                if (e.Scenario == null)
                    return null;
                last = e;
            }
            else if (e.Scenario != last.Scenario || e.Pass != last.Pass || e.Value != last.Value)
                break;
            first = e;
        }
        return last != null && first != null && (last.At - first.At).TotalSeconds > limit ? first : null;
    }

    // What a stuck game's threads are doing (the stuck trigger's sample, Triggers.cs): 5 s of /usr/bin/sample into a file
    // of the run's folder, stuck.txt (stuck-<n>.txt for a later session). False, with why, when it couldn't be taken
    public static bool Sample(int pid, string dir, int session, out string why)
    {
        why = "";
        var path = Path.Combine(RunFiles.Data(dir), session > 1 ? $"stuck-{session}.txt" : "stuck.txt");
        try
        {
            using var sample = Process.Start(new ProcessStartInfo("/usr/bin/sample",
                [pid.ToString(CultureInfo.InvariantCulture), "5", "-file", path]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            sample.StandardOutput.ReadToEndAsync();
            sample.StandardError.ReadToEndAsync();
            if (!sample.WaitForExit(30000))
            {
                sample.Kill();
                why = "it took more than 30 s";
                return false;
            }
            if (File.Exists(path))
                return true;
            why = $"it ended with status {sample.ExitCode} and no file";
            return false;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            why = e.Message;
            return false;
        }
    }

    // Where a heartbeat says the game was: " in <scenario> at <seconds> s", or nothing before the first scenario
    public static string Where(RunEvent beat) =>
        beat.Scenario != null && beat.Value is { } at ? string.Create(CultureInfo.InvariantCulture, $" in {beat.Scenario} at {at:0.0} s") : "";
}

// A game that froze while loading, told by its CPU time: loading keeps one core busy or more, a frozen game's threads wait
// (all but the sound's, a few hundredths of a core). Asked every second until the first heartbeat.
public sealed class LoadWatch(double limit)
{
    // A tenth of a core over the limit
    private readonly TimeSpan _least = TimeSpan.FromSeconds(limit * 0.1);
    private (DateTime At, TimeSpan Cpu)? _since;

    // Whether the game used less than that since more than the limit
    public bool Frozen(DateTime now, TimeSpan cpu)
    {
        if (_since is not { } since || cpu - since.Cpu >= _least)
        {
            _since = (now, cpu);
            return false;
        }
        return (now - since.At).TotalSeconds > limit;
    }
}
