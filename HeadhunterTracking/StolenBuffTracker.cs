// using Coroutine; // none needed
using GameHelper;
using GameHelper.Plugin;
using GameHelper.RemoteEnums;
using GameHelper.RemoteObjects;
using GameHelper.RemoteObjects.Components;
using GameHelper.RemoteObjects.States;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using ImGuiNET;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;

namespace StolenBuffTracker
{
    public sealed class StolenBuffTracker : PCore<StolenBuffTrackerSettings>
    {
        private const string PluginVersion = "1.3.11";

        // --------- Model ----------
        private sealed class BuffSet
        {
            public int Id;
            public double AcquiredTime; // simulated time
            public double ExpireTime;   // simulated time
            public double Remaining(double nowSim) => Math.Max(0, ExpireTime - nowSim);
        }

        // --------- Runtime ----------
        private readonly List<BuffSet> _buffSets = new();

        private readonly Stopwatch _wallClock = new();
        private double _lastWallNow;     // seconds (real)
        private double _simNow;          // seconds (advances only while not paused / not in town/hideout)
        private bool _isPaused;

        private int _nextId = 1;

        // Stacks & session stats
        private int _lastObservedStacks;
        private int _peakStacks;
        private double _integralSets;           // kept for potential future use; not displayed
        private double _uptimeStartSim;
        private double _uptimeAccumSim;
        private double _lastSetsStartSim = -1;

        // Group rapid bursts into a single “set”
        private const double MergeWindowSeconds = 0.35;
        private double _lastSetAcquireSim = -999;
        private int _lastSetId = -1;

        // UI helpers
        private int _lastRenderedStacks;

        private string SettingsPath => Path.Join(this.DllDirectory, "config", "StolenBuffTracker.settings.json");

        // =======================
        // Lifecycle
        // =======================
        public override void OnEnable(bool isGameOpened)
        {
            try
            {
                if (File.Exists(SettingsPath))
                    this.Settings = JsonConvert.DeserializeObject<StolenBuffTrackerSettings>(File.ReadAllText(SettingsPath))
                                   ?? new StolenBuffTrackerSettings();
                else
                    this.Settings = new StolenBuffTrackerSettings();
            }
            catch
            {
                this.Settings = new StolenBuffTrackerSettings();
            }

            _buffSets.Clear();

            _nextId = 1;

            _wallClock.Restart();
            _lastWallNow = 0;
            _simNow = 0;
            _isPaused = false;

            _lastObservedStacks = 0;
            _peakStacks = 0;

            _integralSets = 0;
            _uptimeStartSim = _simNow;
            _uptimeAccumSim = 0;
            _lastSetsStartSim = -1;

            _lastSetAcquireSim = -999;
            _lastSetId = -1;
        }

        public override void OnDisable()
        {
        }

