using System.Data.Common;
using Avklare.Recon.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Avklare.Recon.Web.Identity;

public sealed class IdentityConnectionGuard(IdentityDatabase database) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        database.VerifyAsync((SqlConnection)connection).GetAwaiter().GetResult();
    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
        CancellationToken cancellationToken=default) => await database.VerifyAsync((SqlConnection)connection,cancellationToken);
}
