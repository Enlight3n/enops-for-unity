using System;
using System.Reflection;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace EnOps
{
    /// <summary>
    /// Wakes an unfocused background Unity Editor main thread immediately (&lt; 1ms) and keeps PlayMode advancing at target Hz when unfocused.
    /// </summary>
    internal static class Wake
    {
        private const string AutoTickIntervalKey = "EnOps.v3.AutoTickIntervalMs";
        private const string AutoTickCliOwnedKey = "EnOps.v3.AutoTickCliOwned";
        private const string SavedRunInBgKey = "EnOps.v3.SavedRunInBg";

        private static Action s_SignalTick;
        private static Timer s_AutoTickTimer;
        private static bool s_Hooked;

        public static bool HasNativeSignalTick { get; private set; }
        public static bool IsAutoTickActive => s_AutoTickTimer != null;
        public static int AutoTickIntervalMs { get; private set; }

        public static void InitializeOnMainThread()
        {
            var method = typeof(EditorApplication).GetMethod(
                "SignalTick",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            if (method != null && method.GetParameters().Length == 0)
            {
                try
                {
                    s_SignalTick = (Action)Delegate.CreateDelegate(typeof(Action), method);
                    HasNativeSignalTick = true;
                }
                catch
                {
                    s_SignalTick = null;
                    HasNativeSignalTick = false;
                }
            }

            if (!s_Hooked)
            {
                s_Hooked = true;
                EditorApplication.update += OnMainThreadAutoTick;
                EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            }

            int persistedMs = SessionState.GetInt(AutoTickIntervalKey, 0);
            if (persistedMs > 0)
                StartTimerInternal(persistedMs);
        }

        public static void SetAutoTick(bool enabled, int intervalMs = 16, bool persist = true, bool cliPlayOwned = false)
        {
            if (!enabled)
            {
                StopTimerInternal();
                SessionState.SetInt(AutoTickIntervalKey, 0);
                SessionState.SetBool(AutoTickCliOwnedKey, false);
                RestoreRunInBackgroundIfSaved();
                return;
            }

            int clamped = Math.Max(4, Math.Min(intervalMs, 1000));
            if (persist)
                SessionState.SetInt(AutoTickIntervalKey, clamped);
            if (cliPlayOwned)
                SessionState.SetBool(AutoTickCliOwnedKey, true);

            StartTimerInternal(clamped);
        }

        public static void EnablePlayModeKeepAlive(int intervalMs = 16)
        {
            if (SessionState.GetInt(SavedRunInBgKey, -1) < 0)
                SessionState.SetInt(SavedRunInBgKey, Application.runInBackground ? 1 : 0);

            Application.runInBackground = true;
            SetAutoTick(enabled: true, intervalMs: intervalMs, persist: true, cliPlayOwned: true);
        }

        public static void Shutdown()
        {
            StopTimerInternal();
        }

        public static void Pulse()
        {
            try
            {
                if (s_SignalTick != null)
                {
                    s_SignalTick();
                    return;
                }
            }
            catch
            {
                // Fallback below.
            }

            try
            {
                EditorApplication.delayCall += Noop;
            }
            catch
            {
                // Ignore during domain shutdown.
            }
        }

        private static void StartTimerInternal(int intervalMs)
        {
            StopTimerInternal();
            AutoTickIntervalMs = intervalMs;
            s_AutoTickTimer = new Timer(_ => Pulse(), null, intervalMs, intervalMs);
        }

        private static void StopTimerInternal()
        {
            var old = Interlocked.Exchange(ref s_AutoTickTimer, null);
            AutoTickIntervalMs = 0;
            try { old?.Dispose(); } catch { }
        }

        private static void OnMainThreadAutoTick()
        {
            if (s_AutoTickTimer != null && EditorApplication.isPlaying && !EditorApplication.isPaused)
                EditorApplication.QueuePlayerLoopUpdate();
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode && SessionState.GetInt(SavedRunInBgKey, -1) >= 0)
            {
                Application.runInBackground = true;
            }
            else if (state == PlayModeStateChange.EnteredEditMode)
            {
                RestoreRunInBackgroundIfSaved();
                if (SessionState.GetBool(AutoTickCliOwnedKey, false))
                {
                    StopTimerInternal();
                    SessionState.SetInt(AutoTickIntervalKey, 0);
                    SessionState.SetBool(AutoTickCliOwnedKey, false);
                }
            }
        }

        private static void RestoreRunInBackgroundIfSaved()
        {
            int saved = SessionState.GetInt(SavedRunInBgKey, -1);
            if (saved >= 0)
            {
                Application.runInBackground = saved == 1;
                SessionState.SetInt(SavedRunInBgKey, -1);
            }
        }

        private static void Noop() { }
    }
}
