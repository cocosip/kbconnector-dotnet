using System.Data;

namespace KingbaseConnector;

public sealed partial class KingbaseConnection
{
    public override DataTable GetSchema() => GetSchema(null);
    public override DataTable GetSchema(string? collectionName) => GetSchema(collectionName, null);
    public override DataTable GetSchema(string? collectionName, string?[]? restrictionValues) =>
        GetSchemaCoreAsync(collectionName, restrictionValues, CancellationToken.None).GetAwaiter().GetResult();

#if NET5_0_OR_GREATER
    public override Task<DataTable> GetSchemaAsync(CancellationToken cancellationToken = default) =>
        GetSchemaCoreAsync(null, null, cancellationToken);
    public override Task<DataTable> GetSchemaAsync(string? collectionName, CancellationToken cancellationToken = default) =>
        GetSchemaCoreAsync(collectionName, null, cancellationToken);
    public override Task<DataTable> GetSchemaAsync(string? collectionName, string?[]? restrictionValues, CancellationToken cancellationToken = default) =>
        GetSchemaCoreAsync(collectionName, restrictionValues, cancellationToken);
#else
    public Task<DataTable> GetSchemaAsync(CancellationToken cancellationToken = default) =>
        GetSchemaCoreAsync(null, null, cancellationToken);
    public Task<DataTable> GetSchemaAsync(string? collectionName, CancellationToken cancellationToken = default) =>
        GetSchemaCoreAsync(collectionName, null, cancellationToken);
    public Task<DataTable> GetSchemaAsync(string? collectionName, string?[]? restrictionValues, CancellationToken cancellationToken = default) =>
        GetSchemaCoreAsync(collectionName, restrictionValues, cancellationToken);
#endif

    async Task<DataTable> GetSchemaCoreAsync(string? collectionName, string?[]? restrictionValues, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = KingbaseSchema.Resolve(collectionName, restrictionValues);
        var definition = KingbaseObjectSchema.Find(name);
        KingbaseCommand command;
        lock (_sync)
        {
            var session = OpenSession();
            if (_command is not null || _reader is not null) throw ActiveOperation();
            // The standard collections are built from the session catalog and always work. An object collection reads
            // information_schema, whose shape differs in the MySQL and SQL Server modes those servers emulate; each
            // unsupported pair names the collection and the mode instead of returning wrong rows.
            if (definition is not null && !ObjectCollectionSupported(session.Identity.EffectiveMode, name))
                throw new NotSupportedException("The " + name + " schema collection is not implemented for the "
                    + session.Identity.EffectiveMode + " compatibility mode.");
            if (name != "ReservedWords" && definition is null) return KingbaseSchema.Create(name, session.Identity.Version, session.Catalog);
            command = definition is null ? new KingbaseCommand(KingbaseSchema.KeywordsSql, this) { Transaction = _transaction } :
                KingbaseObjectSchema.Command(definition, restrictionValues, this, _transaction);
        }
        DataTable? table = null;
        var validate = command.ValidateResultSchema;
        command.ValidateResultSchema = (results, catalog) =>
        {
            validate?.Invoke(results, catalog);
            using var reader = new KingbaseDataReader(results, catalog);
            table = definition is null ? KingbaseSchema.ReadWords(reader, token) : KingbaseObjectSchema.Read(definition, reader, token);
        };
        try
        {
            using (command)
            using (await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                return table!;
        }
        catch { table?.Dispose(); throw; }
    }

    // Every object collection now derives its facts from the catalog, so only the SQL Server mode's TypeAttributes
    // stays gated: that mode has no information_schema.attributes view and the collection has no catalog source yet.
    static bool ObjectCollectionSupported(KingbaseCompatibilityMode mode, string name) =>
        mode != KingbaseCompatibilityMode.SqlServer || name != "TypeAttributes";
}
