using System;
using System.Collections.Generic;
using System.Text;
using PugMod;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using EntitiesHash128 = Unity.Entities.Hash128;

// CKGuard: server-only, log-only observer of player characters (Core Keeper 1.3.1.x).
//
// It adds no IRpcCommand, ghost component or prefab, so vanilla clients still connect.
// It changes nothing in the world. It only writes lines to the server log, and a host-side
// script compares them with per-character baselines.
//
// How the game behaves (decompiled 1.3.1.1, StartGameRPCSystem / PlayerDisconnectSystem /
// SerializeWorldSystem):
//  * A player entity (PlayerGhost.playerGuid = character GUID) is never destroyed on
//    disconnect. It gets the Disabled component, and the world save keeps its inventory
//    (ContainedObjectsBuffer). Skills, coins, souls and talents are NOT saved in the world.
//  * On join, the server re-enables that entity. It ALWAYS overwrites skills, coins, souls,
//    talents, conditions and character type with the client's data. It overwrites the
//    inventory only when the client's lastActiveSession differs from the entity's
//    PlayerLastSessionCD; otherwise vanilla logs "Skipping load inventory by
//    PlayerWasLastConnectedToThisServer". A character with no entity yet is created from
//    client data.
//  So "state while Disabled" is the server's own record, and "state right after it becomes
//  enabled" is what the client brought. This mod logs both.
//
// ---------------------------------------------------------------------------------------
// LOG FORMAT v1 (one Debug.Log call per line, so each line is a whole record)
//
//   [CKGuard] 1 <event> key=value key=value ...
//
//   * Match lines with:  grep -a '^\[CKGuard\] 1 '
//   * Tokens are separated by single spaces. Each token after <event> is key=value, and the
//     value never contains a space. Split on the FIRST '='.
//   * Text values (name, oname, msg) are percent-encoded UTF-8. The bytes A-Z a-z 0-9 - . _ ~
//     are kept as they are, and every other byte becomes %XX (uppercase hex). An empty
//     string gives an empty value ("name=").
//     bash decode:  printf '%b' "${v//%/\\x}"
//   * A list is comma-separated. An empty list gives an empty value. "?" means unknown or
//     not available.
//   * t = UTC unix seconds when the line was written.
//
// Events
//   hello   t ver poll snap                 mod loaded
//   world   t sess chars                    server world finished loading; sess = new random
//                                           id per server run, chars = player entities
//   item    t id name rarity lvl type stack known
//                                           dictionary entry, written the first time an
//                                           ObjectID is seen in this run (before any line
//                                           that uses it). rarity: -1 Poor, 0 Common,
//                                           1 Uncommon, 2 Rare, 3 Epic, 4 Legendary.
//                                           lvl = base item level. type = ObjectType name.
//                                           stack = 1 if stackable.
//   stored  <char fields>                   offline character found in the world save at
//                                           startup. Items only; stats are "?" because
//                                           they are not in the save.
//   join    <char fields> pre inv gain skillup
//                                           entity became enabled; state is what the client
//                                           brought (after the server applied it)
//   snap    <char fields>                   online, at most every 60 s, only if something
//                                           changed
//   leave   <char fields> [why] [stale=1] [gone=1]
//                                           entity became disabled (fresh read of the
//                                           entity), or the world/mod is going away.
//                                           stale=1: values are from the last snap/join.
//   gone    t cid                           an offline character entity disappeared
//   err     t msg                           exception (at most 20 per run)
//
// <char fields> (always in this order; items is always last)
//   t cid name sid plat oname ctype lv xp coins souls slots ih items
//   cid   32 hex chars, PlayerGhost.playerGuid (character GUID). Stable across sessions;
//         two characters of one Steam account have different cids.
//   name  character name.   oname  platform (Steam) display name.
//   sid   PlayerGhost.onlineId, as reported by the client (0 for entities loaded from the
//         save). The authenticated Steam ID is only in vanilla lines ("Connected to
//         userid:<conn>" followed by "Successful authentication from userid: <steamid>").
//   plat  platform byte.    ctype  0 Standard, 1 Hardcore, 2 Casual.
//   lv    12 skill levels; xp  12 raw skill values. Order: Mining, Running, Melee,
//         Vitality, Crafting, Range, Gardening, Fishing, Cooking, Magic, Summoning,
//         Explosives.
//   coins CoinAmountCD.     souls  collected SoulIDs (1..6).
//   slots used/total inventory slots (inventory, equipment, pouches, presets all live in
//         one buffer).
//   ih    8-hex FNV-1a hash of the item multiset; equal ih means equal items.
//   items sorted multiset, aggregated over all slots:
//           <id>[.<variation>]:<sum of amounts>   for stackable items
//           <id>[.<variation>]#<number of slots>  for non-stackable items (their amount
//                                                  is durability, fullness or pet XP)
//         For upgradeable gear, variation is the upgrade level (0 = base lvl from "item").
//
// join extras
//   pre     state the mod had before this join: none (never seen in this run, e.g. a new
//           character), stored (world save), leave (left earlier in this run)
//   inv     same | changed | ?   compared with "pre". "changed" means the server loaded
//           the inventory from the client (session mismatch) and it differs.
//   gain    items with a higher count than "pre", e.g. 8411#+1,110:+500 (empty = none,
//           ? = no pre)
//   skillup skills whose raw value is higher than "pre", <skillIndex>:+<delta> (? when
//           "pre" has no stats, e.g. pre=stored)
// ---------------------------------------------------------------------------------------
public class CKGuard : IMod
{
    private const string Prefix = "[CKGuard] 1 ";
    private const string ModVersion = "0.4.0";

