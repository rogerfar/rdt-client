using RdtClient.Data.Enums;
using RdtClient.Data.Models.Data;
using RdtClient.Data.Models.Internal;

namespace RdtClient.Service.Services;

/// <summary>
///     Decides which TorBox torrents hold, leave and get active download slots when slot rotation is enabled.
/// </summary>
public static class TorBoxSlotRotation
{
    public static Boolean IsWaiting(Torrent torrent)
    {
        return torrent is { Type: DownloadType.Torrent, Completed: null, Error: null, RdStatusRaw: "queued" } && torrent.RdId != null;
    }

    public static Boolean IsInSlot(Torrent torrent)
    {
        return torrent is { Type: DownloadType.Torrent, Completed: null, Error: null, RdStatus: TorrentStatus.Processing or TorrentStatus.Downloading }
               && torrent.RdId != null
               && torrent.RdStatusRaw is not ("queued" or "deleted")
               && torrent.RdHost != "True"
               && torrent.Downloads.Count == 0;
    }

    /// <summary>
    ///     A torrent that failed in RDT-Client, for example because its lifetime ended, while TorBox was still downloading it.
    /// </summary>
    public static Boolean IsFailedInSlot(Torrent torrent)
    {
        return torrent is { Type: DownloadType.Torrent, RdStatus: TorrentStatus.Processing or TorrentStatus.Downloading }
               && torrent.Completed != null
               && torrent.Error != null
               && Int32.TryParse(torrent.RdId, out _)
               && torrent.RdStatusRaw is not ("queued" or "deleted")
               && torrent.RdHost != "True"
               && torrent.Downloads.Count == 0;
    }

    /// <summary>
    ///     TorBox gives a download a new creation time when it leaves the queue, so the current slot started then, or when the
    ///     torrent was added if TorBox already had it.
    /// </summary>
    public static DateTimeOffset GetSlotStart(Torrent torrent)
    {
        return torrent.RdAdded > torrent.Added ? torrent.RdAdded.Value : torrent.Added;
    }

    /// <summary>
    ///     Time spent in active slots, including the current one. Time waiting in the TorBox queue is not counted.
    /// </summary>
    public static TimeSpan GetSlotTime(Torrent torrent, DateTimeOffset now)
    {
        var slotTime = TimeSpan.FromSeconds(torrent.SlotSeconds);

        if (torrent.RdStatusRaw != "queued")
        {
            var current = now - GetSlotStart(torrent);

            if (current > TimeSpan.Zero)
            {
                slotTime += current;
            }
        }

        return slotTime;
    }

    /// <summary>
    ///     Records progress and speed from a provider update.
    /// </summary>
    public static void Observe(Torrent torrent, Int64? previousProgress, DbSettingsProvider settings, DateTimeOffset now)
    {
        if (!IsInSlot(torrent))
        {
            return;
        }

        var speed = torrent.RdSpeed ?? 0;

        if (speed > 0 || torrent.RdProgress > previousProgress)
        {
            torrent.LastProgressAt = now;
        }

        if (settings.TorBoxRotationExemptSpeed > 0 && speed >= settings.TorBoxRotationExemptSpeed * 1024L)
        {
            torrent.FastSeenAt ??= now;
        }
    }

    /// <summary>
    ///     Picks the torrent to move out of its slot: one that never made progress in its slot before one that stalled, and the
    ///     longest stalled first. Torrents that reached the exempt speed or exempt progress keep their slot. Progress before observingSince was not
    ///     seen, so no torrent is idle for longer than since then.
    /// </summary>
    public static Torrent? SelectRotateOut(IEnumerable<Torrent> torrents, DbSettingsProvider settings, DateTimeOffset observingSince, DateTimeOffset now)
    {
        var grace = TimeSpan.FromMinutes(settings.TorBoxRotationGraceMinutes);
        var stall = TimeSpan.FromMinutes(settings.TorBoxRotationStallMinutes);

        return torrents.Where(m => IsInSlot(m)
                                   && m.FastSeenAt == null
                                   && !(settings.TorBoxRotationExemptProgress > 0 && m.RdProgress >= settings.TorBoxRotationExemptProgress))
                       .Select(m =>
                       {
                           var slotStart = GetSlotStart(m);
                           var progressed = m.LastProgressAt >= slotStart;
                           var idleSince = progressed ? m.LastProgressAt!.Value : slotStart;

                           if (idleSince < observingSince)
                           {
                               idleSince = observingSince;
                           }

                           return (Torrent: m, Progressed: progressed, IdleSince: idleSince, Eligible: now - idleSince >= (progressed ? stall : grace));
                       })
                       .Where(m => m.Eligible)
                       .OrderBy(m => m.Progressed)
                       .ThenBy(m => m.IdleSince)
                       .Select(m => m.Torrent)
                       .FirstOrDefault();
    }

    /// <summary>
    ///     Waiting torrents in the order they should get a slot: least time spent in slots first, then longest waiting.
    /// </summary>
    public static IList<Torrent> OrderWaiting(IEnumerable<Torrent> torrents)
    {
        return torrents.Where(IsWaiting)
                       .OrderBy(m => m.SlotSeconds)
                       .ThenBy(m => m.RdAdded ?? m.Added)
                       .ToList();
    }

    /// <summary>
    ///     Banks the slot time of a torrent that was moved back into the TorBox queue under a new id.
    /// </summary>
    public static void MarkRotatedOut(Torrent torrent, String newRdId, DateTimeOffset now)
    {
        torrent.SlotSeconds = (Int64)GetSlotTime(torrent, now).TotalSeconds;
        torrent.Rotations++;
        torrent.LastProgressAt = null;
        torrent.RdId = newRdId;
        torrent.RdStatus = TorrentStatus.Processing;
        torrent.RdStatusRaw = "queued";
        torrent.RdAdded = now;
        torrent.RdProgress = 0;
        torrent.RdSpeed = 0;
    }
}