        public override void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
            }
            catch { }
        }

        // =======================
        // Settings UI (inline, no window)
        // =======================
        public override void DrawSettings()
        {
            ImGui.Checkbox("Enabled##SBT", ref UnsafeRef(ref Settings.Enabled));
            ImGui.Separator();

            if (ImGui.CollapsingHeader("General##SBT"))
            {
                ImGui.InputText("Tracked Buff Id##SBT", ref UnsafeRef(ref Settings.TrackedBuffId), 128);
                ImGui.SliderFloat("Duration (s)##SBT", ref UnsafeRef(ref Settings.DurationSeconds), 10f, 120f, "%.0f");
                ImGui.SliderFloat("Warn threshold (s)##SBT", ref UnsafeRef(ref Settings.WarnThresholdSeconds), 1f, 15f, "%.0f");
            }

            if (ImGui.CollapsingHeader("Display##SBT"))
            {
                ImGui.Checkbox("Show window##SBT", ref UnsafeRef(ref Settings.ShowWindow));
                ImGui.Checkbox("Lock window##SBT", ref UnsafeRef(ref Settings.LockWindow));
                ImGui.Checkbox("Show header stats##SBT", ref UnsafeRef(ref Settings.ShowHeaderStats));

                ImGui.SliderFloat("UI scale##SBT", ref UnsafeRef(ref Settings.UiScale), 0.8f, 2.0f, "%.2f");
                ImGui.SliderFloat("Bar height##SBT", ref UnsafeRef(ref Settings.BarHeight), 10f, 28f, "%.0f");
                ImGui.SliderFloat("Bar spacing##SBT", ref UnsafeRef(ref Settings.BarSpacing), 0f, 8f, "%.0f");
                ImGui.SliderFloat("Corner radius##SBT", ref UnsafeRef(ref Settings.CornerRadius), 0f, 12f, "%.0f");
            }

            ImGui.Separator();
            if (ImGui.Button("Save##SBT"))
            {
                SaveSettings();
            }
            ImGui.SameLine();
            ImGui.TextDisabled($"Total stolen: {Settings.TotalBuffsStolenEver:n0}");
        }

        // =======================
        // Main UI / Tick
        // =======================
        public override void DrawUI()
        {
            var state = Core.States.GameCurrentState;
            if (state != GameStateTypes.InGameState && state != GameStateTypes.EscapeState)
                return;

            // Don't advance timers, don't render in Town/Hideout
            var ig = Core.States.InGameStateObject;
            if (ig?.CurrentWorldInstance?.AreaDetails?.IsTown == true ||
                ig?.CurrentWorldInstance?.AreaDetails?.IsHideout == true)
                return;

            // Advance wall time and derive dt (real seconds)
            double wallNow = _wallClock.Elapsed.TotalSeconds;
            double dtWall = Math.Max(0, wallNow - _lastWallNow);
            _lastWallNow = wallNow;

            // Pause detection: freeze timers while paused
            _isPaused = (state == GameStateTypes.EscapeState);

            // Advance simulated time only if NOT paused
            double dtSim = _isPaused ? 0 : dtWall;
            _simNow += dtSim;

            if (Settings.Enabled && !_isPaused)
            {
                TickOnce(_simNow, dtSim);
            }

            if (!Settings.Enabled || !Settings.ShowWindow)
                return;

            if (ig == null) return;
            if (ig.GameUi.SkillTreeNodesUiElements.Count > 0) return;

            RenderWindow();
        }

        private void TickOnce(double nowSim, double dtSim)
        {
            // Natural expirations
            ExpireDueSets(nowSim);

            int gameStacks = ReadCurrentStackCount(out _);

            // Zero → clear all bars (e.g., on death)
            if (gameStacks == 0 && (_lastObservedStacks > 0 || _buffSets.Count > 0))
            {
                _buffSets.Clear();
                _lastSetId = -1;
                _lastSetAcquireSim = -999;

                if (_lastSetsStartSim >= 0)
                {
                    _uptimeAccumSim += nowSim - _lastSetsStartSim;
                    _lastSetsStartSim = -1;
                }
            }
            // Increase → one set per burst (with merge)
            else if (gameStacks > _lastObservedStacks)
            {
                int gain = gameStacks - _lastObservedStacks;

                Settings.TotalBuffsStolenEver += gain;
                SaveSettings();

                if (nowSim - _lastSetAcquireSim <= MergeWindowSeconds && TryGetSetById(_lastSetId, out var lastSet))
                {
                    lastSet.ExpireTime = nowSim + Math.Max(1, Settings.DurationSeconds);
                    _lastSetAcquireSim = nowSim;
                }
                else
                {
                    var set = AddBuffSet(nowSim);
                    _lastSetAcquireSim = nowSim;
                    _lastSetId = set.Id;
                }

                _peakStacks = Math.Max(_peakStacks, gameStacks);
            }

            _lastObservedStacks = gameStacks;

            // Integrals / uptime (integral retained for potential future features)
            _integralSets += _buffSets.Count * dtSim;

            if (_buffSets.Count > 0)
            {
                if (_lastSetsStartSim < 0) _lastSetsStartSim = nowSim;
            }
            else
            {
                if (_lastSetsStartSim >= 0) { _uptimeAccumSim += nowSim - _lastSetsStartSim; _lastSetsStartSim = -1; }
            }
        }

        // =======================
        // Rendering
        // =======================
        private void RenderWindow()
        {
            float scale = Math.Clamp(Settings.UiScale, 0.8f, 2.0f);

            // Keep it narrow and vertical (fixed outer width).
            float panelWidth = 250f * scale;

            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Settings.CornerRadius);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, Settings.CornerRadius);

            // Auto-resize is fine as long as we don't early-return from layout mid-frame.
            var flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse;
            if (Settings.LockWindow) flags |= ImGuiWindowFlags.NoMove;

            // Constrain window width to panelWidth while letting height autosize to content.
            ImGui.SetNextWindowSizeConstraints(
                new Vector2(panelWidth, 0),
                new Vector2(panelWidth, float.MaxValue)
            );

            if (ImGui.Begin("Stolen Buff Tracker", flags))
            {
                // Use actual inner width to avoid clipping into paddings.
                float innerWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);

                var nowSim = _simNow;

                var stacks = _lastObservedStacks;
                _lastRenderedStacks = stacks;

                DrawHeaderVertical(nowSim, stacks, scale, innerWidth);

                ImGui.Dummy(new Vector2(0, 4 * scale));
                DrawSetsPanel(nowSim, scale, innerWidth);

                ImGui.Dummy(new Vector2(0, 4 * scale));
                DrawLifetime(scale, innerWidth);

                if (Settings.ShowHeaderStats)
                {
                    ImGui.Dummy(new Vector2(0, 4 * scale));
                    DrawSessionStats(nowSim, scale, innerWidth);
                }
            }
            ImGui.End();
            ImGui.PopStyleVar(3);
        }

        private void DrawHeaderVertical(double nowSim, int stacks, float scale, float innerWidth)
        {
            var accent = Settings.AccentColor;
            var accentDim = accent; accentDim.W = 0.20f;

            var dl = ImGui.GetWindowDrawList();

            // Stacks chip
            var pChip = ImGui.GetCursorScreenPos();
            float chipH = 26f * scale;
            var chipMax = new Vector2(pChip.X + innerWidth, pChip.Y + chipH);

            dl.AddRectFilled(pChip, chipMax, U32(accentDim), Settings.CornerRadius);
            dl.AddRect(pChip, chipMax, U32(accent), Settings.CornerRadius, ImDrawFlags.None, 1.15f);
            string chipTxt = $"Stacks {stacks}";
            var ts = ImGui.CalcTextSize(chipTxt);
            dl.AddText(new Vector2(pChip.X + 10f * scale, pChip.Y + (chipH - ts.Y) * 0.5f), U32(new Vector4(1, 1, 1, 0.95f)), chipTxt);
            ImGui.Dummy(new Vector2(innerWidth, chipH));

            // Next falloff badge
            double nextFalloff = (_buffSets.Count > 0) ? _buffSets.Min(c => c.ExpireTime) - _simNow : double.NaN;
            var pBadge = ImGui.GetCursorScreenPos();
            float badgeH = 26f * scale;
            var badgeMax = new Vector2(pBadge.X + innerWidth, pBadge.Y + badgeH);
            bool danger = nextFalloff <= Settings.WarnThresholdSeconds && !double.IsNaN(nextFalloff);
            float pulse = (float)(0.6f + 0.4f * Math.Abs(Math.Sin(nowSim * 5.0)));
            var badgeFill = danger ? new Vector4(0.95f, 0.45f, 0.20f, 0.20f + 0.25f * pulse) : new Vector4(accent.X, accent.Y, accent.Z, 0.12f);

            dl.AddRectFilled(pBadge, badgeMax, U32(badgeFill), Settings.CornerRadius);
            dl.AddRect(pBadge, badgeMax, U32(accent), Settings.CornerRadius, ImDrawFlags.None, 1.0f);
            string badgeTxt = double.IsNaN(nextFalloff) ? "Next —" : $"Next {nextFalloff:0.0}s";
            var tsb = ImGui.CalcTextSize(badgeTxt);
            dl.AddText(new Vector2(pBadge.X + 10f * scale, pBadge.Y + (badgeH - tsb.Y) * 0.5f), U32(new Vector4(1, 1, 1, 0.95f)), badgeTxt);
            ImGui.Dummy(new Vector2(innerWidth, badgeH));

            // Meta line
            ImGui.TextDisabled($"Peak {Math.Max(_peakStacks, stacks)}{(_isPaused ? "  •  Paused" : "")}");
        }

        private void DrawSetsPanel(double nowSim, float scale, float innerWidth)
        {
            var dl = ImGui.GetWindowDrawList();

            if (_buffSets.Count == 0)
            {
                ImGui.TextDisabled("No active sets");
                return;
            }

            var ordered = _buffSets.OrderBy(s => s.ExpireTime).ToList();

            float rowH = Settings.BarHeight * scale;
            float gap = Settings.BarSpacing * scale;
            float cr = Settings.CornerRadius;

            // Header
            var pHead = ImGui.GetCursorScreenPos();
            var headSize = new Vector2(innerWidth, 20f * scale);
            dl.AddRectFilled(pHead, pHead + headSize, U32(new Vector4(1, 1, 1, 0.03f)), cr);
            dl.AddText(new Vector2(pHead.X + 8, pHead.Y + 3 * scale), U32(new Vector4(1, 1, 1, 0.8f)), "Active sets");
            ImGui.Dummy(headSize);

            for (int i = 0; i < ordered.Count; i++)
            {
                var set = ordered[i];
                float remaining = (float)set.Remaining(nowSim);
                float pct = Math.Clamp(remaining / Settings.DurationSeconds, 0f, 1f);

                var p0 = ImGui.GetCursorScreenPos();
                var p1 = new Vector2(p0.X + innerWidth, p0.Y + rowH);

                // Background
                dl.AddRectFilled(p0, p1, U32(new Vector4(0.10f, 0.10f, 0.10f, 0.95f)), cr);

                // Fill
                float filled = innerWidth * pct;
                var left = Settings.AccentColor;
                var right = Blend(Settings.AccentColor, new Vector4(0.1f, 0.9f, 0.3f, 1f), 0.25f);
                dl.AddRectFilledMultiColor(p0, new Vector2(p0.X + filled, p1.Y), U32(left), U32(right), U32(right), U32(left));

                // Warn glow
                if (remaining <= Settings.WarnThresholdSeconds)
                {
                    float pulse = (float)(0.6 + 0.4 * Math.Abs(Math.Sin(nowSim * 6)));
                    var glow = new Vector4(1f, 0.6f, 0.2f, 0.25f * pulse);
                    dl.AddRectFilled(p0, p1, U32(glow), cr);
                }

                // Border
                dl.AddRect(p0, p1, U32(new Vector4(1, 1, 1, 0.05f)), cr);

                // Label
                string label = $"{remaining:0.0}s";
                var ts = ImGui.CalcTextSize(label);
                dl.AddText(new Vector2(p0.X + 8f * scale, p0.Y + (rowH - ts.Y) * 0.5f), U32(new Vector4(1, 1, 1, 0.95f)), label);

                ImGui.Dummy(new Vector2(innerWidth, rowH + (i < ordered.Count - 1 ? gap : 0)));
            }
        }

        private void DrawLifetime(float scale, float innerWidth)
        {
            var dl = ImGui.GetWindowDrawList();
            var p = ImGui.GetCursorScreenPos();
            var size = new Vector2(innerWidth, 22 * scale);
            dl.AddRectFilled(p, p + size, U32(new Vector4(1, 1, 1, 0.03f)), Settings.CornerRadius);
            ImGui.SetCursorScreenPos(new Vector2(p.X + 8 * scale, p.Y + 3 * scale));
            ImGui.TextUnformatted($"Total Buffs Stolen: {Settings.TotalBuffsStolenEver:n0}");
            ImGui.Dummy(new Vector2(innerWidth, 2 * scale));
        }

        private void DrawSessionStats(double nowSim, float scale, float innerWidth)
        {
            // We only display Peak and Uptime now (no Avg).
            double elapsed = Math.Max(0, nowSim - _uptimeStartSim); // used only for uptime pct denominator
            double uptime = _uptimeAccumSim + (_lastSetsStartSim >= 0 ? (nowSim - _lastSetsStartSim) : 0);
            double uptimePct = elapsed > 0 ? (uptime / elapsed) * 100.0 : 0.0;

            if (ImGui.BeginTable("stats_tbl", 2, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV))
            {
                ImGui.TableSetupColumn("Peak");
                ImGui.TableSetupColumn("Uptime");
                ImGui.TableHeadersRow();

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0); ImGui.TextUnformatted($"{Math.Max(_peakStacks, _lastRenderedStacks)}");
                ImGui.TableSetColumnIndex(1); ImGui.TextUnformatted($"{uptime:0.0}s ({uptimePct:0.0}%)");
                ImGui.EndTable();
            }
        }

        // =======================
        // Game helpers
        // =======================
        private int ReadCurrentStackCount(out double? remainingSeconds)
        {
            remainingSeconds = null;
            try
            {
                InGameState ig = Core.States.InGameStateObject;
                Entity player = ig.CurrentAreaInstance.Player;
                if (player == null) return 0;

                if (!player.TryGetComponent<Buffs>(out var buffs, true) || buffs == null) return 0;

                int sumStacks = 0;
                foreach (var kv in buffs.StatusEffects)
                {
                    if (!MatchesTracked(kv.Key, Settings.TrackedBuffId))
                        continue;

                    sumStacks += Math.Max(1, (int)kv.Value.Charges);
                    if (!float.IsNaN(kv.Value.TimeLeft) && !float.IsInfinity(kv.Value.TimeLeft) && kv.Value.TimeLeft > 0f)
                    {
                        remainingSeconds = remainingSeconds.HasValue
                            ? Math.Max(remainingSeconds.Value, kv.Value.TimeLeft)
                            : kv.Value.TimeLeft;
                    }
                }
                return sumStacks;
            }
            catch { return 0; }
        }

        private static bool MatchesTracked(string candidate, string tracked)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(tracked)) return false;
            return candidate.IndexOf(tracked, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private BuffSet AddBuffSet(double nowSim)
        {
            var set = new BuffSet
            {
                Id = _nextId++,
                AcquiredTime = nowSim,
                ExpireTime = nowSim + Math.Max(1, Settings.DurationSeconds)
            };
            _buffSets.Add(set);
            _buffSets.Sort((a, b) => a.ExpireTime.CompareTo(b.ExpireTime));
            return set;
        }

        private bool TryGetSetById(int id, out BuffSet set)
        {
            set = null;
            if (id <= 0) return false;
            for (int i = 0; i < _buffSets.Count; i++)
                if (_buffSets[i].Id == id) { set = _buffSets[i]; return true; }
            return false;
        }

        private void ExpireDueSets(double nowSim)
        {
            if (_buffSets.Count == 0) return;
            bool removedLast = false;
            for (int i = _buffSets.Count - 1; i >= 0; i--)
            {
                if (_buffSets[i].ExpireTime <= nowSim)
                {
                    if (_buffSets[i].Id == _lastSetId) removedLast = true;
                    _buffSets.RemoveAt(i);
                }
            }
            if (removedLast) { _lastSetId = -1; _lastSetAcquireSim = -999; }
        }

        // =======================
        // Utilities
        // =======================
        private static uint U32(Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);
        private static Vector4 Blend(Vector4 a, Vector4 b, float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return new Vector4(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t,
                a.W + (b.W - a.W) * t
            );
        }

        private static ref T UnsafeRef<T>(ref T value) => ref value;
    }
}
