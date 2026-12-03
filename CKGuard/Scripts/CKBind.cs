using System;
using System.Collections.Generic;
using System.Text;
using PugMod;
using Unity.Collections;
using Unity.Entities;
using Unity.NetCode;
using UnityEngine;
using EntitiesHash128 = Unity.Entities.Hash128;

// CKBind: binds characters to this world (Core Keeper 1.3.1.x, server only).
//
// Rules (defaults; see "Configuration" below)
//  1. A character the server has no record for may join only if it is brand new:
//     serverConnectCount 0 (it has never entered any world), no skill XP, no items, no coins,
//     no souls and no talent points. Otherwise its join is refused BEFORE the game creates
//     anything, and the connection is dropped. With first_join=any it is accepted as it is and
//     that state becomes its baseline.
//  2. A character that is bound (has a record):
//     * Inventory: the server's copy is used, minus what the character lost outside. The game
//       keeps the server inventory when the client's lastActiveSession equals the entity's
//       PlayerLastSessionCD, so we set the entity's value to the client's session. Items the
//       server copy has above the client's are first taken out of it (outside losses are not
//       refunded), except bags/pouches and non-stackable items the client still has with
//       another variation (e.g. upgraded outside: the server's level stays). Items the client
//       has above the server copy never enter. After a crash rollback (the client last played
//       this session) the server copy is kept whole, as in vanilla. If the client has no valid
//       session and its inventory differs from the server's, the join is refused.
//     * Skill XP, coins and souls above the record are restored to the record right after the
//       join. The client mirrors SkillBuffer into its own save (SaveSkillsSystem), so a
//       lowered skill sticks. A talent tree with more points spent than the (restored) level
//       allows is reset, the same thing the game does for a paid talent reset, so the points
//       can be spent again.
//     * on_outside_gain=reject refuses the join instead (nothing is changed).
//       refund_outside_losses=true sets lower XP/coins/souls back up and keeps the whole server
//       inventory.
//
// Configuration: server-data/mods/CKGuard/config.ini (ConfigFilesystem), written with the
// defaults on first start and read when the world loads. Settings: bind_enabled, first_join
// (new|any), on_outside_gain (restore|reject), refund_outside_losses, on_untested_version
// (disable|enforce), extra_tested_versions. The template in DefaultConfig documents each one.
//
// Version check: CKBind relies on internal game code (the StartGameRPC payload, CharacterData,
// the talent point formula). On a game version that is not in TestedVersions or
// extra_tested_versions, binding is off for the run unless on_untested_version=enforce.
//
// While binding is off (config, version, or the bind-off file) joins are vanilla, but a
// character with no record is still bound with its current state, so it is not refused once
// binding is back on.
//
// It is a SystemBase in BeginSimulationSystemGroup, ordered before StartGameRPCSystem. It
// reassembles the StartGameRPC parts like the game does and decides when the final part
// arrives. Records live in ConfigFilesystem (server-data/mods/CKGuard/bind-<world guid>.txt),
// so each world has its own set. Creating CKGuard/bind-off disables enforcement (checked on
// every join).
//
// Log lines (same rules as CKGuard v1):
//   bind t act=ready world records loaded order=ok|bad ver tested enforce [off] first_join on_gain refund
//   bind t act=bind cid name sid [again=1] [baseline=<why>]
//                                                    a character was bound; baseline = it was
//                                                    not new (first_join=any), with the reasons
//   bind t act=reject cid name sid why lv ncc coins souls [extra] items
//   bind t act=allow cid name sid inv sess restore refund talents [coins] [souls] lost gone
//   bind t act=restored cid name skills coins souls talents
//   bind t act=talents cid sent [why]
//   bind t act=off cid name sid why=file|config|version [bound=1]
//                                                    binding is off; the join was not checked
//   bind t act=err msg
// why:  played (serverConnectCount>0) + skills + items + coins + souls + talents, or
//       no_record (entity exists but no record), no_entity (record but the entity is gone and
//       the character is not new), inv_unverifiable, not_ready (records not loaded), or with
//       on_outside_gain=reject: gain_items + gain_levels + gain_talents + gain_souls.
// extra: (reject) the items the client has above the server copy.
// refund: <skill>:<clientLv>><recordLv> for skills set back UP (refund_outside_losses=true).
// inv:  same | kept (client inventory differed; the server's copy is used) | new
// lost: items the client had above the server's copy (they never enter the world).
// gone: items taken out of the server's copy because the client no longer has them.
// restore / skills: <skill>:<clientLv>><recordLv> (any skill whose XP is above the record; the
//       levels can be equal when the surplus is less than a level).
[UpdateInGroup(typeof(BeginSimulationSystemGroup))]
[UpdateBefore(typeof(StartGameRPCSystem))]
public partial class CKBindSystem : SystemBase
{
    internal static CKBindSystem Active;

    private const string Prefix = "[CKGuard] 1 bind ";
    private const string Dir = "CKGuard";
    private const string OffFile = "CKGuard/bind-off";
    private const int SkillCount = (int)SkillID.NUM_SKILLS;
    private const int MaxDataSize = 4194304;
    private const double CaptureSeconds = 1.0;
    private const double SaveSeconds = 10.0;
    private const int PendingMaxTicks = 600;

    // ---- configuration ----------------------------------------------------------------------
    private const string ConfigFile = "CKGuard/config.ini";
    // Game versions (Manager.fullVersion) this build was tested on.
    private static readonly string[] TestedVersions = { "1.3.1.0-bf08", "1.3.1.1-93a1" };
    private const string DefaultConfig =
        "# CKGuard / CKBind settings. Read once when the world loads: restart the server after editing.\n" +
        "# Creating the file CKGuard/bind-off next to this one switches binding off at once (no restart).\n" +
        "\n" +
        "# Character binding. false = joins are not checked (CKGuard keeps logging).\n" +
        "bind_enabled = true\n" +
        "\n" +
        "# A character this world has no record for:\n" +
        "#   new = must be brand new (never in any world; no XP, items, coins, souls or talents)\n" +
        "#   any = accepted as it is, and its state at that join becomes its baseline\n" +
        "#         (use this to bind the characters of a world that is already being played)\n" +
        "first_join = new\n" +
        "\n" +
        "# A bound character that comes back with gains made outside this world:\n" +
        "#   restore = it joins; outside items never enter, XP/coins/souls/talents are set back\n" +
        "#   reject  = the join is refused (outside items, a higher skill level, new souls or too\n" +
        "#             many talent points). Smaller surpluses (XP within a level, coins) are set back.\n" +
        "on_outside_gain = restore\n" +
        "\n" +
        "# A bound character that comes back having lost things outside this world:\n" +
        "#   false = the losses stand (lost items are taken out of the server copy too)\n" +
        "#   true  = the server record is given back (items, XP, coins, souls)\n" +
        "refund_outside_losses = false\n" +
        "\n" +
        "# CKBind reads internal game data, so a game version it was not tested on could misjudge\n" +
        "# characters. On an untested version:\n" +
        "#   disable = binding is off for the run (vanilla joins) and the log says why\n" +
        "#   enforce = binding stays on\n" +
        "on_untested_version = disable\n" +
        "\n" +
        "# Versions you have tested yourself, comma separated (the exact \"Game version:\" text from\n" +
        "# the server log; a trailing * matches a prefix, e.g. 1.3.1.*).\n" +
        "extra_tested_versions =\n";