    internal static CKGuard Instance;
    private const float PollSeconds = 1f;
    private const float SnapSeconds = 60f;
    private const int SkillCount = (int)SkillID.NUM_SKILLS;
    private const int MaxErrorLines = 20;

    private static readonly char[] HexDigits = "0123456789ABCDEF".ToCharArray();

    private sealed class Snapshot
    {
        public Entity Connection;
        public FixedString32Bytes RawName;
        public FixedString32Bytes RawOnlineName;
        public string Name = "";
        public string OnlineName = "";
        public ulong Sid;
        public int Platform;
        public bool HasStats;
        public readonly int[] Xp = new int[SkillCount];
        public int Coins;
        public int SoulMask;
        public int CharType = -1;
        public readonly Dictionary<long, int> Items = new Dictionary<long, int>();
        public readonly List<long> Keys = new List<long>();
        public int SlotsUsed;
        public int SlotsTotal;
        public uint ItemsHash;
    }

    private sealed class Player
    {
        public EntitiesHash128 Guid;
        public string Cid;
        public Entity Entity;
        public bool Online;
        public bool HasState;
        public string Origin = "none";
        public int SeenGen;
        public float NextSnapAt;
        public Snapshot Last = new Snapshot();
        public Snapshot Scratch = new Snapshot();

        public void Swap()
        {
            Snapshot t = Last;
            Last = Scratch;
            Scratch = t;
        }
    }

    private struct ItemMeta
    {
        public bool Stackable;
        public bool Container;
    }

    private readonly Dictionary<EntitiesHash128, Player> _players = new Dictionary<EntitiesHash128, Player>();
    private readonly List<EntitiesHash128> _vanished = new List<EntitiesHash128>();
    private readonly Dictionary<int, ItemMeta> _meta = new Dictionary<int, ItemMeta>();
    private readonly StringBuilder _line = new StringBuilder(2048);
    private readonly StringBuilder _extra = new StringBuilder(256);

    private World _world;
    private EntityQuery _playerQuery;
    private EntityQuery _loadingDoneQuery;
    private EntityQuery _sessionQuery;
    private bool _ready;
    private int _gen;
    private float _nextPollAt;
    private int _errorLines;

    public void EarlyInit()
    {
    }

