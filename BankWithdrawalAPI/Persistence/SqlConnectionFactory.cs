using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Bank.Withdrawals.Persistence;

/// <summary>
/// Opens pooled SQL Server connections. SqlClient pools by connection string,
/// so opening a connection per unit of work is cheap.
/// </summary>
public sealed class SqlConnectionFactory(string connectionString)
{
    public async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }
}
