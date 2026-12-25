using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Fates;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using MoogleMap.Models;

namespace MoogleMap.Map;

public enum MarkerKind
{
    Party,
    Player,
    Enemy,
    /// <summary>Non-hostile battle NPCs: pets, chocobos, trust and duty support allies.</summary>
    Ally,
    Npc,
    Treasure,
    Aetheryte,
    Gathering,
    /// <summary>Anything else you can click: doors, exits, quest objects, cairns.</summary>
    Interactable,
    Quest,
    Flag,
    Fate,
    /// <summary>A waymark on the ground: A, B, C, D, 1 to 4.</summary>
    Waymark,
    /// <summary>A sign over a character: attack, bind, ignore, shapes.</summary>
    Sign,
    /// <summary>An NPC or object with a quest icon over it: a quest to take, an objective, a turn-in.</summary>
    QuestNpc,
}

public enum FateOutcome : byte
{
    /// <summary>Gone without an ending: out of range, or the zone changed.</summary>
    Vanished,
    Completed,
    Failed,
}

/// <summary>Something that moves or comes and goes, in world space.</summary>
public struct LiveMarker
{
    public MarkerKind Kind;
    public Vector3 Position;
    public float Rotation;
    /// <summary>Hitbox for creatures, area radius for FATEs.</summary>
    public float Radius;
    public string? Name;
    /// <summary>Game icon to draw instead of a shape, or 0.</summary>
    public uint Icon;
    /// <summary>Enemies in combat, FATEs running.</summary>
    public bool Active;
    /// <summary>An enemy whose target is the player.</summary>
    public bool TargetsYou;
    /// <summary>An enemy big enough to be the duty's boss.</summary>
    public bool Boss;
    /// <summary>Party members: 1 tank, 2 melee, 3 ranged, 4 healer, 0 unknown.</summary>
    public byte Role;
    /// <summary>Party members: job abbreviation, like WAR or WHM.</summary>
    public string? Job;
    /// <summary>Party members: health from 0 to 1.</summary>
    public float Health;
    /// <summary>Party members: knocked out.</summary>
    public bool Dead;
    /// <summary>Party members: knocked out, with a raise waiting for them to accept.</summary>
    public bool Raised;
    /// <summary>FATEs: completion from 0 to 1.</summary>
    public float Progress;
    /// <summary>FATEs: seconds left, or a negative number when there's no clock.</summary>
    public long Remaining;
    /// <summary>FATEs: seconds since it first appeared, for its entrance.</summary>
    public float Age;
    /// <summary>FATEs: how far through its exit it is, 0 to 1, or a negative number while it's still on.</summary>
    public float Leaving;
    /// <summary>FATEs leaving: how it ended.</summary>
    public FateOutcome Outcome;
    /// <summary>FATEs: a critical engagement rather than a FATE.</summary>
    public bool Engagement;
}

/// <summary>
/// Collects what to show on the map once per framework tick. Only things the game itself shows
/// are collected: untargetable objects (hidden traps, invisible triggers) are skipped.
/// </summary>
public sealed class LiveMarkers
{
    private List<LiveMarker> building = new(256);
    private List<LiveMarker> ready = new(256);

    public IReadOnlyList<LiveMarker> All => ready;

    /// <summary>
    /// Where characters are standing this tick, whether or not they're shown: anywhere a person,
    /// NPC or minion stands is walkable, which is what the explorer grows from. Gathered a few
    /// times a second, and empty on the ticks in between.
    /// </summary>
    public List<Vector3> Seeds { get; } = new(256);

    public Vector3? PlayerPosition { get; private set; }
    public float PlayerRotation { get; private set; }
    /// <summary>The player's health from 0 to 1, or null when not known.</summary>
    public float? PlayerHealth { get; private set; }

    /// <summary>Where the player's current target is, and how big, whatever kind of thing it is.</summary>
    public (Vector3 Position, float Radius)? Target { get; private set; }

    /// <summary>Positions of every object by id this tick, to put signs over the right characters.</summary>
    private readonly Dictionary<ulong, Vector3> positions = new(512);
    private uint[]? waymarkIcons;
    private uint[]? signIcons;

    /// <summary>Seconds a FATE's exit takes on the map.</summary>
    public const float FateExit = 1.1f;