    public void Init()
    {
        Instance = this;
        Debug.Log(Prefix + "hello t=" + UnixNow() + " ver=" + ModVersion + " poll=" + PollSeconds + " snap=" + SnapSeconds);
    }

    public void Shutdown()
    {
        try
        {
            FlushOnline("shutdown");
        }
        catch (Exception e)
        {
            LogError(e);
        }
    }

    public void ModObjectLoaded(UnityEngine.Object obj)
    {
    }

    public bool CanBeUnloaded()
    {
        return true;
    }

    // Called every frame on the main thread by the mod loader. It does nothing until the
    // next poll is due, so there are no per-frame allocations.
    public void Update()
    {
        float now = Time.realtimeSinceStartup;
        if (now < _nextPollAt)
        {
            return;
        }
        _nextPollAt = now + PollSeconds;
        try
        {
            Poll(now);
        }
        catch (Exception e)
        {
            LogError(e);
        }
    }

    // API.Server.World dereferences Manager.ecs, which may not exist yet in early frames.
    private static World GetServerWorld()
    {
        try
        {
            return API.Server.World;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Poll(float now)
    {
        World world = GetServerWorld();
        if (world == null || !world.IsCreated)
        {
            if (_world != null)
            {
                DropWorld("world_gone");
            }
            return;
        }
        if (world != _world)
        {
            if (_world != null)
            {
                DropWorld("world_changed");
            }
            AttachWorld(world);
        }

        if (!_ready)
        {
            // Wait until the save has been loaded, so the stored lines show the saved inventories.
            if (_loadingDoneQuery.IsEmpty)
            {
                return;
            }
            _ready = true;
            EmitWorld();
        }

        EntityManager em = world.EntityManager;
        _gen++;
        NativeArray<Entity> entities = _playerQuery.ToEntityArray(Allocator.Temp);
        try
        {
            for (int i = 0; i < entities.Length; i++)
            {
                ProcessEntity(em, entities[i], now);
            }
        }
        finally
        {
            entities.Dispose();
        }
        SweepVanished();
    }

    private void AttachWorld(World world)
    {
        _world = world;
        _ready = false;
        EntityManager em = world.EntityManager;
        _playerQuery = em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new ComponentType[] { ComponentType.ReadOnly<PlayerGhost>() },
            Options = EntityQueryOptions.IncludeDisabledEntities,
        });
        _loadingDoneQuery = em.CreateEntityQuery(ComponentType.ReadOnly<InitialLoadingDoneCD>());
        _sessionQuery = em.CreateEntityQuery(ComponentType.ReadOnly<ServerSessionIdCD>());

        // CKBind must run in BeginSimulationSystemGroup before StartGameRPCSystem. The game does
        // not create systems from mod assemblies, so add it here. The world is still loading at
        // this point, so no player can have joined yet.
        try
        {
            CKBindSystem bind = world.GetOrCreateSystemManaged<CKBindSystem>();
            BeginSimulationSystemGroup group = world.GetExistingSystemManaged<BeginSimulationSystemGroup>();
            group.AddSystemToUpdateList(bind);
            Debug.Log(Prefix + "bind t=" + UnixNow() + " act=added");
        }
        catch (Exception e)
        {
            LogError(e);
        }
    }

    private void DropWorld(string reason)
    {
        FlushOnline(reason);
        _players.Clear();
        _world = null;
        _ready = false;
    }

