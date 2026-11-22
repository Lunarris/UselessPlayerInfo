using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using UselessPlayerInfo.Objects;

namespace UselessPlayerInfo.Functions;

internal sealed class TargetWatch : IDisposable
{
    private const float TargetRange = 50f;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);

    private readonly Configuration config;
    private readonly List<Watcher> watchers = new();
    private readonly HashSet<(string Name, uint WorldId)> hidden = new();
    private readonly HashSet<Watcher> targetable = new();
    private readonly HashSet<Watcher> targeting = new();
    private Dictionary<ulong, Seen> seen = new();
    private Dictionary<ulong, Seen> seenNext = new();
    private DateTime nextCheck = DateTime.MinValue;

    public IReadOnlyList<Watcher> Watchers => watchers;
    public int HiddenCount => hidden.Count;
    public int TargetingNow => watchers.Count(w => w.IsTargeting);

    public event Action<Watcher>? StartedTargeting;

    public TargetWatch(Configuration config)
    {
        this.config = config;
        Plugin.Framework.Update += OnUpdate;
        Plugin.ClientState.Logout += OnLogout;
        Plugin.ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Plugin.ClientState.Logout -= OnLogout;
        Plugin.ClientState.TerritoryChanged -= OnTerritoryChanged;
    }

    public void Clear()
    {
        foreach (var watcher in watchers)
        {
            watcher.Listed = false;
        }

        watchers.Clear();
    }

    public void Remove(Watcher watcher)
    {
        watcher.Listed = false;
        watchers.Remove(watcher);
    }

    public void Hide(Watcher watcher)
    {
        hidden.Add((watcher.Name, watcher.HomeWorldId));
        Remove(watcher);
    }

    public void ClearHidden() => hidden.Clear();

    public static IPlayerCharacter? FindTargetable(Watcher watcher)
    {
        var localPlayer = Plugin.ObjectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return null;
        }

        return Plugin.ObjectTable.PlayerObjects
            .OfType<IPlayerCharacter>()
            .FirstOrDefault(p => p.Name.TextValue == watcher.Name && p.HomeWorld.RowId == watcher.HomeWorldId && IsTargetable(p, localPlayer));
    }

    public static IPlayerCharacter? FindNearby(string name, uint homeWorldId)
        => Plugin.ObjectTable.PlayerObjects
            .OfType<IPlayerCharacter>()
            .FirstOrDefault(p => p.Name.TextValue == name && p.HomeWorld.RowId == homeWorldId);

    private static bool IsTargetable(IPlayerCharacter player, IPlayerCharacter localPlayer)
        => player.IsTargetable && Vector3.Distance(player.Position, localPlayer.Position) <= TargetRange;

    private void OnLogout(int type, int code)
    {
        Clear();
        hidden.Clear();
        seen.Clear();
    }

    private void OnTerritoryChanged(uint territoryId)
    {
        seen.Clear();
        if (config.PeeperClearOnZoneChange)
        {
            Clear();
        }
    }

    private bool IsIgnored(Watcher watcher)
        => (config.PeeperIgnoreParty && watcher.IsPartyMember) || (config.PeeperIgnoreFriends && watcher.IsFriend);

    private static unsafe ulong ReadContentId(IPlayerCharacter player)
        => ((Character*)player.Address)->ContentId;

    private static unsafe ulong ReadAccountId(IPlayerCharacter player)
        => ((Character*)player.Address)->AccountId;

    private Watcher? Match(IPlayerCharacter player, ulong contentId, bool isTargeting)
    {
        var objectId = player.GameObjectId;
        if (seen.TryGetValue(objectId, out var previous) && previous.ContentId == contentId)
        {
            if (previous.Watcher is { Listed: true } known)
            {
                seenNext[objectId] = previous;
                return known;
            }

            if (previous.Watcher == null && !isTargeting)
            {
                seenNext[objectId] = previous;
                return null;
            }
        }

        var name = player.Name.TextValue;
        var worldId = player.HomeWorld.RowId;
        var watcher = watchers.FirstOrDefault(w => w.Name == name && w.HomeWorldId == worldId);

        if (watcher == null && isTargeting && !hidden.Contains((name, worldId)))
        {
            watcher = new Watcher
            {
                Name = name,
                HomeWorldId = worldId,
                HomeWorld = player.HomeWorld.Value.Name.ToString(),
                Listed = true,
            };
            watchers.Insert(0, watcher);
        }

        seenNext[objectId] = new Seen(contentId, watcher);
        return watcher;
    }

    private void OnUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (now < nextCheck)
        {
            return;
        }

        nextCheck = now + CheckInterval;

        var localPlayer = Plugin.ObjectTable.LocalPlayer;
        if (localPlayer == null)
        {
            return;
        }

        targetable.Clear();
        targeting.Clear();
        seenNext.Clear();

        foreach (var player in Plugin.ObjectTable.PlayerObjects.OfType<IPlayerCharacter>())
        {
            if (player.GameObjectId == localPlayer.GameObjectId)
            {
                continue;
            }

            var isTargeting = player.TargetObjectId == localPlayer.GameObjectId;
            var contentId = ReadContentId(player);
            if (Match(player, contentId, isTargeting) is not { } watcher)
            {
                continue;
            }

            if (IsTargetable(player, localPlayer))
            {
                targetable.Add(watcher);
            }

            watcher.ContentId = contentId;
            watcher.AccountId = ReadAccountId(player);
            watcher.Level = player.Level;

            var jobId = player.ClassJob.RowId;
            if (jobId != watcher.JobId || watcher.Job.Length == 0)
            {
                watcher.JobId = jobId;
                watcher.Job = player.ClassJob.Value.Abbreviation.ToString();
            }

            watcher.IsPartyMember = player.StatusFlags.HasFlag(StatusFlags.PartyMember) || player.StatusFlags.HasFlag(StatusFlags.AllianceMember);
            watcher.IsFriend = player.StatusFlags.HasFlag(StatusFlags.Friend);

            if (isTargeting)
            {
                targeting.Add(watcher);
                if (!watcher.IsTargeting)
                {
                    watcher.LastTargeted = now;
                    MoveToTop(watcher);

                    if (!IsIgnored(watcher))
                    {
                        StartedTargeting?.Invoke(watcher);
                    }
                }
            }
        }

        (seen, seenNext) = (seenNext, seen);

        foreach (var watcher in watchers)
        {
            watcher.IsTargetable = targetable.Contains(watcher);
            watcher.IsTargeting = targeting.Contains(watcher);
        }

        watchers.RemoveAll(Drop);

        if (watchers.Count > config.PeeperMaxEntries)
        {
            for (var i = config.PeeperMaxEntries; i < watchers.Count; i++)
            {
                watchers[i].Listed = false;
            }

            watchers.RemoveRange(config.PeeperMaxEntries, watchers.Count - config.PeeperMaxEntries);
        }
    }

    private bool Drop(Watcher watcher)
    {
        if (!IsIgnored(watcher))
        {
            return false;
        }

        watcher.Listed = false;
        return true;
    }

    private void MoveToTop(Watcher watcher)
    {
        watchers.Remove(watcher);
        watchers.Insert(0, watcher);
    }
}

internal sealed class Watcher
{
    public string Name { get; init; } = "";
    public uint HomeWorldId { get; init; }
    public string HomeWorld { get; init; } = "";
    public DateTime LastTargeted { get; set; }
    public ulong ContentId { get; set; }
    public ulong AccountId { get; set; }
    public byte Level { get; set; }
    public uint JobId { get; set; }
    public string Job { get; set; } = "";
    public bool IsTargeting { get; set; }
    public bool IsTargetable { get; set; }
    public bool IsPartyMember { get; set; }
    public bool IsFriend { get; set; }
    internal bool Listed { get; set; }
}

internal readonly record struct Seen(ulong ContentId, Watcher? Watcher);