    /// <summary>
    /// FATEs seen on the last tick, with when each first showed up. Critical engagements share the
    /// list, keyed above <see cref="EngagementKey"/> so their ids can't clash with a FATE's.
    /// </summary>
    private readonly Dictionary<uint, (LiveMarker Marker, double Since)> fates = new();
    /// <summary>FATEs on their way out, kept a moment longer so they can leave gracefully.</summary>
    private readonly List<(LiveMarker Marker, double Since)> leaving = [];
    private readonly HashSet<uint> seenThisTick = [];
    private const uint EngagementKey = 0x10000;

    /// <summary>Seconds between gathering seeds.</summary>
    private const double SeedInterval = 0.25;
    private double seedsAt;

    private bool collecting;
    private double fatesSince;

    /// <summary>Parsed object names, and when each expires. Parsing them every frame is slow in cities.</summary>
    private readonly Dictionary<(nint Address, ulong Id), (string Name, double Until)> names = new();
    private const double NameLifetime = 5.0;
    private const double EmptyNameLifetime = 0.5;
    private const int MaxNames = 2048;

    private static readonly Dictionary<uint, (byte Role, string Name)> Jobs = new();

    /// <param name="collect">Whether the map is showing. If not, only the player and the seeds are updated.</param>
    public void Update(Configuration config, MapInfo? map, double now, bool collect)
    {
        Seeds.Clear();

        var me = Plugin.ObjectTable.LocalPlayer;
        PlayerPosition = me?.Position;
        PlayerRotation = me?.Rotation ?? 0f;
        PlayerHealth = me is { MaxHp: > 0 } ? Math.Clamp(me.CurrentHp / (float)me.MaxHp, 0f, 1f) : null;

        var seeding = now >= seedsAt;
        if (seeding) seedsAt = now + SeedInterval;

        if (!collect)
        {
            if (collecting)
            {
                collecting = false;
                ready.Clear();
                fates.Clear();
                leaving.Clear();
                Target = null;
            }

            if (seeding && me is not null)
                foreach (var obj in Plugin.ObjectTable)
                    if (obj is not null && obj.Address != me.Address && Stands(obj.ObjectKind))
                        Seeds.Add(obj.Position);
            return;
        }

        // FATEs already running when the map opens don't play their entrance.
        fatesSince = collecting ? now : now - 60.0;
        collecting = true;
        building.Clear();
        positions.Clear();
        if (names.Count > MaxNames) names.Clear();

        var target = Plugin.TargetManager.Target;
        Target = target is null ? null : (target.Position, target.HitboxRadius);

        // In duties, an enemy with many times the player's health is a boss. Trash sits at a few
        // times a tank's health and bosses at tens of times, so the line falls cleanly between them,
        // whatever the level, without relying on undocumented sheet fields.
        var bossHp = me is not null && map?.IsDuty == true ? (ulong)me.MaxHp * BossHealthRatio : ulong.MaxValue;

        if (me is not null)
        {
            positions[me.GameObjectId] = me.Position;
            foreach (var obj in Plugin.ObjectTable)
            {
                if (obj is null || obj.Address == me.Address) continue;
                positions[obj.GameObjectId] = obj.Position;
                if (seeding && Stands(obj.ObjectKind))
                    Seeds.Add(obj.Position);
                if (Classify(config, obj, me.GameObjectId, bossHp, now) is { } marker)
                    building.Add(marker);
            }
        }

        if ((config.ShowWaymarks || config.ShowSigns) && !Loading())
            AddMarkings(config);

        if (config.ShowFates)
            AddFates(now);
        else
        {
            fates.Clear();
            leaving.Clear();
        }

        // The map agent rebuilds its markers while a zone loads; reading them then reads freed memory.
        if (map is not null && (config.ShowQuestMarkers || config.ShowFlag) && !Loading())
            AddAgentMarkers(config, map);

        (building, ready) = (ready, building);
    }

    public void Clear()
    {
        building.Clear();
        ready.Clear();
        Seeds.Clear();
        positions.Clear();
        fates.Clear();
        leaving.Clear();
        names.Clear();
        PlayerPosition = null;
        Target = null;
    }

    /// <summary>How many times the player's health an enemy needs to count as a boss.</summary>
    private const uint BossHealthRatio = 15;

    private static bool Stands(ObjectKind kind)
        => kind is ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Retainer or ObjectKind.Companion;

