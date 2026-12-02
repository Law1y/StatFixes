using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using System.IO;

namespace StatFixes
{
    /// <summary>
    /// Server mod for Puck B1494. Corrects two things the game counts wrongly, at the point where the game
    /// records a stat (the public MatchStatistics.Record... methods), so the game's own table, the in-game
    /// scoreboard and everything that reads the table agree. No timers: both rules use the state of the game
    /// at the moment of the event.
    ///
    /// Rule 1, hits (HitRule). The game adds a hit for every tackle event. Before a tackle it checks the
    /// player who hits (speed, force, off the ice, balanced, not slipped or fallen) but not the player who is
    /// hit. One knock-down fires two tackle events, and a tackle on a player who is already down counts again.
    /// With the rule a hit is counted only when the target was standing before the contact:
    ///   - not counted when the target was already slipped or fallen at the start of the physics tick,
    ///   - not counted when the same target already gave a counted hit in this same physics tick.
    ///
    /// Rule 2, deflected shots (DeflectionRule). When a defending skater touches a shot, the game books a
    /// blocked shot as soon as any other player touches the puck. If that player is the goalie stopping a puck
    /// that was still going in, the result is a block for the skater and nothing for the goalie. With the rule
    /// the puck's path when it leaves the defender decides, using the game's own prediction:
    ///   - the puck is still heading into the net  -> no block. The shot stays alive: a goalie stop becomes a
    ///     shot on goal for the shooter and a save for the goalie, confirmed the way the game confirms every
    ///     save (the puck no longer threatens the goal); a goal is a goal.
    ///   - the puck is no longer heading into the net -> the blocked shot, as the game counts it.
    ///
    /// Settings (optional file stat_fixes.txt in the server folder, read once at start; 1 = on, 0 = off):
    ///   hit_rule=1
    ///   deflection_rule=1
    /// </summary>
    public class Plugin : IPuckPlugin
    {
        internal const string LogPrefix = "[StatFixes] ";
        internal const string SettingsFile = "stat_fixes.txt";
        private const string HarmonyId = "statfixes";

        internal static bool HitRuleOn = true, DeflectionRuleOn = true;

        private static Harmony harmony;
        private static GameObject host;

        public bool OnEnable()
        {
            try
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
                {
                    Debug.Log(LogPrefix + "Not a dedicated server, nothing is done.");
                    return true;
                }
                ReadSettings();
                host = new GameObject("StatFixes");
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent<Ticker>();
                harmony = new Harmony(HarmonyId);
                harmony.PatchAll(typeof(Plugin).Assembly);
                EventManager.Subscribe<PuckReleased>(DeflectionRule.OnReleased);
                Debug.Log(LogPrefix + "Enabled. Hit rule " + (HitRuleOn ? "ON" : "off") + ", deflection rule " + (DeflectionRuleOn ? "ON" : "off") + ".");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError(LogPrefix + "Enable failed: " + e);
                return false;
            }
        }

        public bool OnDisable()
        {
            try
            {
                EventManager.Unsubscribe<PuckReleased>(DeflectionRule.OnReleased);
                if (harmony != null) harmony.UnpatchSelf();
                if (host != null) UnityEngine.Object.Destroy(host);
                harmony = null; host = null;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError(LogPrefix + "Disable failed: " + e);
                return false;
            }
        }

