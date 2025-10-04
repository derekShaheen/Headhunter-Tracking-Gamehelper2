using GameHelper.Plugin;
using System.Numerics;

namespace StolenBuffTracker
{
    // =========================
    // Settings (persisted)
    // =========================
    public sealed class StolenBuffTrackerSettings : IPSettings
    {
        public bool Enabled = true;

        // Buff identity (exact or internal id)
        public string TrackedBuffId = "stolen_mods_buff";

        // Mechanics
        public float DurationSeconds = 60f;
        public float WarnThresholdSeconds = 5f;

        // UI toggles
        public bool ShowWindow = true;
        public bool LockWindow = false;
        public bool ShowHeaderStats = true;
        public bool ShowSparkline = true;
        public float SparklineSeconds = 90f;

        // Look & feel
        public Vector4 AccentColor = new(0.23f, 0.74f, 0.98f, 1f);
        public float UiScale = 1.0f;
        public float BarHeight = 18f;
        public float BarSpacing = 3f;
        public float CornerRadius = 7f;

        // History & stats
        public int MaxHistory = 512;

        // —— NEW: lifetime & per-area UI ——
        public long TotalBuffsStolenEver = 0;  // persists across sessions
        public bool ShowPerArea = true;
        public int MaxAreaRows = 8;
    }
}