    private string NameOf(IGameObject obj, double now)
    {
        var key = (obj.Address, obj.GameObjectId);
        if (names.TryGetValue(key, out var known) && now < known.Until) return known.Name;

        var name = obj.Name.TextValue;
        names[key] = (name, now + (name.Length > 0 ? NameLifetime : EmptyNameLifetime));
        return name;
    }

    private LiveMarker? Classify(Configuration config, IGameObject obj, ulong me, ulong bossHp, double now)
    {
        var kind = obj.ObjectKind;

        if (kind == ObjectKind.Pc)
        {
            if (obj is not ICharacter pc) return null;
            var party = (pc.StatusFlags & (StatusFlags.PartyMember | StatusFlags.AllianceMember)) != 0;
            if (party ? !config.ShowParty : !config.ShowPlayers) return null;
            return party ? WithJob(Make(MarkerKind.Party, obj), pc) : Make(MarkerKind.Player, obj);
        }

        // Anything below must be something you can actually see and click.
        if (!obj.IsTargetable) return null;

        // NPCs and objects with a quest icon over their heads, shown with that icon. Players are
        // left out (theirs is an online status) and so are enemies.
        if (config.ShowQuestNpcs && kind is ObjectKind.EventNpc or ObjectKind.EventObj or ObjectKind.BattleNpc
            && (kind != ObjectKind.BattleNpc || obj is IBattleNpc { StatusFlags: var flags } && (flags & StatusFlags.Hostile) == 0)
            && NamePlateIcon(obj) is var questIcon and not 0)
        {
            var q = Make(MarkerKind.QuestNpc, obj, config.NpcNames ? NameOf(obj, now) : null);
            q.Icon = questIcon;
            return q;
        }

        switch (kind)
        {
            case ObjectKind.BattleNpc when obj is IBattleNpc npc:
                if (npc.IsDead || npc.MaxHp == 0) return null;

                var hostile = (npc.StatusFlags & StatusFlags.Hostile) != 0;
                if (hostile && npc.BattleNpcKind == BattleNpcSubKind.Combatant)
                {
                    if (!config.ShowEnemies) return null;
                    var boss = config.BossSpotlight && npc.MaxHp >= bossHp;
                    var m = Make(MarkerKind.Enemy, obj, boss || config.EnemyNames ? NameOf(obj, now) : null);
                    m.Active = (npc.StatusFlags & StatusFlags.InCombat) != 0;
                    m.TargetsYou = npc.TargetObjectId == me;
                    m.Health = Math.Clamp(npc.CurrentHp / (float)npc.MaxHp, 0f, 1f);
                    m.Boss = boss;
                    return m;
                }

                if (npc.BattleNpcKind == BattleNpcSubKind.NpcPartyMember)
                    return config.ShowParty ? WithJob(Make(MarkerKind.Party, obj), npc) : null;

                // Pets and chocobos crowd the map for nothing; other friendly fighters stay.
                if (npc.BattleNpcKind is BattleNpcSubKind.Pet or BattleNpcSubKind.Buddy) return null;
                return config.ShowNpcs ? Make(MarkerKind.Ally, obj) : null;

            case ObjectKind.EventNpc:
                return config.ShowNpcs ? Make(MarkerKind.Npc, obj, config.NpcNames ? NameOf(obj, now) : null) : null;

            case ObjectKind.Treasure:
                return config.ShowObjects ? Make(MarkerKind.Treasure, obj, config.ObjectNames ? NameOf(obj, now) : null) : null;

            case ObjectKind.Aetheryte:
                return config.ShowObjects ? Make(MarkerKind.Aetheryte, obj, config.ObjectNames ? NameOf(obj, now) : null) : null;

            case ObjectKind.GatheringPoint:
                return config.ShowGathering ? Make(MarkerKind.Gathering, obj, config.ObjectNames ? NameOf(obj, now) : null) : null;

            case ObjectKind.EventObj:
                // Nameless event objects are triggers and scenery, not things worth a marker.
                if (!config.ShowObjects) return null;
                var name = NameOf(obj, now);
                return name.Length > 0 ? Make(MarkerKind.Interactable, obj, name) : null;
        }

        return null;
    }

