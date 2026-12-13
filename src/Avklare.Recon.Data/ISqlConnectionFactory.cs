using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public interface ISqlConnectionFactory
{
    Task<SqlConnection> OpenAsync(CancellationToken cancellationToken = default);
}