    private bool _cfgBind = true;
    private bool _cfgAnyFirstJoin;
    private bool _cfgRejectGain;
    private bool _cfgRefund;
    private bool _cfgEnforceUntested;
    private string _cfgExtraVersions = "";
    private string _gameVersion = "?";
    private bool _versionTested;
    // Non-empty when binding is off for the whole run: "config" or "version".
    private string _offReason = "";

    private sealed class Rec
    {
        public string Cid;
        public long BoundAt;
        public long Updated;
        public ulong Sid;
        public string Name = "";
        public readonly int[] Xp = new int[SkillCount];
        public int Coins;
        public int SoulMask;
    }

    // Stage 0: waiting for the game to enable the entity, then restore on the server.
    // Stage 1: waiting for the client to finish loading (it drops its login immunity), then send
    //          the talent-tree resets (a client that has not spawned its player ignores them).
    private sealed class Pending
    {
        public EntitiesHash128 Guid;
        public string Cid;
        public Entity Connection;
        public int Stage;
        public int Ticks;
        public double MinAt;
        public double Deadline;
        public bool[] Skills;
        public bool[] Talents;
        public bool Coins;
        public bool Souls;
    }

    private readonly Dictionary<EntitiesHash128, byte[]> _parts = new Dictionary<EntitiesHash128, byte[]>();
    private readonly Dictionary<string, Rec> _recs = new Dictionary<string, Rec>();
    private readonly Dictionary<EntitiesHash128, Pending> _pending = new Dictionary<EntitiesHash128, Pending>();
    private readonly List<EntitiesHash128> _done = new List<EntitiesHash128>();
    private readonly Dictionary<EntitiesHash128, bool> _online = new Dictionary<EntitiesHash128, bool>();
    private readonly StringBuilder _sb = new StringBuilder(1024);

    private EntityQuery _rpcQuery;
    private EntityQuery _playerQuery;
    private EntityQuery _guidQuery;
    private bool _loaded;
    private bool _loadFailed;
    private string _world = "";
    private string _file = "";
    private bool _dirty;
    private double _nextCapture;
    private double _nextSave;
    private bool _readyLogged;
    private int _errors;

    // True while a join is waiting for its server-side restore, so CKGuard logs the join after it.
    internal static bool IsPending(EntitiesHash128 guid)
    {
        CKBindSystem s = Active;
        Pending p;
        return s != null && s._pending.TryGetValue(guid, out p) && p.Stage == 0;
    }