    /// <summary>The icon the game shows over an object's head, or 0. A plain value read from the object itself.</summary>
    private static unsafe uint NamePlateIcon(IGameObject obj)
    {
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
        return native is null ? 0 : native->NamePlateIconId;
    }

    /// <summary>The steps of one accepted quest or leve, all named after it.</summary>
    private void AddObjectives(in MarkerInfo info, MapInfo map, int start, bool leve)
    {
        if (info.ObjectiveId == 0 || !info.ShouldRender) return;
        var name = leve ? LeveName(info.ObjectiveId) : QuestName(info.ObjectiveId);
        foreach (var data in info.MarkerData)
            AddObjective(data, map, start, name);
    }

    /// <summary>
    /// Adds one objective on this map, unless the same one is already there: a quest step can be
    /// in both the quest list and the event markers.
    /// </summary>
    private void AddObjective(in MapMarkerData data, MapInfo map, int start, string? name)
    {
        if (data.MapId != map.RowId || data.IconId == 0) return;

        for (var i = start; i < building.Count; i++)
        {
            var known = building[i];
            if (known.Icon == data.IconId && Vector3.DistanceSquared(known.Position, data.Position) < 1f)
                return;
        }

        building.Add(new LiveMarker
        {
            Kind = MarkerKind.Quest,
            Position = data.Position,
            Radius = data.Radius,
            Icon = data.IconId,
            Name = name,
        });
    }

    /// <summary>
    /// The name for an event marker. Their ids aren't only quests (FATEs, leves and events use
    /// their own numbering), so one is only named when it's a quest the player has accepted;
    /// anything else is left unnamed rather than given some unrelated quest's name.
    /// </summary>
    private static unsafe string? EventName(uint objective)
    {
        var id = objective >= 0x10000 ? objective - 0x10000 : objective;
        if (id == 0 || id > ushort.MaxValue) return null;
        var quests = FFXIVClientStructs.FFXIV.Client.Game.QuestManager.Instance();
        return quests is not null && quests->IsQuestAccepted((ushort)id) ? QuestName(objective) : null;
    }

    /// <summary>Quest names by id, read once from the Quest sheet.</summary>
    private static readonly Dictionary<uint, string?> QuestNames = new();
    /// <summary>Leve names by id, read once from the Leve sheet.</summary>
    private static readonly Dictionary<uint, string?> LeveNames = new();