    private void ProcessEntity(EntityManager em, Entity e, float now)
    {
        PlayerGhost ghost = em.GetComponentData<PlayerGhost>(e);
        bool online = !em.HasComponent<Disabled>(e);

        Player p;
        if (online && CKBindSystem.IsPending(ghost.playerGuid))
        {
            // CKBind restores this join on the next tick; log the join after that.
            if (_players.TryGetValue(ghost.playerGuid, out p))
            {
                p.SeenGen = _gen;
            }
            return;
        }
        if (!_players.TryGetValue(ghost.playerGuid, out p))
        {
            p = new Player
            {
                Guid = ghost.playerGuid,
                Cid = ghost.playerGuid.ToString(),
                Entity = e,
                SeenGen = _gen,
            };
            _players.Add(ghost.playerGuid, p);
            if (online)
            {
                Join(em, e, ghost, p, now);
            }
            else
            {
                Capture(em, e, ghost, p.Scratch, p.Last, false);
                p.Swap();
                p.HasState = true;
                p.Origin = "stored";
                EmitChar("stored", p, p.Last, null);
            }
            return;
        }

        p.SeenGen = _gen;
        p.Entity = e;
        if (online && !p.Online)
        {
            Join(em, e, ghost, p, now);
        }
        else if (!online && p.Online)
        {
            Leave(em, e, ghost, p);
        }
        else if (online)
        {
            if (ghost.connection != p.Last.Connection)
            {
                // Left and rejoined between two polls; we never saw the disabled state.
                p.Online = false;
                p.Origin = "leave";
                EmitChar("leave", p, p.Last, " stale=1");
                Join(em, e, ghost, p, now);
            }
            else if (now >= p.NextSnapAt)
            {
                Snap(em, e, ghost, p, now);
            }
        }
    }

    private void Join(EntityManager em, Entity e, in PlayerGhost ghost, Player p, float now)
    {
        Snapshot prev = p.Last;
        Snapshot cur = p.Scratch;
        Capture(em, e, ghost, cur, prev, true);

        _extra.Length = 0;
        _extra.Append(" pre=").Append(p.HasState ? p.Origin : "none");
        if (p.HasState)
        {
            _extra.Append(" inv=").Append(SameItems(prev, cur) ? "same" : "changed");
            _extra.Append(" gain=");
            AppendGains(_extra, prev, cur);
            _extra.Append(" skillup=");
            if (prev.HasStats)
            {
                AppendSkillUps(_extra, prev, cur);
            }
            else
            {
                _extra.Append('?');
            }
        }
        else
        {
            _extra.Append(" inv=? gain=? skillup=?");
        }

        p.Swap();
        p.HasState = true;
        p.Online = true;
        p.Origin = "join";
        p.NextSnapAt = now + SnapSeconds;
        EmitChar("join", p, p.Last, _extra.ToString());
    }

    private void Leave(EntityManager em, Entity e, in PlayerGhost ghost, Player p)
    {
        // PlayerDisconnectSystem only adds Disabled, so the entity still holds the final state.
        Capture(em, e, ghost, p.Scratch, p.Last, true);
        p.Swap();
        p.Online = false;
        p.Origin = "leave";
        EmitChar("leave", p, p.Last, null);
    }

    private void Snap(EntityManager em, Entity e, in PlayerGhost ghost, Player p, float now)
    {
        p.NextSnapAt = now + SnapSeconds;
        Capture(em, e, ghost, p.Scratch, p.Last, true);
        if (!Changed(p.Last, p.Scratch))
        {
            return;
        }
        p.Swap();
        p.Origin = "snap";
        EmitChar("snap", p, p.Last, null);
    }

    private void SweepVanished()
    {
        _vanished.Clear();
        foreach (KeyValuePair<EntitiesHash128, Player> kv in _players)
        {
            if (kv.Value.SeenGen != _gen)
            {
                _vanished.Add(kv.Key);
            }
        }
        for (int i = 0; i < _vanished.Count; i++)
        {
            Player p = _players[_vanished[i]];
            if (p.Online)
            {
                EmitChar("leave", p, p.Last, " gone=1 stale=1");
            }
            else
            {
                Debug.Log(Prefix + "gone t=" + UnixNow() + " cid=" + p.Cid);
            }
            _players.Remove(_vanished[i]);
        }
    }