    protected override void OnCreate()
    {
        _rpcQuery = GetEntityQuery(ComponentType.ReadOnly<StartGameRPC>(), ComponentType.ReadOnly<ReceiveRpcCommandRequest>());
        _playerQuery = GetEntityQuery(new EntityQueryDesc
        {
            All = new ComponentType[] { ComponentType.ReadOnly<PlayerGhost>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        });
        _guidQuery = GetEntityQuery(ComponentType.ReadOnly<ServerGuidCD>());
        Active = this;
    }

    protected override void OnDestroy()
    {
        try
        {
            CaptureAll();
            Save();
        }
        catch (Exception e)
        {
            Err(e.ToString());
        }
        if (Active == this)
        {
            Active = null;
        }
    }

    protected override void OnUpdate()
    {
        try
        {
            if (!_loaded && !_loadFailed)
            {
                TryLoad();
            }
            if (!_rpcQuery.IsEmptyIgnoreFilter)
            {
                HandleRpcs();
            }
            if (_pending.Count > 0)
            {
                ApplyPending();
            }
            double now = World.Time.ElapsedTime;
            if (_loaded && now >= _nextCapture)
            {
                _nextCapture = now + CaptureSeconds;
                bool left = CaptureAll();
                if (_dirty && (left || now >= _nextSave))
                {
                    Save();
                }
            }
        }
        catch (Exception e)
        {
            Err(e.ToString());
        }
    }

    // ---- records ----------------------------------------------------------------------------

    private void TryLoad()
    {
        if (_guidQuery.CalculateEntityCount() != 1)
        {
            return;
        }
        _world = _guidQuery.GetSingleton<ServerGuidCD>().Value.ToString();
        _file = Dir + "/bind-" + _world + ".txt";
        try
        {
            IConfigFilesystem fs = API.ConfigFilesystem;
            if (!fs.DirectoryExists(Dir))
            {
                fs.CreateDirectory(Dir);
            }
            LoadConfig(fs);
            CheckVersion();
            if (fs.FileExists(_file))
            {
                string text = Encoding.UTF8.GetString(fs.Read(_file));
                foreach (string raw in text.Split('\n'))
                {
                    Rec r = ParseRec(raw.Trim());
                    if (r != null)
                    {
                        _recs[r.Cid] = r;
                    }
                }
            }
            _loaded = true;
        }
        catch (Exception e)
        {
            _loadFailed = true;
            Err("load " + e);
        }
        LogReady();
    }

    private void LogReady()
    {
        if (_readyLogged)
        {
            return;
        }
        _readyLogged = true;
        string order = "?";
        try
        {
            BeginSimulationSystemGroup group = World.GetExistingSystemManaged<BeginSimulationSystemGroup>();
            SystemHandle mine = SystemHandle;
            SystemHandle game = World.GetExistingSystem<StartGameRPCSystem>();
            NativeList<SystemHandle> all = group.GetAllSystems(Allocator.Temp);
            int a = -1;
            int b = -1;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == mine)
                {
                    a = i;
                }
                if (all[i] == game)
                {
                    b = i;
                }
            }
            all.Dispose();
            order = a >= 0 && b >= 0 && a < b ? "ok" : "bad(" + a + "," + b + ")";
        }
        catch (Exception e)
        {
            order = "err";
            Err("order " + e);
        }
        Debug.Log(Prefix + "t=" + Now() + " act=ready world=" + _world + " records=" + _recs.Count
            + " loaded=" + (_loaded ? "1" : "0") + " order=" + order
            + " ver=" + CKGuard.Pct(_gameVersion) + " tested=" + (_versionTested ? "1" : "0")
            + " enforce=" + (_offReason.Length == 0 ? "1" : "0") + (_offReason.Length > 0 ? " off=" + _offReason : "")
            + " first_join=" + (_cfgAnyFirstJoin ? "any" : "new")
            + " on_gain=" + (_cfgRejectGain ? "reject" : "restore")
            + " refund=" + (_cfgRefund ? "1" : "0"));
    }

    // Reads CKGuard/config.ini (written with the defaults when missing). A bad line is reported
    // and that setting keeps its default; a read error keeps all defaults.
    private void LoadConfig(IConfigFilesystem fs)
    {
        string text;
        try
        {
            if (!fs.FileExists(ConfigFile))
            {
                fs.Write(ConfigFile, Encoding.UTF8.GetBytes(DefaultConfig));
            }
            text = Encoding.UTF8.GetString(fs.Read(ConfigFile));
        }
        catch (Exception e)
        {
            Err("config read " + e.Message);
            return;
        }
        foreach (string raw in text.Split('\n'))
        {
            string line = raw;
            int hash = line.IndexOf('#');
            if (hash >= 0)
            {
                line = line.Substring(0, hash);
            }
            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0)
            {
                Err("config: not key = value: " + line);
                continue;
            }
            string key = line.Substring(0, eq).Trim().ToLowerInvariant();
            string val = line.Substring(eq + 1).Trim();
            string v = val.ToLowerInvariant();
            bool ok = true;
            switch (key)
            {
                case "bind_enabled":
                    ok = ParseBool(v, ref _cfgBind);
                    break;
                case "first_join":
                    ok = v == "new" || v == "any";
                    if (ok)
                    {
                        _cfgAnyFirstJoin = v == "any";
                    }
                    break;
                case "on_outside_gain":
                    ok = v == "restore" || v == "reject";
                    if (ok)
                    {
                        _cfgRejectGain = v == "reject";
                    }
                    break;
                case "refund_outside_losses":
                    ok = ParseBool(v, ref _cfgRefund);
                    break;
                case "on_untested_version":
                    ok = v == "disable" || v == "enforce";
                    if (ok)
                    {
                        _cfgEnforceUntested = v == "enforce";
                    }
                    break;
                case "extra_tested_versions":
                    _cfgExtraVersions = val;
                    break;
                default:
                    Err("config: unknown setting " + key);
                    continue;
            }
            if (!ok)
            {
                Err("config: bad value for " + key + ": " + val);
            }
        }
    }

    private static bool ParseBool(string v, ref bool target)
    {
        if (v == "true" || v == "1" || v == "yes" || v == "on")
        {
            target = true;
            return true;
        }
        if (v == "false" || v == "0" || v == "no" || v == "off")
        {
            target = false;
            return true;
        }
        return false;
    }

    private void CheckVersion()
    {
        string v;
        try
        {
            v = Manager.fullVersion ?? "";
        }
        catch (Exception)
        {
            v = "";
        }
        _gameVersion = v.Length > 0 ? v : "?";
        _versionTested = VersionListed(v, TestedVersions) || VersionListed(v, _cfgExtraVersions.Split(','));
        if (!_cfgBind)
        {
            _offReason = "config";
        }
        else if (!_versionTested && !_cfgEnforceUntested)
        {
            _offReason = "version";
        }
        else
        {
            _offReason = "";
        }
    }

    private static bool VersionListed(string version, string[] list)
    {
        if (version.Length == 0)
        {
            return false;
        }
        for (int i = 0; i < list.Length; i++)
        {
            string e = list[i].Trim();
            if (e.Length == 0)
            {
                continue;
            }
            bool hit = e.EndsWith("*", StringComparison.Ordinal)
                ? version.StartsWith(e.Substring(0, e.Length - 1), StringComparison.OrdinalIgnoreCase)
                : string.Equals(version, e, StringComparison.OrdinalIgnoreCase);
            if (hit)
            {
                return true;
            }
        }
        return false;
    }

    private static Rec ParseRec(string line)
    {
        if (line.Length == 0 || line[0] == '#')
        {
            return null;
        }
        string[] f = line.Split(' ');
        if (f.Length < 8)
        {
            return null;
        }
        Rec r = new Rec { Cid = f[0] };
        long.TryParse(f[1], out r.BoundAt);
        long.TryParse(f[2], out r.Updated);
        ulong.TryParse(f[3], out r.Sid);
        r.Name = f[4];
        string[] xp = f[5].Split(',');
        for (int i = 0; i < SkillCount && i < xp.Length; i++)
        {
            int.TryParse(xp[i], out r.Xp[i]);
        }
        int.TryParse(f[6], out r.Coins);
        int.TryParse(f[7], out r.SoulMask);
        return r;
    }

    private void Save()
    {
        if (!_loaded)
        {
            return;
        }
        StringBuilder sb = new StringBuilder(256 + _recs.Count * 160);
        sb.Append("# CKBind v1 world=").Append(_world).Append(" saved=").Append(Now()).Append('\n');
        sb.Append("# cid boundAt updated sid name xp(12) coins soulMask\n");
        foreach (KeyValuePair<string, Rec> kv in _recs)
        {
            Rec r = kv.Value;
            sb.Append(r.Cid).Append(' ').Append(r.BoundAt).Append(' ').Append(r.Updated).Append(' ')
              .Append(r.Sid).Append(' ').Append(r.Name.Length == 0 ? "-" : r.Name).Append(' ');
            for (int i = 0; i < SkillCount; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(r.Xp[i]);
            }
            sb.Append(' ').Append(r.Coins).Append(' ').Append(r.SoulMask).Append('\n');
        }
        try
        {
            API.ConfigFilesystem.Write(_file, Encoding.UTF8.GetBytes(sb.ToString()));
            _dirty = false;
            _nextSave = World.Time.ElapsedTime + SaveSeconds;
        }
        catch (Exception e)
        {
            Err("save " + e);
        }
    }

    // Copies skills / coins / souls of online (or just-left) bound characters into their records.
    // Returns true when a bound character went offline since the last call.
    private bool CaptureAll()
    {
        if (!_loaded)
        {
            return false;
        }
        bool left = false;
        EntityManager em = EntityManager;
        NativeArray<Entity> ents = _playerQuery.ToEntityArray(Allocator.Temp);
        try
        {
            for (int i = 0; i < ents.Length; i++)
            {
                Entity e = ents[i];
                PlayerGhost g = em.GetComponentData<PlayerGhost>(e);
                bool online = !em.HasComponent<Disabled>(e);
                bool was;
                _online.TryGetValue(g.playerGuid, out was);
                _online[g.playerGuid] = online;
                // Only read characters that are online, or that were online one capture ago (the
                // disabled entity still holds the final values). Skills, coins and souls are NOT
                // in the world save, so an entity that has been offline all run reads as zero.
                if (!online && !was)
                {
                    continue;
                }
                if (_pending.ContainsKey(g.playerGuid))
                {
                    continue;
                }
                Rec r;
                if (!_recs.TryGetValue(g.playerGuid.ToString(), out r))
                {
                    continue;
                }
                if (CaptureInto(em, e, r))
                {
                    r.Updated = Now();
                    _dirty = true;
                }
                if (was && !online)
                {
                    left = true;
                }
            }
        }
        finally
        {
            ents.Dispose();
        }
        return left;
    }

    private static bool CaptureInto(EntityManager em, Entity e, Rec r)
    {
        bool changed = false;
        if (em.HasComponent<SkillBuffer>(e))
        {
            DynamicBuffer<SkillBuffer> sk = em.GetBuffer<SkillBuffer>(e, true);
            for (int i = 0; i < SkillCount && i < sk.Length; i++)
            {
                if (r.Xp[i] != sk[i].Value)
                {
                    r.Xp[i] = sk[i].Value;
                    changed = true;
                }
            }
        }
        if (em.HasComponent<CoinAmountCD>(e))
        {
            int c = em.GetComponentData<CoinAmountCD>(e).Value;
            if (c != r.Coins)
            {
                r.Coins = c;
                changed = true;
            }
        }
        if (em.HasComponent<CollectedSoulsBuffer>(e))
        {
            int mask = SoulMask(em.GetBuffer<CollectedSoulsBuffer>(e, true));
            if (mask != r.SoulMask)
            {
                r.SoulMask = mask;
                changed = true;
            }
        }
        return changed;
    }

    // ---- join handling ----------------------------------------------------------------------

    private void HandleRpcs()
    {
        EntityManager em = EntityManager;
        NativeArray<Entity> ents = _rpcQuery.ToEntityArray(Allocator.Temp);
        NativeArray<StartGameRPC> reqs = _rpcQuery.ToComponentDataArray<StartGameRPC>(Allocator.Temp);
        NativeArray<ReceiveRpcCommandRequest> srcs = _rpcQuery.ToComponentDataArray<ReceiveRpcCommandRequest>(Allocator.Temp);
        try
        {
            // Same three passes as StartGameRPCSystem: first parts, copy, final parts.
            for (int i = 0; i < reqs.Length; i++)
            {
                StartGameRPC req = reqs[i];
                if (req.dataPartStart != 0)
                {
                    continue;
                }
                _parts.Remove(req.playerGuid);
                if (req.totalDataSize <= MaxDataSize)
                {
                    _parts.Add(req.playerGuid, new byte[req.totalDataSize]);
                }
            }
            for (int i = 0; i < reqs.Length; i++)
            {
                StartGameRPC req = reqs[i];
                byte[] buf;
                if (!_parts.TryGetValue(req.playerGuid, out buf))
                {
                    continue;
                }
                if (req.totalDataSize != buf.Length || req.dataPartSize > 512 || req.dataPartStart + req.dataPartSize > buf.Length)
                {
                    continue;
                }
                byte[] part = req.dataPart.ToArray<byte>();
                Array.Copy(part, 0, buf, (int)req.dataPartStart, (int)req.dataPartSize);
            }
            for (int i = 0; i < reqs.Length; i++)
            {
                StartGameRPC req = reqs[i];
                if (req.dataPartStart + req.dataPartSize != req.totalDataSize)
                {
                    continue;
                }
                byte[] buf;
                if (!_parts.TryGetValue(req.playerGuid, out buf))
                {
                    continue;
                }
                _parts.Remove(req.playerGuid);
                Decide(em, ents[i], req, srcs[i].SourceConnection, buf);
            }
        }
        finally
        {
            ents.Dispose();
            reqs.Dispose();
            srcs.Dispose();
        }
    }

    private void Decide(EntityManager em, Entity rpcEntity, in StartGameRPC req, Entity conn, byte[] data)
    {
        CharacterData cd = SaveManager.GetCharacterDataFromSerialized(data);
        if (cd == null)
        {
            return; // the game disconnects on a bad payload by itself
        }
        string cid = req.playerGuid.ToString();
        string name = CKGuard.Pct(cd.CharacterCustomization.name.ToString());
        ulong sid = req.onlineID;

        string offWhy = _offReason;
        if (offWhy.Length == 0)
        {
            try
            {
                if (API.ConfigFilesystem.FileExists(OffFile))
                {
                    offWhy = "file";
                }
            }
            catch (Exception)
            {
                offWhy = "";
            }
        }
        if (offWhy.Length > 0)
        {
            // Binding is off: the join is not checked (vanilla). A character with no record is
            // still bound with its current state, so it is not refused once binding is back on.
            string bound = "";
            if (_loaded && !_recs.ContainsKey(cid))
            {
                BindNew(cid, name, sid, cd);
                bound = " bound=1";
            }
            Debug.Log(Prefix + "t=" + Now() + " act=off cid=" + cid + " name=" + name + " sid=" + sid + " why=" + offWhy + bound);
            return;
        }
        if (!_loaded)
        {
            Reject(em, rpcEntity, conn, cid, name, sid, "not_ready", cd, null);
            return;
        }

        Entity existing = FindPlayer(em, req.playerGuid);
        Rec rec;
        _recs.TryGetValue(cid, out rec);
        string fresh = FreshViolation(cd);

        if (rec == null)
        {
            if (fresh.Length == 0 && existing == Entity.Null)
            {
                BindNew(cid, name, sid, cd);
                Debug.Log(Prefix + "t=" + Now() + " act=bind cid=" + cid + " name=" + name + " sid=" + sid);
                return;
            }
            if (_cfgAnyFirstJoin)
            {
                // first_join=any: accepted as it is, and this state becomes its baseline.
                BindNew(cid, name, sid, cd);
                Debug.Log(Prefix + "t=" + Now() + " act=bind cid=" + cid + " name=" + name + " sid=" + sid
                    + " baseline=" + (fresh.Length > 0 ? fresh : "existing"));
                return;
            }
            Reject(em, rpcEntity, conn, cid, name, sid, fresh.Length > 0 ? fresh : "no_record", cd, null);
            return;
        }

        if (existing == Entity.Null)
        {
            // Bound earlier, but the world has no entity for it (its first join failed half-way,
            // or the world was rolled back). Only a still-new character may come in again, unless
            // first_join=any.
            if (fresh.Length == 0 || _cfgAnyFirstJoin)
            {
                SetBaseline(rec, name, sid, cd);
                Debug.Log(Prefix + "t=" + Now() + " act=bind cid=" + cid + " name=" + name + " sid=" + sid + " again=1"
                    + (fresh.Length > 0 ? " baseline=" + fresh : ""));
                return;
            }
            Reject(em, rpcEntity, conn, cid, name, sid, "no_entity+" + fresh, cd, null);
            return;
        }
        if (!em.HasComponent<Disabled>(existing))
        {
            return; // already online: the game drops both connections itself
        }

        // Compare first; nothing is changed until the join is known to go ahead.
        Dictionary<long, int> server = InvFromEntity(em, existing);
        Dictionary<long, int> client = InvFromCharacter(cd);
        string inv = "same";
        if (!SameInv(server, client))
        {
            EntitiesHash128 serverSession = em.HasComponent<PlayerLastSessionCD>(existing)
                ? em.GetComponentData<PlayerLastSessionCD>(existing).Value
                : default;
            if (serverSession.IsValid && cd.lastActiveSession == serverSession)
            {
                // Last played here, and the world save is older (crash rollback). The game keeps
                // the server's copy by itself, as in vanilla.
                inv = "rollback";
            }
            else if (cd.lastActiveSession.IsValid && em.HasComponent<PlayerLastSessionCD>(existing))
            {
                inv = "kept";
            }
            else
            {
                Reject(em, rpcEntity, conn, cid, name, sid, "inv_unverifiable", cd, null);
                return;
            }
        }
        string lost = inv == "kept" ? Extra(client, server) : "";
        int[] clientXp = ClientXp(cd);
        int clientSouls = ClientSouls(cd);
        int[] spent = new int[SkillCount];
        for (int i = 0; i < cd.skillTalentTreeDatas.Count; i++)
        {
            SkillTalentTreeData t = cd.skillTalentTreeDatas[i];
            int s = (int)t.skillTreeID;
            if (s < 0 || s >= SkillCount || t.points == null)
            {
                continue;
            }
            for (int j = 0; j < t.points.Count; j++)
            {
                spent[s] += t.points[j];
            }
        }

        // Per skill: set back to the record when above it (and when below it with
        // refund_outside_losses); the talent points allowed follow the level it will have here.
        bool[] setSkill = new bool[SkillCount];
        bool[] overTalent = new bool[SkillCount];
        bool levelGain = false;
        for (int s = 0; s < SkillCount; s++)
        {
            setSkill[s] = clientXp[s] > rec.Xp[s] || (_cfgRefund && clientXp[s] < rec.Xp[s]);
            int cl = Level(s, clientXp[s]);
            int rl = Level(s, rec.Xp[s]);
            overTalent[s] = spent[s] > TalentPoints(setSkill[s] ? rl : cl);
            levelGain |= cl > rl;
        }

        // on_outside_gain=reject: refuse before anything is changed. Surplus XP that stays within
        // the record's level, and surplus coins, are only set back: a server crash can leave the
        // client slightly ahead of the last saved record.
        if (_cfgRejectGain)
        {
            StringBuilder g = new StringBuilder();
            if (lost.Length > 0)
            {
                Add(g, "gain_items");
            }
            if (levelGain)
            {
                Add(g, "gain_levels");
            }
            if (AnyTrue(overTalent))
            {
                Add(g, "gain_talents");
            }
            if ((clientSouls & ~rec.SoulMask) != 0)
            {
                Add(g, "gain_souls");
            }
            if (g.Length > 0)
            {
                Reject(em, rpcEntity, conn, cid, name, sid, g.ToString(), cd, lost);
                return;
            }
        }

        // The join goes ahead.
        rec.Sid = sid;
        rec.Name = name;
        string gone = "";
        if (inv == "kept")
        {
            // The game keeps the server inventory when the sessions match.
            em.SetComponentData(existing, new PlayerLastSessionCD { Value = cd.lastActiveSession });
            if (!_cfgRefund)
            {
                gone = DropMissing(em, existing, server, client);
            }
        }

        // Skills / coins / souls are set to the record after the game applies the client's.
        Pending p = new Pending
        {
            Guid = req.playerGuid,
            Cid = cid,
            Connection = conn,
            Skills = setSkill,
            Talents = overTalent,
        };
        bool any = false;
        StringBuilder restore = new StringBuilder();
        StringBuilder refund = new StringBuilder();
        StringBuilder talents = new StringBuilder();
        for (int s = 0; s < SkillCount; s++)
        {
            int cl = Level(s, clientXp[s]);
            int rl = Level(s, rec.Xp[s]);
            if (setSkill[s])
            {
                any = true;
                StringBuilder sb = clientXp[s] > rec.Xp[s] ? restore : refund;
                if (sb.Length > 0)
                {
                    sb.Append(',');
                }
                sb.Append(s).Append(':').Append(cl).Append('>').Append(rl);
            }
            if (overTalent[s])
            {
                any = true;
                if (talents.Length > 0)
                {
                    talents.Append(',');
                }
                talents.Append(s).Append(':').Append(spent[s]).Append('>').Append(TalentPoints(setSkill[s] ? rl : cl));
            }
        }
        if (cd.coinAmount > rec.Coins || (_cfgRefund && cd.coinAmount < rec.Coins))
        {
            p.Coins = true;
            any = true;
        }
        if ((clientSouls & ~rec.SoulMask) != 0 || (_cfgRefund && clientSouls != rec.SoulMask))
        {
            p.Souls = true;
            any = true;
        }
        if (any)
        {
            _pending[req.playerGuid] = p;
        }
        _dirty = true;
        Debug.Log(Prefix + "t=" + Now() + " act=allow cid=" + cid + " name=" + name + " sid=" + sid
            + " inv=" + inv + " sess=" + (cd.lastActiveSession.IsValid ? "valid" : "none")
            + " restore=" + restore + " refund=" + refund + " talents=" + talents
            + (p.Coins ? " coins=" + cd.coinAmount + ">" + rec.Coins : "")
            + (p.Souls ? " souls=" + clientSouls + ">" + rec.SoulMask : "")
            + " lost=" + lost + " gone=" + gone);
    }

    private void BindNew(string cid, string name, ulong sid, CharacterData cd)
    {
        Rec rec = new Rec { Cid = cid, BoundAt = Now() };
        SetBaseline(rec, name, sid, cd);
        _recs[cid] = rec;
        Save();
    }

    // The record takes the character's current state (zero for a brand-new character).
    private void SetBaseline(Rec rec, string name, ulong sid, CharacterData cd)
    {
        rec.Sid = sid;
        rec.Name = name;
        int[] xp = ClientXp(cd);
        Array.Copy(xp, rec.Xp, SkillCount);
        rec.Coins = cd.coinAmount;
        rec.SoulMask = ClientSouls(cd);
        rec.Updated = Now();
        _dirty = true;
    }

    private static int[] ClientXp(CharacterData cd)
    {
        int[] xp = new int[SkillCount];
        for (int i = 0; i < cd.skills.Count; i++)
        {
            int s = (int)cd.skills[i].skillID;
            if (s >= 0 && s < SkillCount)
            {
                xp[s] = cd.skills[i].value;
            }
        }
        return xp;
    }

    private static int ClientSouls(CharacterData cd)
    {
        int mask = 0;
        for (int i = 0; i < cd.collectedSouls.Count; i++)
        {
            int id = (int)cd.collectedSouls[i];
            if (id > 0 && id < 31)
            {
                mask |= 1 << id;
            }
        }
        return mask;
    }

    // extra: the items the client has above the server copy (on_outside_gain=reject), or null.
    private void Reject(EntityManager em, Entity rpcEntity, Entity conn, string cid, string name, ulong sid, string why, CharacterData cd, string extra)
    {
        // Destroying the final part keeps StartGameRPCSystem from ever spawning the character.
        if (em.Exists(rpcEntity))
        {
            em.DestroyEntity(rpcEntity);
        }
        if (em.Exists(conn) && !em.HasComponent<NetworkStreamRequestDisconnect>(conn))
        {
            em.AddComponentData(conn, new NetworkStreamRequestDisconnect { Reason = NetworkStreamDisconnectReason.ConnectionClose });
        }
        _sb.Length = 0;
        _sb.Append(Prefix).Append("t=").Append(Now()).Append(" act=reject cid=").Append(cid)
           .Append(" name=").Append(name).Append(" sid=").Append(sid).Append(" why=").Append(why);
        _sb.Append(" lv=");
        int[] xp = new int[SkillCount];
        for (int i = 0; i < cd.skills.Count; i++)
        {
            int s = (int)cd.skills[i].skillID;
            if (s >= 0 && s < SkillCount)
            {
                xp[s] = cd.skills[i].value;
            }
        }
        for (int s = 0; s < SkillCount; s++)
        {
            if (s > 0)
            {
                _sb.Append(',');
            }
            _sb.Append(Level(s, xp[s]));
        }
        _sb.Append(" ncc=").Append(cd.serverConnectCount).Append(" coins=").Append(cd.coinAmount)
           .Append(" souls=").Append(cd.collectedSouls.Count);
        if (extra != null)
        {
            _sb.Append(" extra=").Append(extra);
        }
        _sb.Append(" items=");
        AppendTokens(_sb, InvFromCharacter(cd));
        Debug.Log(_sb.ToString());
    }

    // "" when the character is brand new, otherwise the reasons joined with '+'.
    private static string FreshViolation(CharacterData cd)
    {
        StringBuilder w = new StringBuilder();
        if (cd.serverConnectCount != 0)
        {
            Add(w, "played");
        }
        for (int i = 0; i < cd.skills.Count; i++)
        {
            if (cd.skills[i].value != 0)
            {
                Add(w, "skills");
                break;
            }
        }
        for (int i = 0; i < cd.inventory.Count; i++)
        {
            if (cd.inventory[i].objectID != ObjectID.None)
            {
                Add(w, "items");
                break;
            }
        }
        if (cd.coinAmount != 0)
        {
            Add(w, "coins");
        }
        if (cd.collectedSouls.Count != 0)
        {
            Add(w, "souls");
        }
        for (int i = 0; i < cd.skillTalentTreeDatas.Count; i++)
        {
            List<int> pts = cd.skillTalentTreeDatas[i].points;
            bool spent = false;
            for (int j = 0; pts != null && j < pts.Count; j++)
            {
                if (pts[j] != 0)
                {
                    spent = true;
                    break;
                }
            }
            if (spent)
            {
                Add(w, "talents");
                break;
            }
        }
        return w.ToString();
    }

    private static void Add(StringBuilder w, string s)
    {
        if (w.Length > 0)
        {
            w.Append('+');
        }
        w.Append(s);
    }

    // ---- restore after join -----------------------------------------------------------------

    private void ApplyPending()
    {
        EntityManager em = EntityManager;
        double now = World.Time.ElapsedTime;
        _done.Clear();
        foreach (KeyValuePair<EntitiesHash128, Pending> kv in _pending)
        {
            Pending p = kv.Value;
            p.Ticks++;
            Entity e = FindPlayer(em, p.Guid);
            bool here = e != Entity.Null && !em.HasComponent<Disabled>(e)
                && em.GetComponentData<PlayerGhost>(e).connection == p.Connection;
            if (p.Stage == 0)
            {
                if (here)
                {
                    Restore(em, e, p);
                    if (AnyTrue(p.Talents))
                    {
                        p.Stage = 1;
                        p.MinAt = now + 3.0;
                        p.Deadline = now + 180.0;
                    }
                    else
                    {
                        _done.Add(kv.Key);
                    }
                }
                else if (p.Ticks > PendingMaxTicks)
                {
                    Err("pending timeout cid=" + p.Cid);
                    _done.Add(kv.Key);
                }
                continue;
            }
            if (!here)
            {
                // Left before loading finished. The next join finds the surplus talents again.
                Debug.Log(Prefix + "t=" + Now() + " act=talents cid=" + p.Cid + " sent=0 why=left");
                _done.Add(kv.Key);
            }
            else if ((now >= p.MinAt && !HasLoginImmunity(em, e)) || now >= p.Deadline)
            {
                SendTalentResets(em, e, p);
                _done.Add(kv.Key);
            }
        }
        for (int i = 0; i < _done.Count; i++)
        {
            _pending.Remove(_done[i]);
        }
    }

    // The game gives a joining player ImmuneToDamageAfterLogin, and the client asks to drop it
    // once its scene has loaded (PlayerController -> RemoveLoginImmunity).
    private static bool HasLoginImmunity(EntityManager em, Entity e)
    {
        if (!em.HasComponent<ConditionsBuffer>(e))
        {
            return false;
        }
        DynamicBuffer<ConditionsBuffer> cb = em.GetBuffer<ConditionsBuffer>(e, true);
        for (int i = 0; i < cb.Length; i++)
        {
            if (cb[i].condition.conditionData.conditionID == ConditionID.ImmuneToDamageAfterLogin)
            {
                return true;
            }
        }
        return false;
    }

    private void SendTalentResets(EntityManager em, Entity player, Pending p)
    {
        StringBuilder sent = new StringBuilder();
        for (int s = 0; s < SkillCount; s++)
        {
            if (!p.Talents[s])
            {
                continue;
            }
            Entity rpc = em.CreateEntity();
            em.AddComponentData(rpc, new SendRpcCommandRequest { TargetConnection = p.Connection });
            em.AddComponentData(rpc, new PlayerCommand.Rpc
            {
                command = PlayerCommand.Command.ResetSkillTalentTree,
                entity0 = player,
                int0 = s,
            });
            if (sent.Length > 0)
            {
                sent.Append(',');
            }
            sent.Append(s);
        }
        Debug.Log(Prefix + "t=" + Now() + " act=talents cid=" + p.Cid + " sent=" + sent);
    }

    private static bool AnyTrue(bool[] a)
    {
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i])
            {
                return true;
            }
        }
        return false;
    }

    private static int TalentPoints(int level)
    {
        // SaveManager.GetAvailableTalentPoints: one point per 5 levels, +5 at 20 points.
        int n = level / 5;
        if (n >= 20)
        {
            n += 5;
        }
        return n;
    }

    private void Restore(EntityManager em, Entity e, Pending p)
    {
        Rec rec;
        if (!_recs.TryGetValue(p.Cid, out rec))
        {
            return;
        }
        StringBuilder skills = new StringBuilder();
        StringBuilder talents = new StringBuilder();
        DynamicBuffer<SkillBuffer> sk = em.GetBuffer<SkillBuffer>(e);
        for (int s = 0; s < SkillCount && s < sk.Length; s++)
        {
            if (!p.Skills[s])
            {
                continue;
            }
            int before = sk[s].Value;
            sk[s] = new SkillBuffer { Value = rec.Xp[s] };
            if (skills.Length > 0)
            {
                skills.Append(',');
            }
            skills.Append(s).Append(':').Append(Level(s, before)).Append('>').Append(Level(s, rec.Xp[s]));
        }
        DynamicBuffer<SkillConditionsBuffer> sc = em.GetBuffer<SkillConditionsBuffer>(e);
        for (int s = 0; s < SkillCount; s++)
        {
            if (p.Skills[s])
            {
                EntityUtility.SetSkillCondition(sc, SkillExtensions.GetConditionDataForSkill((SkillID)s, rec.Xp[s]));
            }
        }
        for (int s = 0; s < SkillCount; s++)
        {
            if (p.Talents[s] && ClearTalentConditions(e, (SkillID)s))
            {
                if (talents.Length > 0)
                {
                    talents.Append(',');
                }
                talents.Append(s);
            }
        }
        string coins = "";
        if (p.Coins && em.HasComponent<CoinAmountCD>(e))
        {
            int before = em.GetComponentData<CoinAmountCD>(e).Value;
            em.SetComponentData(e, new CoinAmountCD { Value = rec.Coins });
            coins = before + ">" + rec.Coins;
        }
        string souls = "";
        if (p.Souls && em.HasComponent<CollectedSoulsBuffer>(e) && em.HasComponent<SoulsConditionsBuffer>(e))
        {
            DynamicBuffer<CollectedSoulsBuffer> cs = em.GetBuffer<CollectedSoulsBuffer>(e);
            int before = SoulMask(cs);
            cs.Clear();
            for (int id = 1; id < 31; id++)
            {
                if ((rec.SoulMask & (1 << id)) != 0)
                {
                    cs.Add(new CollectedSoulsBuffer { soulId = (SoulID)id });
                }
            }
            DynamicBuffer<SoulsConditionsBuffer> scb = em.GetBuffer<SoulsConditionsBuffer>(e);
            scb.Clear();
            for (int id = 1; id < 31; id++)
            {
                if ((rec.SoulMask & (1 << id)) != 0)
                {
                    scb.Add(new SoulsConditionsBuffer { conditionData = SoulsExtensions.GetSoulConditionData((SoulID)id), soulID = (SoulID)id });
                }
            }
            souls = before + ">" + rec.SoulMask;
        }
        Debug.Log(Prefix + "t=" + Now() + " act=restored cid=" + p.Cid + " name=" + rec.Name
            + " skills=" + skills + " coins=" + coins + " souls=" + souls + " talents=" + talents);
    }

    // Server half of a talent reset: clear the tree's talent conditions, as
    // InventoryUtility.ResetSkillTalentTree does for a paid reset. The client half is the
    // ResetSkillTalentTree command sent in stage 1.
    private bool ClearTalentConditions(Entity player, SkillID skill)
    {
        try
        {
            SkillTalentsTable table = Manager.mod.SkillTalentsTable;
            SkillTalentsTable.SkillTalentTree tree = table.GetSkillTalentTree(skill);
            if (tree.skillTalents == null)
            {
                return false;
            }
            for (int i = 0; i < tree.skillTalents.Count; i++)
            {
                ConditionData c = table.GetConditionDataForSkillTalent(skill, i, 0);
                EntityUtility.SetSkillTalentCondition(player, World, new ConditionData { conditionID = c.conditionID, value = c.value });
            }
            return true;
        }
        catch (Exception e)
        {
            Err("talents " + e);
            return false;
        }
    }

    // ---- helpers ----------------------------------------------------------------------------

    private Entity FindPlayer(EntityManager em, EntitiesHash128 guid)
    {
        NativeArray<Entity> ents = _playerQuery.ToEntityArray(Allocator.Temp);
        try
        {
            for (int i = 0; i < ents.Length; i++)
            {
                if (em.GetComponentData<PlayerGhost>(ents[i]).playerGuid == guid)
                {
                    return ents[i];
                }
            }
        }
        finally
        {
            ents.Dispose();
        }
        return Entity.Null;
    }

    private static Dictionary<long, int> InvFromEntity(EntityManager em, Entity e)
    {
        Dictionary<long, int> d = new Dictionary<long, int>();
        if (!em.HasComponent<ContainedObjectsBuffer>(e))
        {
            return d;
        }
        DynamicBuffer<ContainedObjectsBuffer> inv = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        for (int i = 0; i < inv.Length; i++)
        {
            ObjectDataCD od = inv[i].objectData;
            AddItem(d, od);
        }
        return d;
    }

    private static Dictionary<long, int> InvFromCharacter(CharacterData cd)
    {
        Dictionary<long, int> d = new Dictionary<long, int>();
        for (int i = 0; i < cd.inventory.Count; i++)
        {
            AddItem(d, cd.inventory[i]);
        }
        return d;
    }

    private static void AddItem(Dictionary<long, int> d, ObjectDataCD od)
    {
        if (od.objectID == ObjectID.None)
        {
            return;
        }
        int id = (int)od.objectID;
        CKGuard g = CKGuard.Instance;
        bool stack = g == null || g.IsStackable(id);
        long key = ((long)id << 32) | (uint)od.variation;
        int add = stack ? od.amount : 1;
        int have;
        d.TryGetValue(key, out have);
        d[key] = have + add;
    }

    private static bool SameInv(Dictionary<long, int> a, Dictionary<long, int> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }
        foreach (KeyValuePair<long, int> kv in a)
        {
            int v;
            if (!b.TryGetValue(kv.Key, out v) || v != kv.Value)
            {
                return false;
            }
        }
        return true;
    }

    // Takes out of the (disabled) entity's inventory what the server copy has above the client's,
    // so items lost outside this world are not refunded. Kept: bags and pouches (they add slots
    // that may still hold items), and a non-stackable item the client still has with another
    // variation (changed outside, e.g. upgraded; the server's version stays). Empties a slot the
    // way the game does (default element). Returns what was taken, as item tokens.
    private static string DropMissing(EntityManager em, Entity e, Dictionary<long, int> server, Dictionary<long, int> client)
    {
        CKGuard g = CKGuard.Instance;
        if (g == null || !em.HasComponent<ContainedObjectsBuffer>(e))
        {
            return ""; // no item metadata: keep the whole server copy
        }
        // Per non-stackable ObjectID: copies the client has above the server, any variation.
        Dictionary<int, int> changed = new Dictionary<int, int>();
        foreach (KeyValuePair<long, int> kv in client)
        {
            int id = (int)(kv.Key >> 32);
            if (g.IsStackable(id))
            {
                continue;
            }
            int s;
            server.TryGetValue(kv.Key, out s);
            if (kv.Value > s)
            {
                int c;
                changed.TryGetValue(id, out c);
                changed[id] = c + kv.Value - s;
            }
        }
        Dictionary<long, int> drop = new Dictionary<long, int>();
        List<long> keys = new List<long>(server.Keys);
        keys.Sort();
        for (int k = 0; k < keys.Count; k++)
        {
            long key = keys[k];
            int id = (int)(key >> 32);
            int have;
            client.TryGetValue(key, out have);
            int miss = server[key] - have;
            if (miss <= 0 || g.IsContainer(id))
            {
                continue;
            }
            if (!g.IsStackable(id))
            {
                int ch;
                changed.TryGetValue(id, out ch);
                int keep = Math.Min(miss, ch);
                changed[id] = ch - keep;
                miss -= keep;
            }
            if (miss > 0)
            {
                drop[key] = miss;
            }
        }
        if (drop.Count == 0)
        {
            return "";
        }

        Dictionary<long, int> taken = new Dictionary<long, int>();
        DynamicBuffer<ContainedObjectsBuffer> inv = em.GetBuffer<ContainedObjectsBuffer>(e);
        for (int i = inv.Length - 1; i >= 0; i--)
        {
            ContainedObjectsBuffer slot = inv[i];
            ObjectDataCD od = slot.objectData;
            if (od.objectID == ObjectID.None)
            {
                continue;
            }
            int id = (int)od.objectID;
            long key = ((long)id << 32) | (uint)od.variation;
            int left;
            if (!drop.TryGetValue(key, out left) || left <= 0)
            {
                continue;
            }
            int take;
            if (g.IsStackable(id))
            {
                if (od.amount <= 0)
                {
                    continue;
                }
                take = Math.Min(left, od.amount);
                od.amount -= take;
                slot.objectData = od;
                inv[i] = od.amount > 0 ? slot : default(ContainedObjectsBuffer);
            }
            else
            {
                take = 1;
                inv[i] = default(ContainedObjectsBuffer);
            }
            drop[key] = left - take;
            int t;
            taken.TryGetValue(key, out t);
            taken[key] = t + take;
        }
        StringBuilder sb = new StringBuilder();
        AppendTokens(sb, taken);
        return sb.ToString();
    }

    // Items (with the surplus count) that "more" has above "less".
    private static string Extra(Dictionary<long, int> more, Dictionary<long, int> less)
    {
        Dictionary<long, int> d = new Dictionary<long, int>();
        foreach (KeyValuePair<long, int> kv in more)
        {
            int v;
            less.TryGetValue(kv.Key, out v);
            if (kv.Value > v)
            {
                d[kv.Key] = kv.Value - v;
            }
        }
        StringBuilder sb = new StringBuilder();
        AppendTokens(sb, d);
        return sb.ToString();
    }

    private static void AppendTokens(StringBuilder sb, Dictionary<long, int> d)
    {
        List<long> keys = new List<long>(d.Keys);
        keys.Sort();
        CKGuard g = CKGuard.Instance;
        for (int i = 0; i < keys.Count; i++)
        {
            long key = keys[i];
            int id = (int)(key >> 32);
            int variation = (int)(uint)(key & 0xFFFFFFFFL);
            bool stack = g == null || g.IsStackable(id); // also writes the "item" dictionary line
            if (i > 0)
            {
                sb.Append(',');
            }
            sb.Append(id);
            if (variation != 0)
            {
                sb.Append('.').Append(variation);
            }
            sb.Append(stack ? ':' : '#').Append(d[key]);
        }
    }

    private static int SoulMask(DynamicBuffer<CollectedSoulsBuffer> souls)
    {
        int mask = 0;
        for (int i = 0; i < souls.Length; i++)
        {
            int id = (int)souls[i].soulId;
            if (id > 0 && id < 31)
            {
                mask |= 1 << id;
            }
        }
        return mask;
    }

    private static int Level(int skill, int xp)
    {
        try
        {
            return SkillExtensions.GetLevelFromSkill((SkillID)skill, xp);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static long Now()
    {
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    private void Err(string msg)
    {
        if (_errors >= 20)
        {
            return;
        }
        _errors++;
        Debug.Log(Prefix + "t=" + Now() + " act=err msg=" + CKGuard.Pct(msg));
    }
}
