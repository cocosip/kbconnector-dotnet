using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>Builds an immutable configuration owner for PG connections.</summary>
public sealed class KingbaseDataSourceBuilder
{
    public KingbaseDataSourceBuilder(string connectionString = "") => ConnectionStringBuilder = new(connectionString);
    public KingbaseConnectionStringBuilder ConnectionStringBuilder { get; }
    public KingbaseTypeMappingRegistry TypeMappings { get; } = new();
    IKingbaseNameTranslator? _nameTranslator;
    public IKingbaseNameTranslator? NameTranslator
    {
        get => _nameTranslator;
        set { _nameTranslator = value; TypeMappings.Translator = value; }
    }
    public KingbasePasswordProvider? PasswordProvider { get; set; }
    public KingbaseDataSource Build()
    {
        var passwordProvider = PasswordProvider;
        PgPasswordProvider.Validate(ConnectionStringBuilder, passwordProvider);
        var snapshot = new KingbaseConnectionStringBuilder(ConnectionStringBuilder.ConnectionString);
        ValidateExecutionSettings(snapshot);
        PgPhysicalSession.CreateStartupMessage(snapshot);
        return new KingbaseDataSource(snapshot.ConnectionString, passwordProvider,
            new KingbaseTypeMappingRegistry(TypeMappings) { Translator = NameTranslator }, NameTranslator);
    }

    internal static void ValidateExecutionSettings(KingbaseConnectionStringBuilder settings)
    {
        settings.Validate();
    }
}