    // Writes a final leave line for every online player. It reads the entity again if the
    // world is still alive; otherwise it repeats the last snapshot with stale=1.
    private void FlushOnline(string reason)
    {
        bool alive = _world != null && _world.IsCreated && _ready;
        foreach (KeyValuePair<EntitiesHash128, Player> kv in _players)
        {
            Player p = kv.Value;
            if (!p.Online)
            {
                continue;
            }
            bool fresh = false;
            if (alive)
            {
                try
                {
                    EntityManager em = _world.EntityManager;
                    if (em.Exists(p.Entity) && em.HasComponent<PlayerGhost>(p.Entity))
                    {
                        PlayerGhost ghost = em.GetComponentData<PlayerGhost>(p.Entity);
                        Capture(em, p.Entity, ghost, p.Scratch, p.Last, true);
                        p.Swap();
                        fresh = true;
                    }
                }
                catch (Exception)
                {
                    fresh = false;
                }
            }
            p.Online = false;
            p.Origin = "leave";
            EmitChar("leave", p, p.Last, fresh ? " why=" + reason : " why=" + reason + " stale=1");
        }
    }

    private void Capture(EntityManager em, Entity e, in PlayerGhost ghost, Snapshot s, Snapshot prev, bool withStats)
    {
        s.Connection = ghost.connection;
        s.Sid = ghost.onlineId;
        s.Platform = ghost.platform;

        FixedString32Bytes onlineName = ghost.onlineName;
        s.RawOnlineName = onlineName;
        s.OnlineName = onlineName == prev.RawOnlineName ? prev.OnlineName : Pct(onlineName.ToString());

        FixedString32Bytes name = default;
        if (em.HasComponent<PlayerCustomizationCD>(e))
        {
            name = em.GetComponentData<PlayerCustomizationCD>(e).customization.name;
        }
        s.RawName = name;
        s.Name = name == prev.RawName ? prev.Name : Pct(name.ToString());

        s.HasStats = withStats;
        Array.Clear(s.Xp, 0, SkillCount);
        s.Coins = 0;
        s.SoulMask = 0;
        s.CharType = -1;
        if (withStats)
        {
            if (em.HasComponent<SkillBuffer>(e))
            {
                DynamicBuffer<SkillBuffer> skills = em.GetBuffer<SkillBuffer>(e, true);
                int n = Math.Min(skills.Length, SkillCount);
                for (int i = 0; i < n; i++)
                {
                    s.Xp[i] = skills[i].Value;
                }
            }
            if (em.HasComponent<CoinAmountCD>(e))
            {
                s.Coins = em.GetComponentData<CoinAmountCD>(e).Value;
            }
            if (em.HasComponent<CollectedSoulsBuffer>(e))
            {
                DynamicBuffer<CollectedSoulsBuffer> souls = em.GetBuffer<CollectedSoulsBuffer>(e, true);
                for (int i = 0; i < souls.Length; i++)
                {
                    int id = (int)souls[i].soulId;
                    if (id > 0 && id < 31)
                    {
                        s.SoulMask |= 1 << id;
                    }
                }
            }
            if (em.HasComponent<CharacterTypeCD>(e))
            {
                s.CharType = (int)em.GetComponentData<CharacterTypeCD>(e).characterType;
            }
        }

        s.Items.Clear();
        s.Keys.Clear();
        s.SlotsUsed = 0;
        s.SlotsTotal = 0;
        if (em.HasComponent<ContainedObjectsBuffer>(e))
        {
            DynamicBuffer<ContainedObjectsBuffer> inv = em.GetBuffer<ContainedObjectsBuffer>(e, true);
            s.SlotsTotal = inv.Length;
            for (int i = 0; i < inv.Length; i++)
            {
                ObjectDataCD od = inv[i].objectData;
                if (od.objectID == ObjectID.None)
                {
                    continue;
                }
                s.SlotsUsed++;
                int id = (int)od.objectID;
                int add = Meta(id).Stackable ? od.amount : 1;
                long key = ((long)id << 32) | (uint)od.variation;
                int count;
                if (s.Items.TryGetValue(key, out count))
                {
                    s.Items[key] = count + add;
                }
                else
                {
                    s.Items.Add(key, add);
                    s.Keys.Add(key);
                }
            }
            s.Keys.Sort();
        }
        s.ItemsHash = HashItems(s);
    }

