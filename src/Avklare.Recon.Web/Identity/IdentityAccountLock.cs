using System.Data;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Avklare.Recon.Web.Identity;

internal static class IdentityAccountLock
{
    public static async Task AcquireAsync(IdentityContext database)
    {
        if(database.Database.CurrentTransaction is null) throw new InvalidOperationException("Account lock requires a transaction.");
        if(database.ChangeTracker.Entries().Any(e=>e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Account boundary cannot discard pending changes.");
        await database.Database.GetDbConnection().ExecuteAsync("[identity].LockAdministration",
            transaction:database.Database.CurrentTransaction.GetDbTransaction(),commandType:CommandType.StoredProcedure);
        // Cookie validation/password lookup may have tracked state before waiting for this lock.
        // Never authorize or verify credentials using that pre-revocation snapshot.
        database.ChangeTracker.Clear();
    }
}