    /// <summary>A quest's name. Quest rows start at 65536, and the id may come with or without that offset.</summary>
    private static string? QuestName(uint quest)
    {
        if (quest == 0) return null;
        if (QuestNames.TryGetValue(quest, out var known)) return known;

        var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Quest>().GetRowOrDefault(quest < 0x10000 ? quest + 0x10000 : quest);
        var name = row?.Name.ToString();
        return QuestNames[quest] = string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string? LeveName(uint leve)
    {
        if (leve == 0) return null;
        if (LeveNames.TryGetValue(leve, out var known)) return known;

        var name = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Leve>().GetRowOrDefault(leve)?.Name.ToString();
        return LeveNames[leve] = string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>Adds the role, job abbreviation and health of a party member.</summary>
    private static LiveMarker WithJob(LiveMarker marker, ICharacter character)
    {
        marker.Health = character.MaxHp > 0 ? Math.Clamp(character.CurrentHp / (float)character.MaxHp, 0f, 1f) : 1f;
        marker.Dead = character.IsDead || (character.MaxHp > 0 && character.CurrentHp == 0);

        // Raise (148, and 1140 in some duties): already being brought back, no need to raise again.
        if (marker.Dead && character is IBattleChara fighter)
        {
            foreach (var status in fighter.StatusList)
            {
                if (status.StatusId is not (148 or 1140)) continue;
                marker.Raised = true;
                break;
            }
        }

        var id = character.ClassJob.RowId;
        if (!Jobs.TryGetValue(id, out var job))
            Jobs[id] = job = character.ClassJob.ValueNullable is { } row ? (row.Role, row.Abbreviation.ToString()) : ((byte)0, string.Empty);
        marker.Role = job.Role;
        marker.Job = job.Name;

        return marker;
    }

    private static LiveMarker Make(MarkerKind kind, IGameObject obj, string? name = null) => new()
    {
        Kind = kind,
        Position = obj.Position,
        Rotation = obj.Rotation,
        Radius = obj.HitboxRadius,
        Name = name,
    };

    /// <summary>
    /// Running FATEs, plus the ones that just ended, kept for a moment so they can leave the map
    /// with a flourish for a win, a wilt for a failure, or a plain fade when they just drop out.
    /// </summary>
    private void AddFates(double now)
    {
        seenThisTick.Clear();

        foreach (var fate in Plugin.FateTable)
        {
            if (fate is null) continue;
            var id = fate.FateId;

            if (fate.State is FateState.Ending or FateState.Ended or FateState.Failed)
            {
                if (fates.Remove(id, out var ended))
                    Leave(ended.Marker, fate.State == FateState.Failed ? FateOutcome.Failed : FateOutcome.Completed, now);
                continue;
            }

            if (fate.State is not (FateState.Running or FateState.Preparing)) continue;

            seenThisTick.Add(id);
            var since = fates.TryGetValue(id, out var known) ? known.Since : fatesSince;
            var marker = new LiveMarker
            {
                Kind = MarkerKind.Fate,
                Position = fate.Position,
                Radius = fate.Radius,
                Icon = fate.MapIconId != 0 ? fate.MapIconId : fate.IconId,
                Active = fate.State == FateState.Running,
                Progress = fate.Progress / 100f,
                Remaining = fate.State == FateState.Running ? fate.TimeRemaining : -1,
                Age = (float)(now - since),
                Leaving = -1f,
            };

            fates[id] = (marker, since);
            building.Add(marker);
        }

        if (!Loading())
            AddEngagements(now);

        // Gone from the table without an ending we saw: out of range, or finished between ticks.
        if (fates.Count > seenThisTick.Count)
        {
            foreach (var id in new List<uint>(fates.Keys))
            {
                if (seenThisTick.Contains(id)) continue;
                var last = fates[id].Marker;
                Leave(last, last.Progress >= 0.999f ? FateOutcome.Completed : FateOutcome.Vanished, now);
                fates.Remove(id);
            }
        }

        for (var i = 0; i < leaving.Count; i++)
        {
            var (marker, since) = leaving[i];
            var t = (float)((now - since) / FateExit);
            if (t >= 1f)
            {
                leaving.RemoveAt(i--);
                continue;
            }

            marker.Leaving = t;
            building.Add(marker);
        }
    }

    /// <summary>
    /// Critical engagements in the Occult Crescent and Bozja: not FATEs to the game, so they're not
    /// in the FATE table, but they come and go the same way and are shown as one.
    /// </summary>
    private unsafe void AddEngagements(double now)
    {
        DynamicEventContainer* container = null;
        var crescent = PublicContentOccultCrescent.GetInstance();
        if (crescent is not null) container = &crescent->DynamicEventContainer;
        else
        {
            var bozja = PublicContentBozja.GetInstance();
            if (bozja is not null) container = &bozja->DynamicEventContainer;
        }
        if (container is null) return;

        foreach (ref readonly var ev in container->Events)
        {
            if (ev.DynamicEventId == 0) continue;
            var id = EngagementKey + ev.DynamicEventId;

            if (ev.State == DynamicEventState.Inactive)
            {
                if (fates.Remove(id, out var ended))
                    Leave(ended.Marker, ev.Progress >= 100 || ended.Marker.Progress >= 0.999f ? FateOutcome.Completed : FateOutcome.Vanished, now);
                continue;
            }

            ref readonly var data = ref ev.MapMarker;
            seenThisTick.Add(id);
            var since = fates.TryGetValue(id, out var known) ? known.Since : fatesSince;
            var marker = new LiveMarker
            {
                Kind = MarkerKind.Fate,
                Engagement = true,
                Position = data.Position,
                Radius = data.Radius,
                Icon = data.IconId,
                Active = ev.State == DynamicEventState.Battle,
                Progress = ev.Progress / 100f,
                // Signing up and the battle each run on their own clock.
                Remaining = ev.SecondsLeft > 0 ? ev.SecondsLeft : -1,
                Age = (float)(now - since),
                Leaving = -1f,
            };

            fates[id] = (marker, since);
            building.Add(marker);
        }
    }

    /// <summary>On a zone change: FATEs left behind don't get an exit on a map they're not on.</summary>
    public void ForgetFates()
    {
        fates.Clear();
        leaving.Clear();
        names.Clear();
    }

    private void Leave(LiveMarker marker, FateOutcome outcome, double now)
    {
        marker.Outcome = outcome;
        marker.Leaving = 0f;
        if (outcome == FateOutcome.Completed) marker.Progress = 1f;
        leaving.Add((marker, now));
    }

    /// <summary>Waymarks on the ground and signs over characters, from the game's marking controller.</summary>
    private unsafe void AddMarkings(Configuration config)
    {
        var marking = FFXIVClientStructs.FFXIV.Client.Game.UI.MarkingController.Instance();
        if (marking is null) return;

        waymarkIcons ??= LoadWaymarkIcons();
        signIcons ??= LoadSignIcons();

        if (config.ShowWaymarks)
        {
            var field = marking->FieldMarkers;
            for (var i = 0; i < field.Length && i < waymarkIcons.Length; i++)
            {
                if (!field[i].Active) continue;
                building.Add(new LiveMarker { Kind = MarkerKind.Waymark, Position = field[i].Position, Icon = waymarkIcons[i] });
            }
        }

        if (config.ShowSigns)
        {
            var signs = marking->Markers;
            for (var i = 0; i < signs.Length && i < signIcons.Length; i++)
            {
                ulong id = signs[i];
                if (id == 0 || id == 0xE0000000 || !positions.TryGetValue(id, out var at)) continue;
                building.Add(new LiveMarker { Kind = MarkerKind.Sign, Position = at, Icon = signIcons[i] });
            }
        }
    }

    /// <summary>Map icons of waymarks A to 4, in the order the marking controller keeps them.</summary>
    private static uint[] LoadWaymarkIcons()
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.FieldMarker>();
        var icons = new List<uint>();
        for (var row = 1u; row <= 8; row++)
            icons.Add(sheet.GetRowOrDefault(row) is { } r ? (r.MapIcon != 0 ? r.MapIcon : r.UiIcon) : 0u);
        return [.. icons];
    }

    /// <summary>Icons of the character signs, in the order the marking controller keeps them.</summary>
    private static uint[] LoadSignIcons()
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Marker>();
        var icons = new List<uint>();
        for (var row = 1u; row <= 17; row++)
            icons.Add(sheet.GetRowOrDefault(row) is { } r ? (uint)Math.Max(0, r.Icon) : 0u);
        return [.. icons];
    }

