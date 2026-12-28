using Aethera.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Aethera.Infrastructure.Persistence;

/// <summary>Saves rows of <see cref="AetheraDbContext.Settings"/>.</summary>
internal static class InstanceSettings
{
    /// <summary>
    /// Adds or replaces a setting and saves, together with everything else the context tracks. Two writers can both find no row and both add one: the
    /// second then replaces the first one's value, as it would have a moment later.
    /// </summary>
    public static async Task SaveAsync(AetheraDbContext db, string key, string json, Guid? updatedByUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
            var added = row is null;
            if (row is null) db.Settings.Add(row = new InstanceSetting { Key = key });
            (row.ValueJson, row.UpdatedAt, row.UpdatedByUserId) = (json, now, updatedByUserId);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException ex) when (added && attempt < 3 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "pk_settings" })
            {
                db.Entry(row).State = EntityState.Detached;
            }
        }
    }
}
