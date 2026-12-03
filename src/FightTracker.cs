using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace UndisturbedBossFights
{
    // Knows where boss fights are going on. Every peer scans the creatures it has loaded once a second:
    // a boss counts as being fought when it is alive, alerted or has a target (both are synced through
    // the boss's ZDO, so this works on any peer that has it loaded), and a player is within FightDistance.
    // Clients report their fights to the server, because raids are decided there and a dedicated server
    // doesn't load creatures itself. The server sends every fight it knows of back to all clients, because
    // spawns are run by the zone's owner, which can be a player standing too far back to have the boss loaded.
    static class FightTracker
    {
        const float ScanInterval = 1f;
        // A fight still counts this long after the boss last qualified, so a boss briefly losing sight
        // of everyone doesn't open a gap for raids and spawns.
        const float EndDelay = 20f;
        const float SendInterval = 2f;
        const float ReceivedTimeout = 6f;
        // 1.0.3 used "UndisturbedBossFights_Fight" with a string; new names so old and new versions ignore each other.
        const string ReportRpc = "UndisturbedBossFights_Report";
        const string RelayRpc = "UndisturbedBossFights_Relay";
        // Key of the server's relayed fights on a client; peer uids are never 0.
        const long ServerKey = 0L;
        // Limits on what the server accepts from one client's report.
        const float MaxReportDistance = 300f;
        const int MaxReportedFights = 8;
        const int MaxReportedPlayers = 16;

        class Fight
        {
            public string BossName;
            public Vector3 BossPos;
            public readonly List<Vector3> Players = new List<Vector3>();
            public float LastSeen;
        }

        // Fights another peer told us about: on the server, a client's report; on a client, the server's relay.
        class Received
        {
            public string From;
            public readonly List<Fight> Fights = new List<Fight>();
            public float Until;
        }

        static readonly Dictionary<Character, Fight> fights = new Dictionary<Character, Fight>();
        static readonly Dictionary<long, Received> received = new Dictionary<long, Received>();
        static readonly List<Character> toRemove = new List<Character>();
        static readonly List<long> receivedToRemove = new List<long>();
        static float scanTimer;
        static float sendTimer;
        static bool sentFights;
        static bool wasActive;

        // True while any boss fight is going on that this peer knows about (on the server: anywhere in the world).
        internal static bool AnyFightActive
        {
            get { return fights.Count > 0 || received.Count > 0; }
        }

        internal static void Update()
        {
            if (ZNet.instance == null)
            {
                fights.Clear();
                received.Clear();
                wasActive = false;
                sentFights = false;
                RaidPatch.Reset();
                return;
            }

            scanTimer += Time.deltaTime;
            if (scanTimer >= ScanInterval)
            {
                scanTimer = 0f;
                Scan();
                ExpireReceived();
            }

            bool server = ZNet.instance.IsServer();
            if (server ? AnyFightActive : fights.Count > 0)
            {
                sendTimer += Time.deltaTime;
                if (sendTimer >= SendInterval)
                {
                    sendTimer = 0f;
                    if (server) Relay();
                    else Report();
                    sentFights = true;
                }
            }
            else
            {
                // Tell the others right away that our fights are over, instead of letting them time out.
                if (sentFights)
                {
                    if (server) Relay();
                    else Report();
                    sentFights = false;
                }
                sendTimer = SendInterval;
            }

            bool active = AnyFightActive;
            if (active != wasActive)
            {
                wasActive = active;
                Plugin.Debug(active ? "A boss fight started: raids and nearby spawns are held back." : "No boss fight anymore: raids and spawns are back to normal.");
            }
        }

        static void Scan()
        {
            float now = Time.time;
            float maxDistance = Plugin.FightDistance.Value;
            foreach (Character boss in Character.GetAllCharacters())
            {
                if (boss == null || !boss.IsBoss() || boss.IsDead()) continue;
                BaseAI ai = boss.GetBaseAI();
                if (ai == null || !(ai.IsAlerted() || ai.HaveTarget())) continue;

                Vector3 bossPos = boss.transform.position;
                Fight fight = null;
                foreach (Player player in Player.GetAllPlayers())
                {
                    if (player == null || player.IsDead()) continue;
                    Vector3 playerPos = player.transform.position;
                    if (Vector3.Distance(playerPos, bossPos) > maxDistance) continue;
                    if (fight == null)
                    {
                        if (!fights.TryGetValue(boss, out fight))
                        {
                            fight = new Fight();
                            fight.BossName = boss.GetHoverName();
                            fights[boss] = fight;
                            Plugin.Debug("Boss fight with " + fight.BossName + " at " + bossPos.ToString("0") + ".");
                        }
                        fight.Players.Clear();
                        fight.BossPos = bossPos;
                        fight.LastSeen = now;
                    }
                    fight.Players.Add(playerPos);
                }
            }

            toRemove.Clear();
            foreach (KeyValuePair<Character, Fight> entry in fights)
                if (now - entry.Value.LastSeen > EndDelay) toRemove.Add(entry.Key);
            foreach (Character boss in toRemove)
            {
                Plugin.Debug("Boss fight with " + fights[boss].BossName + " is over.");
                fights.Remove(boss);
            }
        }

        // Is this spot close to a boss fight, seen by this peer or reported by another one?
        internal static bool IsNearFight(Vector3 pos, out string bossName)
        {
            float radius = Plugin.SpawnBlockRadius.Value;
            float radiusSqr = radius * radius;
            foreach (Fight fight in fights.Values)
                if (IsNear(fight, pos, radiusSqr)) { bossName = fight.BossName; return true; }
            foreach (Received from in received.Values)
                foreach (Fight fight in from.Fights)
                    if (IsNear(fight, pos, radiusSqr)) { bossName = fight.BossName; return true; }
            bossName = null;
            return false;
        }

        static bool IsNear(Fight fight, Vector3 pos, float radiusSqr)
        {
            if ((fight.BossPos - pos).sqrMagnitude <= radiusSqr) return true;
            foreach (Vector3 playerPos in fight.Players)
                if ((playerPos - pos).sqrMagnitude <= radiusSqr) return true;
            return false;
        }

        static void Write(ZPackage pkg, ICollection<Fight> list)
        {
            pkg.Write(list.Count);
            foreach (Fight fight in list)
            {
                pkg.Write(fight.BossName);
                pkg.Write(fight.BossPos);
                pkg.Write(fight.Players.Count);
                foreach (Vector3 playerPos in fight.Players) pkg.Write(playerPos);
            }
        }

        // Reads a fight list. Returns false for a broken package: an exception escaping an RPC handler
        // would make the game drop the connection as an "incompatible version".
        static bool Read(ZPackage pkg, Received into)
        {
            into.Fights.Clear();
            try
            {
                int count = pkg.ReadInt();
                for (int i = 0; i < count; i++)
                {
                    Fight fight = new Fight();
                    fight.BossName = pkg.ReadString();
                    fight.BossPos = pkg.ReadVector3();
                    int players = pkg.ReadInt();
                    for (int j = 0; j < players; j++) fight.Players.Add(pkg.ReadVector3());
                    into.Fights.Add(fight);
                }
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning("Ignored a broken boss fight message from " + into.From + ": " + e.Message);
                into.Fights.Clear();
                return false;
            }
        }

        // Server: keep only fights near the reporting player, and only a sane number of them, so one
        // client can't block spawns all over the world.
        static void Validate(Received from, Vector3 reporterPos)
        {
            float maxSqr = MaxReportDistance * MaxReportDistance;
            for (int i = from.Fights.Count - 1; i >= 0; i--)
                if ((from.Fights[i].BossPos - reporterPos).sqrMagnitude > maxSqr) from.Fights.RemoveAt(i);
            if (from.Fights.Count > MaxReportedFights) from.Fights.RemoveRange(MaxReportedFights, from.Fights.Count - MaxReportedFights);
            foreach (Fight fight in from.Fights)
                if (fight.Players.Count > MaxReportedPlayers) fight.Players.RemoveRange(MaxReportedPlayers, fight.Players.Count - MaxReportedPlayers);
        }

        // Client: tell the server about the fights we see.
        static void Report()
        {
            ZRpc rpc = ZNet.instance.GetServerRPC();
            if (rpc == null) return;
            ZPackage pkg = new ZPackage();
            Write(pkg, fights.Values);
            rpc.Invoke(ReportRpc, pkg);
        }

        // Server: send every fight we know of (our own and the clients') to every connected client.
        static void Relay()
        {
            List<Fight> all = new List<Fight>(fights.Values);
            foreach (Received from in received.Values) all.AddRange(from.Fights);
            ZPackage pkg = new ZPackage();
            Write(pkg, all);
            foreach (ZNetPeer peer in ZNet.instance.GetPeers())
                if (peer.IsReady() && peer.m_rpc != null) peer.m_rpc.Invoke(RelayRpc, pkg);
        }

        // Server: a client is in a boss fight.
        static void OnReport(ZRpc rpc, ZPackage pkg)
        {
            ZNetPeer peer = null;
            foreach (ZNetPeer p in ZNet.instance.GetPeers())
                if (p.m_rpc == rpc) { peer = p; break; }
            if (peer == null || !peer.IsReady()) return;

            Received from;
            bool isNew = !received.TryGetValue(peer.m_uid, out from);
            if (isNew) from = new Received();
            from.From = peer.m_playerName;
            // An empty list means the client's fights are over.
            if (!Read(pkg, from)) return;
            Validate(from, peer.m_refPos);
            if (from.Fights.Count == 0)
            {
                if (!isNew) Plugin.Debug(from.From + "'s boss fight is over.");
                received.Remove(peer.m_uid);
                return;
            }
            received[peer.m_uid] = from;
            from.Until = Time.time + ReceivedTimeout;
            if (isNew) Plugin.Debug(from.From + " is in a boss fight with " + BossNames(from.Fights) + ".");
        }

        // Client: the server's list of all fights in the world.
        static void OnRelay(ZRpc rpc, ZPackage pkg)
        {
            if (rpc != ZNet.instance.GetServerRPC()) return;
            Received from;
            if (!received.TryGetValue(ServerKey, out from))
            {
                from = new Received();
                from.From = "the server";
                received[ServerKey] = from;
            }
            // An empty list means the server's fights are over.
            if (!Read(pkg, from) || from.Fights.Count == 0)
            {
                received.Remove(ServerKey);
                return;
            }
            from.Until = Time.time + ReceivedTimeout;
        }

        static void ExpireReceived()
        {
            receivedToRemove.Clear();
            foreach (KeyValuePair<long, Received> entry in received)
                if (Time.time > entry.Value.Until) receivedToRemove.Add(entry.Key);
            foreach (long key in receivedToRemove)
            {
                if (key != ServerKey) Plugin.Debug(received[key].From + "'s boss fight is over.");
                received.Remove(key);
            }
        }

        static string BossNames(List<Fight> list)
        {
            List<string> names = new List<string>();
            foreach (Fight fight in list) names.Add(fight.BossName);
            return string.Join(", ", names.ToArray());
        }

        internal static IEnumerable<string> Describe()
        {
            foreach (Fight fight in fights.Values)
                yield return fight.BossName + " at " + fight.BossPos.ToString("0") + ", " + fight.Players.Count + " player(s) near, last seen fighting " +
                    (Time.time - fight.LastSeen).ToString("0") + " s ago";
            foreach (Received from in received.Values)
                foreach (Fight fight in from.Fights)
                    yield return fight.BossName + " at " + fight.BossPos.ToString("0") + ", " + fight.Players.Count + " player(s) near (reported by " + from.From + ")";
        }

        [HarmonyPatch(typeof(ZNet), "OnNewConnection")]
        static class NewConnectionPatch
        {
            static void Postfix(ZNet __instance, ZNetPeer __0)
            {
                if (__instance.IsServer())
                    __0.m_rpc.Register<ZPackage>(ReportRpc, OnReport);
                else
                    __0.m_rpc.Register<ZPackage>(RelayRpc, OnRelay);
            }
        }
    }
}