    private static bool Changed(Snapshot a, Snapshot b)
    {
        if (a.ItemsHash != b.ItemsHash || a.SlotsUsed != b.SlotsUsed || a.Coins != b.Coins
            || a.SoulMask != b.SoulMask || a.CharType != b.CharType || a.HasStats != b.HasStats
            || a.Sid != b.Sid || a.RawName != b.RawName)
        {
            return true;
        }
        for (int i = 0; i < SkillCount; i++)
        {
            if (a.Xp[i] != b.Xp[i])
            {
                return true;
            }
        }
        return false;
    }

    private static bool SameItems(Snapshot a, Snapshot b)
    {
        if (a.Keys.Count != b.Keys.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Keys.Count; i++)
        {
            long key = a.Keys[i];
            if (key != b.Keys[i] || a.Items[key] != b.Items[key])
            {
                return false;
            }
        }
        return true;
    }

    private static uint HashItems(Snapshot s)
    {
        uint h = 2166136261u;
        for (int i = 0; i < s.Keys.Count; i++)
        {
            long key = s.Keys[i];
            h = Fnv(h, (uint)(key >> 32));
            h = Fnv(h, (uint)key);
            h = Fnv(h, (uint)s.Items[key]);
        }
        return h;
    }

    private static uint Fnv(uint h, uint v)
    {
        for (int i = 0; i < 4; i++)
        {
            h ^= v & 0xFFu;
            h *= 16777619u;
            v >>= 8;
        }
        return h;
    }

    private void AppendGains(StringBuilder sb, Snapshot prev, Snapshot cur)
    {
        bool first = true;
        for (int i = 0; i < cur.Keys.Count; i++)
        {
            long key = cur.Keys[i];
            int now = cur.Items[key];
            int was;
            prev.Items.TryGetValue(key, out was);
            if (now <= was)
            {
                continue;
            }
            if (!first)
            {
                sb.Append(',');
            }
            first = false;
            AppendItemToken(sb, key, now - was, true);
        }
    }

    private static void AppendSkillUps(StringBuilder sb, Snapshot prev, Snapshot cur)
    {
        bool first = true;
        for (int i = 0; i < SkillCount; i++)
        {
            if (cur.Xp[i] <= prev.Xp[i])
            {
                continue;
            }
            if (!first)
            {
                sb.Append(',');
            }
            first = false;
            sb.Append(i).Append(":+").Append(cur.Xp[i] - prev.Xp[i]);
        }
    }

    private void AppendItemToken(StringBuilder sb, long key, int value, bool signed)
    {
        int id = (int)(key >> 32);
        int variation = (int)(uint)(key & 0xFFFFFFFFL);
        sb.Append(id);
        if (variation != 0)
        {
            sb.Append('.').Append(variation);
        }
        sb.Append(Meta(id).Stackable ? ':' : '#');
        if (signed)
        {
            sb.Append('+');
        }
        sb.Append(value);
    }

    private void EmitChar(string evt, Player p, Snapshot s, string extra)
    {
        StringBuilder sb = _line;
        sb.Length = 0;
        sb.Append(Prefix).Append(evt);
        sb.Append(" t=").Append(UnixNow());
        sb.Append(" cid=").Append(p.Cid);
        sb.Append(" name=").Append(s.Name);
        sb.Append(" sid=").Append(s.Sid);
        sb.Append(" plat=").Append(s.Platform);
        sb.Append(" oname=").Append(s.OnlineName);
        if (s.HasStats)
        {
            sb.Append(" ctype=").Append(s.CharType);
            sb.Append(" lv=");
            for (int i = 0; i < SkillCount; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(Level(i, s.Xp[i]));
            }
            sb.Append(" xp=");
            for (int i = 0; i < SkillCount; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append(s.Xp[i]);
            }
            sb.Append(" coins=").Append(s.Coins);
            sb.Append(" souls=");
            bool first = true;
            for (int id = 1; id < 31; id++)
            {
                if ((s.SoulMask & (1 << id)) == 0)
                {
                    continue;
                }
                if (!first)
                {
                    sb.Append(',');
                }
                first = false;
                sb.Append(id);
            }
        }
        else
        {
            sb.Append(" ctype=? lv=? xp=? coins=? souls=?");
        }
        sb.Append(" slots=").Append(s.SlotsUsed).Append('/').Append(s.SlotsTotal);
        sb.Append(" ih=").Append(s.ItemsHash.ToString("x8"));
        if (extra != null)
        {
            sb.Append(extra);
        }
        sb.Append(" items=");
        for (int i = 0; i < s.Keys.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            long key = s.Keys[i];
            AppendItemToken(sb, key, s.Items[key], false);
        }
        Debug.Log(sb.ToString());
    }