    private static bool Loading()
        => Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51];

    /// <summary>
    /// Quest objectives and the flag. Objectives come from two places: the map agent's event
    /// markers (single spots, FATEs, events), and the game's list of accepted quests, which also
    /// holds the areas to hunt or gather in. Leves are kept alongside quests and come the same way.
    /// </summary>
    private unsafe void AddAgentMarkers(Configuration config, MapInfo map)
    {
        var agent = AgentMap.Instance();
        if (agent is null) return;

        if (config.ShowQuestMarkers)
        {
            var start = building.Count;

            // The quest list first: it knows which quest each step belongs to, so where a step is
            // in both, its name comes from here.
            var quests = FFXIVClientStructs.FFXIV.Client.Game.UI.Map.Instance();
            if (quests is not null)
            {
                foreach (ref readonly var quest in quests->QuestMarkers)
                    AddObjectives(quest, map, start, leve: false);
                foreach (ref readonly var leve in quests->LevequestMarkers)
                    AddObjectives(leve, map, start, leve: true);
                AddObjectives(quests->ActiveLevequestMarker, map, start, leve: true);
            }

            // Only plain values are copied out. The tooltip text is a pointer into memory the game
            // frees and reuses as it rebuilds markers, so it's never followed.
            if (agent->CurrentMapId == map.RowId)
                foreach (var data in agent->EventMarkers)
                    AddObjective(data, map, start, EventName(data.ObjectiveId));
        }

        if (agent->CurrentMapId != map.RowId) return;

        if (config.ShowFlag && agent->FlagMarkerCount > 0)
        {
            var flag = agent->FlagMapMarkers[0];
            if (flag.MapId == map.RowId)
            {
                building.Add(new LiveMarker
                {
                    Kind = MarkerKind.Flag,
                    Position = new Vector3(flag.XFloat, 0f, flag.YFloat),
                    Icon = flag.MapMarker.IconId != 0 ? flag.MapMarker.IconId : 60561u,
                });
            }
        }
    }
}
