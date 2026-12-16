using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>Builds an immutable configuration owner for PG connections.</summary>
public sealed class KingbaseDataSourceBuilder
{
    public KingbaseDataSourceBuilder(string connectionString = "") => ConnectionStringBuilder = new(connectionString);
    public KingbaseConnectionStringBuilder ConnectionStringBuilder { get; }
    public KingbasePasswordProvider? PasswordProvider { get; set; }
    public KingbaseDataSource Build()
    {
        var passwordProvider = PasswordProvider;
        PgPasswordProvider.Validate(ConnectionStringBuilder, passwordProvider);
        var snapshot = new KingbaseConnectionStringBuilder(ConnectionStringBuilder.ConnectionString);
        ValidateExecutionSettings(snapshot);
        if (snapshot.WireProtocol == KingbaseWireProtocol.PostgreSql) PgPhysicalSession.CreateStartupMessage(snapshot);
        return new KingbaseDataSource(snapshot.ConnectionString, passwordProvider);
    }

    internal static void ValidateExecutionSettings(KingbaseConnectionStringBuilder settings)
    {
        settings.Validate();
        if (settings.WireProtocol is not (KingbaseWireProtocol.PostgreSql or KingbaseWireProtocol.MySql))
            throw new NotSupportedException("The public execution slice requires a supported wire protocol.");
    }
}