    private void EmitWorld()
    {
        string sess = "?";
        if (_sessionQuery.CalculateEntityCount() == 1)
        {
            sess = _sessionQuery.GetSingleton<ServerSessionIdCD>().Value.ToString();
        }
        Debug.Log(Prefix + "world t=" + UnixNow() + " sess=" + sess + " chars=" + _playerQuery.CalculateEntityCount());
    }

    internal bool IsStackable(int id)
    {
        return Meta(id).Stackable;
    }

    // Bags and pouches add inventory slots.
    internal bool IsContainer(int id)
    {
        return Meta(id).Container;
    }

    // Item metadata from PugDatabase, cached per ObjectID. On a cache miss it also writes the
    // "item" dictionary line, so the host can resolve names and tiers.
    private ItemMeta Meta(int id)
    {
        ItemMeta meta;
        if (_meta.TryGetValue(id, out meta))
        {
            return meta;
        }
        meta.Stackable = true;
        bool known = false;
        int rarity = 0;
        int level = 0;
        string type = "?";
        try
        {
            ObjectInfo info = PugDatabase.GetObjectInfo((ObjectID)id, 0);
            if (info != null)
            {
                known = true;
                meta.Stackable = info.isStackable;
                meta.Container = info.objectType == ObjectType.Bag || info.objectType == ObjectType.Pouch;
                rarity = (int)info.rarity;
                level = info.level;
                type = info.objectType.ToString();
            }
        }
        catch (Exception)
        {
            known = false;
        }
        _meta.Add(id, meta);

        string name = ((ObjectID)id).ToString();
        if (name.Length == 0 || name[0] == '-' || (name[0] >= '0' && name[0] <= '9'))
        {
            name = "?";
        }
        Debug.Log(Prefix + "item t=" + UnixNow() + " id=" + id + " name=" + Pct(name)
            + " rarity=" + (known ? rarity.ToString() : "?") + " lvl=" + (known ? level.ToString() : "?")
            + " type=" + Pct(type) + " stack=" + (meta.Stackable ? "1" : "0") + " known=" + (known ? "1" : "0"));
        return meta;
    }

    private static int Level(int skill, int xp)
    {
        try
        {
            return SkillExtensions.GetLevelFromSkill((SkillID)skill, xp);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static long UnixNow()
    {
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    internal static string Pct(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "";
        }
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        StringBuilder sb = new StringBuilder(bytes.Length * 3);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte c = bytes[i];
            bool keep = (c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'a' && c <= (byte)'z')
                || (c >= (byte)'0' && c <= (byte)'9') || c == (byte)'-' || c == (byte)'.'
                || c == (byte)'_' || c == (byte)'~';
            if (keep)
            {
                sb.Append((char)c);
            }
            else
            {
                sb.Append('%').Append(HexDigits[c >> 4]).Append(HexDigits[c & 15]);
            }
        }
        return sb.ToString();
    }

    private void LogError(Exception e)
    {
        if (_errorLines >= MaxErrorLines)
        {
            return;
        }
        _errorLines++;
        Debug.Log(Prefix + "err t=" + UnixNow() + " msg=" + Pct(e.ToString()));
    }
}