        private static void ReadSettings()
        {
            if (!File.Exists(SettingsFile)) return;
            foreach (string raw in File.ReadAllLines(SettingsFile))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0 || line.StartsWith("#")) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string value = line.Substring(eq + 1).Trim();
                if (key == "hit_rule") HitRuleOn = value == "1";
                else if (key == "deflection_rule") DeflectionRuleOn = value == "1";
            }
        }
    }

    /// <summary>Runs once per physics tick, before the tick's collisions.</summary>
    internal sealed class Ticker : MonoBehaviour
    {
        // Who was down at the start of the current tick. The game sets a tackled player to "slipped" before it
        // announces the tackle, so "was the target standing" has to be read from before the collisions.
        private static readonly HashSet<PlayerBody> Down = new HashSet<PlayerBody>();

        internal static bool WasDown(PlayerBody body) { return Down.Contains(body); }

        private void FixedUpdate()
        {
            Down.Clear();
            IReadOnlyList<Player> players = PlayerRegistry.GetPlayers();
            for (int i = 0; i < players.Count; i++)
            {
                Player p = players[i];
                PlayerBody body = p ? p.PlayerBody : null;
                if (body && (body.HasSlipped || body.HasFallen)) Down.Add(body);
            }
            DeflectionRule.Tick();
        }
    }

    // ------------------------------------------------------------------ rule 1: hits

    [HarmonyPatch(typeof(MatchStatistics), nameof(MatchStatistics.RecordHit))]
    internal static class HitRule
    {
        private static PlayerBody lastTarget;
        private static float lastTick = -1f;
        private static int counted, leftOut;

        // false = the game does not count this hit
        private static bool Prefix(MatchStatistics __instance, PlayerBody playerBody, PlayerBody targetPlayerBody)
        {
            if (!Plugin.HitRuleOn) return true;
            if (!playerBody || !targetPlayerBody || !__instance.IsRecording) return true;
            Player hitter = playerBody.Player, target = targetPlayerBody.Player;
            if (!hitter || !target || hitter.Team == target.Team) return true;   // the game does not count these anyway

            float tick = Time.time;
            bool wasDown = Ticker.WasDown(targetPlayerBody);
            bool sameTick = lastTarget == targetPlayerBody && lastTick == tick;
            if (wasDown || sameTick)
            {
                leftOut++;
                Debug.Log(Plugin.LogPrefix + "Hit not counted: " + (wasDown ? "the target was already down before the contact" : "second tackle event for the same knock-down")
                    + ". Counted so far " + counted + ", left out " + leftOut + ".");
                return false;
            }
            lastTarget = targetPlayerBody; lastTick = tick;
            counted++;
            return true;
        }
    }

    // ------------------------------------------------------------------ rule 2: deflected shots

    /// <summary>The shooter of the attempt the game recorded last. When the game closes a defender's touch as a
    /// block it records the shooter's attempt immediately before, in the same call. Nothing is changed here.</summary>
    [HarmonyPatch(typeof(MatchStatistics), nameof(MatchStatistics.RecordShotAttempt))]
    internal static class LastAttempt
    {
        internal static PlayerSnapshot Shooter;
        internal static float At = -100f;

        private static void Prefix(PlayerSnapshot shooter) { Shooter = shooter; At = Time.time; }
    }

    /// <summary>The puck touch the game's stat trackers are working on right now.</summary>
    [HarmonyPatch(typeof(PuckStatistics), nameof(PuckStatistics.HandleTouch))]
    internal static class CurrentTouch
    {
        internal static bool Active;
        internal static Puck Puck;
        internal static Player Toucher;

        private static void Prefix(Puck puck, Player player)
        {
            DeflectionRule.OnTouch(puck, player);   // a held goalie stop is confirmed when someone else touches the puck, as in the game
            Active = true; Puck = puck; Toucher = player;
        }

        private static void Finalizer() { Active = false; Puck = null; Toucher = null; }
    }

    [HarmonyPatch(typeof(PuckStatistics), nameof(PuckStatistics.HandleGoal))]
    internal static class GoalSeen
    {
        private static void Prefix(Puck puck) { DeflectionRule.OnGoal(puck); }
    }

    [HarmonyPatch(typeof(PuckStatistics), nameof(PuckStatistics.EndPlay))]
    internal static class PlayEnded
    {
        private static void Postfix() { DeflectionRule.OnEndPlay(); }
    }

    [HarmonyPatch(typeof(MatchStatistics), nameof(MatchStatistics.RecordBlockedShot))]
    internal static class DeflectionRule
    {
        // Where the puck was heading when it last left a skater: one entry per puck.
        private struct Leaving { public string SteamId; public bool OnTarget; }
        private static readonly Dictionary<Puck, Leaving> LastLeft = new Dictionary<Puck, Leaving>();

        // A goalie stop of a deflected shot, waiting for the game's own confirmation rule.
        private sealed class Stop
        {
            public MatchStatistics Stats;
            public PlayerSnapshot Shooter, Goalie;
            public Puck Puck;
        }
        private static readonly List<Stop> Stops = new List<Stop>();
        private static int blocks, saves, notBlocks;

        /// <summary>A contact with the puck has ended. For a skater: is the puck still heading into the net he defends?</summary>
        internal static void OnReleased(PuckReleased m)
        {
            if (!Plugin.DeflectionRuleOn || !m.Puck || !m.Player) return;
            if (m.Player.Role == PlayerRole.Goalie) return;
            PlayerTeam attackers = m.Player.Team == PlayerTeam.Blue ? PlayerTeam.Red : PlayerTeam.Blue;
            bool onTarget = PuckReleaseClassifier.IsOnTarget(attackers, m.Puck.PredictTrajectory(m.Position, m.Velocity));
            if (LastLeft.Count > 16) LastLeft.Clear();
            LastLeft[m.Puck] = new Leaving { SteamId = m.Player.SteamId, OnTarget = onTarget };
        }

        // false = the game does not count this block
        private static bool Prefix(MatchStatistics __instance, PlayerSnapshot blocker)
        {
            if (!Plugin.DeflectionRuleOn) return true;

            // Only a block that the game closes because another player touched the puck is looked at.
            Player toucher = CurrentTouch.Active ? CurrentTouch.Toucher : null;
            Puck puck = CurrentTouch.Active ? CurrentTouch.Puck : null;
            Leaving left;
            if (!toucher || !puck || !LastLeft.TryGetValue(puck, out left) || left.SteamId != blocker.SteamId || !left.OnTarget)
            {
                blocks++;
                return true;   // the puck was no longer heading into the net: a blocked shot
            }

            bool shooterKnown = LastAttempt.At == Time.time && LastAttempt.Shooter.Team != blocker.Team;
            bool byOwnGoalie = toucher.Role == PlayerRole.Goalie && toucher.Team == blocker.Team && toucher.SteamId != blocker.SteamId;
            bool byAttacker = toucher.Team != blocker.Team;
            if (byOwnGoalie && shooterKnown)
            {
                Stops.Add(new Stop { Stats = __instance, Shooter = LastAttempt.Shooter, Goalie = PlayerSnapshot.From(toucher), Puck = puck });
                notBlocks++;
                Debug.Log(Plugin.LogPrefix + "Blocked shot not counted: the puck was still heading into the net after the deflection and the goalie stopped it. " + Totals());
                return false;
            }
            if (byAttacker)
            {
                notBlocks++;
                Debug.Log(Plugin.LogPrefix + "Blocked shot not counted: the puck was still heading into the net after the deflection and an attacker played it. " + Totals());
                return false;
            }
            blocks++;
            return true;
        }

        /// <summary>The game's own test for "this puck still threatens the goal" (ShotTracker.IsThreateningGoal).</summary>
        private static bool Threatens(Stop s)
        {
            GoalMouth mouth;
            if (!s.Puck || !s.Puck.Rigidbody || !GoalMouth.TryGetAttackedBy(s.Shooter.Team, out mouth)) return false;
            return mouth.GetDistanceInFront(s.Puck.transform.position) > 0f && mouth.GetApproachSpeed(s.Puck.Rigidbody.linearVelocity) > 0.25f;
        }

        private static void Confirm(int i)
        {
            Stop s = Stops[i];
            Stops.RemoveAt(i);
            try
            {
                s.Stats.RecordShotOnGoal(s.Shooter);
                s.Stats.RecordSave(s.Goalie);
                saves++;
                Debug.Log(Plugin.LogPrefix + "Save counted for a deflected shot the goalie stopped. " + Totals());
            }
            catch (Exception e)
            {
                Debug.LogError(Plugin.LogPrefix + "Could not record the save: " + e);
            }
        }

        internal static void Tick()
        {
            for (int i = Stops.Count - 1; i >= 0; i--)
                if (!Threatens(Stops[i])) Confirm(i);
        }

        internal static void OnTouch(Puck puck, Player player)
        {
            for (int i = Stops.Count - 1; i >= 0; i--)
                if (Stops[i].Puck == puck && player && Stops[i].Goalie.SteamId != player.SteamId) Confirm(i);
        }

        internal static void OnGoal(Puck puck)
        {
            for (int i = Stops.Count - 1; i >= 0; i--)
                if (Stops[i].Puck == puck) Stops.RemoveAt(i);   // it went in: no save, the game counts the goal
            LastLeft.Remove(puck);
        }

        internal static void OnEndPlay()
        {
            for (int i = Stops.Count - 1; i >= 0; i--) Confirm(i);
            LastLeft.Clear();
        }

        private static string Totals() { return "Blocks counted " + blocks + ", not counted " + notBlocks + ", saves added " + saves + "."; }
    }
}
