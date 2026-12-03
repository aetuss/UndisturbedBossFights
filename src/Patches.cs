using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace UndisturbedBossFights
{
    // Vanilla RandEventSystem.UpdateRandomEvent (server only) adds the frame time to m_eventTimer and,
    // once it passes m_eventIntervalMin minutes (scaled by the world's event rate), resets it and rolls
    // m_eventChance to start a raid. Events with their own m_standaloneInterval do the same with their
    // own m_time. During a boss fight this keeps those timers just short of due, so the roll waits
    // instead of being skipped: when the fight is over it happens on the next frame, with the usual chance.
    // A raid that is already running is left alone (the running raid is a copy of its template in
    // m_events, so clamping the template's m_time doesn't touch it), and so are raids started from the
    // console (randomevent, event), which don't go through these timers.
    // The timers are saved with the world, so right after loading, a roll that was held when the world
    // was saved is also held until a player has been in the world for LoginGrace seconds; otherwise it
    // would fire before anyone (or the boss fight) is loaded and be used up without a raid.
    [HarmonyPatch(typeof(RandEventSystem), "UpdateRandomEvent")]
    static class RaidPatch
    {
        const float Margin = 0.01f;
        const float LoginGrace = 30f;
        // The login grace only applies this soon after the world started, so a dedicated server that
        // stays empty keeps vanilla timing.
        const float LoginGraceWindow = 300f;
        // After a hold hits MaxRaidDelayMinutes, timers are left alone this long so the roll can happen.
        const float ReleaseTime = 2f;

        static bool holding;
        static string holdingFor;
        static float holdStart;
        static float releaseUntil;
        static float worldStart = -1f;
        static float firstPlayer = -1f;

        static void Prefix(float __0, ref float ___m_eventTimer, float ___m_eventIntervalMin, List<RandomEvent> ___m_events, RandomEvent ___m_activeEvent)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            float now = Time.time;
            float dt = __0;
            string why = HoldReason(now);
            if (why == null)
            {
                if (holding)
                {
                    holding = false;
                    Plugin.Debug(!Plugin.DelayRaids.Value ? "DelayRaids was turned off: the held raid roll happens now."
                        : holdingFor == LoginReason ? "Players are in the world: the held raid roll happens now."
                        : "Boss fight over: the held raid roll happens now.");
                }
                return;
            }
            if (holding) holdingFor = why;
            if (holding && why != LoginReason && now - holdStart > Plugin.MaxRaidDelay.Value * 60f)
            {
                holding = false;
                releaseUntil = now + ReleaseTime;
                Plugin.Debug("A raid roll has waited " + Plugin.MaxRaidDelay.Value.ToString("0") + " min for boss fights to end (MaxRaidDelayMinutes): it happens now.");
                return;
            }
            if (now < releaseUntil) return;

            bool held = false;
            if (Game.m_eventRate > 0f)
            {
                float due = ___m_eventIntervalMin * 60f * Game.m_eventRate;
                if (___m_eventTimer + dt > due)
                {
                    ___m_eventTimer = due - dt - Margin;
                    held = true;
                }
            }
            foreach (RandomEvent ev in ___m_events)
            {
                if (!ev.m_enabled || ev.m_standaloneInterval <= 0f || ev == ___m_activeEvent) continue;
                float evDue = ev.m_standaloneInterval * Game.m_eventRate;
                if (ev.m_time + dt > evDue)
                {
                    ev.m_time = evDue - dt - Margin;
                    held = true;
                }
            }
            if (held && !holding)
            {
                holding = true;
                holdingFor = why;
                holdStart = now;
                Plugin.Debug(why == LoginReason
                    ? "A raid roll is due right after loading the world. Holding it until players are in."
                    : "A raid roll is due, but a boss fight is going on. Holding it until the fight is over.");
            }
        }

        const string FightReason = "fight";
        const string LoginReason = "login";

        // Why due rolls should wait right now, or null if they shouldn't.
        static string HoldReason(float now)
        {
            if (!Plugin.DelayRaids.Value) return null;
            if (FightTracker.AnyFightActive) return FightReason;

            if (worldStart < 0f) worldStart = now;
            if (firstPlayer < 0f && AnyPlayer()) firstPlayer = now;
            if (now - worldStart < LoginGraceWindow && (firstPlayer < 0f || now - firstPlayer < LoginGrace))
                return LoginReason;
            return null;
        }

        static bool AnyPlayer()
        {
            if (Player.m_localPlayer != null) return true;
            foreach (ZNetPeer peer in ZNet.instance.GetPeers())
                if (peer.IsReady()) return true;
            return false;
        }

        // Leaving the world.
        internal static void Reset()
        {
            holding = false;
            releaseUntil = 0f;
            worldStart = -1f;
            firstPlayer = -1f;
        }

        internal static bool Holding
        {
            get { return holding; }
        }

        internal static bool HoldingForLogin
        {
            get { return holding && holdingFor == LoginReason; }
        }
    }

    // Vanilla SpawnSystem.UpdateSpawnList is the only caller of SpawnSystem.Spawn, once per creature of
    // a natural spawn group (eventSpawner false) or a raid's spawn group (true). Boss summons don't go
    // through SpawnSystem, so they're never affected.
    [HarmonyPatch(typeof(SpawnSystem), "Spawn")]
    static class SpawnPatch
    {
        static bool Prefix(SpawnSystem.SpawnData __0, Vector3 __1, bool __2)
        {
            if (__2 || !Plugin.BlockSpawns.Value) return true;
            string bossName;
            if (!FightTracker.IsNearFight(__1, out bossName)) return true;
            if (Plugin.DebugLog.Value)
                Plugin.Log.LogInfo("Blocked a " + __0.m_prefab.name + " from spawning at " + __1.ToString("0") + " during the fight with " + bossName + ".");
            return false;
        }
    }
}
