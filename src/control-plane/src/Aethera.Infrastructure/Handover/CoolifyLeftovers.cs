using Aethera.Domain;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Infrastructure.Handover;

/// <summary>Writes down what is left of Coolify on a server (<see cref="CoolifyLeftover"/>).</summary>
internal static class CoolifyLeftovers
{
    public static Task AddArchiveAsync(AetheraDbContext db, Guid serverId, string path, string source, string owner, long size, CancellationToken ct) =>
        UpsertAsync(db, new CoolifyLeftover { ServerId = serverId, Kind = CoolifyLeftoverKind.Archive, Name = path, Source = source, Owner = owner, SizeBytes = size }, ct);

    /// <summary>A job that is taken up again writes the same down once more.</summary>
    public static async Task UpsertAsync(AetheraDbContext db, CoolifyLeftover item, CancellationToken ct)
    {
        var known = await db.CoolifyLeftovers.FirstOrDefaultAsync(l => l.ServerId == item.ServerId && l.Kind == item.Kind && l.Name == item.Name, ct);
        if (known is null) db.CoolifyLeftovers.Add(item);
        else (known.Source, known.Owner, known.Path, known.SizeBytes, known.Copied, known.RemovedAt) = (item.Source, item.Owner, item.Path, item.SizeBytes ?? known.SizeBytes, item.Copied, null);
        await db.SaveChangesAsync(ct);
    }
}
