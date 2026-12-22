// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Yoji

using System;
using System.Reflection;
using System.Threading;
using UnityEditor;
using UnityEditorInternal;

namespace Upipe.Editor
{
    // Keeps an unfocused Editor awake while there is work. Left alone it ticks only about 6 times a second (macOS,
    // 2022.3.62), and queued commands, awaits in scripts, test runs and recompiles all advance one step per tick.
    // A timer asks for ticks while the server is busy, or all the time after `editor set_auto_tick`.
    internal static class AutoTick
    {
        // Interval in ms kept across domain reloads; 0 when off or not persisted.
        internal const string IntervalKey = "Upipe.AutoTick.IntervalMs";
        const int BusyIntervalMs = 16;

        // Any thread: asks Unity to run an Editor tick now.
        // shortcut: an internal Unity method; null if a Unity upgrade renames it, and then waits take as long as Unity's
        // own ticks. UnityInternalsExist fails when that happens: look for the new name. The same goes for RunPostedWork.
        internal static readonly Action SignalTick = (Action)typeof(EditorApplication)
            .GetMethod("SignalTick", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null)
            ?.CreateDelegate(typeof(Action));

        // Main thread: runs what awaits posted. An unfocused Editor does this only about 16 times a second, however often it ticks.
        internal static readonly Action RunPostedWork = (Action)typeof(UnityEngine.Application).Assembly
            .GetType("UnityEngine.UnitySynchronizationContext")
            ?.GetMethod("ExecuteTasks", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null)
            ?.CreateDelegate(typeof(Action));

        static Timer s_Timer;
        static int s_TimerIntervalMs;

        public static void Attach()
        {
            if (s_Timer != null)
                return;
            s_Timer = new Timer(_ => SignalTick?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
            s_TimerIntervalMs = 0;
            IntervalMs = SessionState.GetInt(IntervalKey, 0);
            EditorApplication.update += OnUpdate;
        }

        public static void Detach()
        {
            if (s_Timer == null)
                return;
            EditorApplication.update -= OnUpdate;
            s_Timer.Dispose();
            s_Timer = null;
            // A persisted interval stays in SessionState, so a server turned off and on again restarts it.
            IntervalMs = 0;
        }

        public static int IntervalMs { get; private set; }

        // Main thread only. 0 turns it off. A persisted setting comes back after a domain reload; otherwise the next
        // reload turns it off.
        public static void Set(int intervalMs, bool persist)
        {
            IntervalMs = intervalMs;
            SessionState.SetInt(IntervalKey, persist ? intervalMs : 0);
        }

        // Main thread, so the timer needs no lock: a command that arrives while it is off signals its own first tick.
        static void OnUpdate()
        {
            var interval = InternalEditorUtility.isApplicationActive ? 0 : UnfocusedInterval(IntervalMs, UpipeServer.IsBusy);
            if (interval > 0)
                RunPostedWork?.Invoke();
            if (interval > 0 && IntervalMs > 0)
                EditorApplication.QueuePlayerLoopUpdate();
            if (interval == s_TimerIntervalMs)
                return;
            s_TimerIntervalMs = interval;
            s_Timer.Change(interval > 0 ? interval : Timeout.Infinite, interval > 0 ? interval : Timeout.Infinite);
        }

        // 0 leaves the Editor to its own pace.
        internal static int UnfocusedInterval(int requestedMs, bool busy) =>
            !busy ? requestedMs : requestedMs > 0 ? Math.Min(requestedMs, BusyIntervalMs) : BusyIntervalMs;
    }
}
