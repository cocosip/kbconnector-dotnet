using KingbaseConnector;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

public sealed class CustomMappingTests
{
    readonly record struct WrappedInt(int Value);
    readonly record struct Pair(int Id, string Label, object? Nested);

    sealed class Translator : IKingbaseNameTranslator
    {
        public string TranslateTypeName(string clrName) => clrName == nameof(WrappedInt) ? "pg_catalog.int4" : clrName;
        public string TranslateMemberName(string clrName) => clrName;
    }

    [Fact]
    public async Task RegistryMapsParametersByTranslatedTypeNameAndRejectsConflicts()
    {
        var catalog = await RecordCodecTests.CompositeCatalog();
        var registry = new KingbaseTypeMappingRegistry(new Translator());
        registry.Add<WrappedInt>(null, value => value.Value, value => new WrappedInt((int)value!));
        Assert.Throws<ArgumentException>(() => registry.Add("pg_catalog.int4", typeof(int)));
        Assert.Throws<ArgumentException>(() => registry.Add("pg_catalog.text", typeof(WrappedInt)));
        var parameter = new KingbaseParameter("p", new WrappedInt(5));
        var transformed = registry.TransformParameter(parameter, catalog);
        Assert.Equal("pg_catalog.int4", transformed.DataTypeName);
        Assert.Equal(5, transformed.Value);
        var collection = new KingbaseParameterCollection();
        collection.Add(parameter);
        var binding = PgParameterBindings.Create("SELECT :p", collection, catalog, KingbaseCompatibilityMode.PostgreSql, true, mappings: registry);
        var bound = Assert.Single(binding.Parameters);
        Assert.Equal(8002u, bound.TypeOid);
        Assert.Equal(5, bound.Value);
        Assert.Equal(new WrappedInt(5), registry.MapFromProvider(catalog.ByOid[8002], 5));
    }

    [Fact]
    public async Task RegistryMapsCompositeFieldsInServerOrder()
    {
        var catalog = await RecordCodecTests.CompositeCatalog();
        var registry = new KingbaseTypeMappingRegistry();
        registry.AddComposite<Pair>("pg_catalog.pair");
        var composite = Assert.IsType<KingbaseComposite>(new PgTextCodecs(catalog).DecodeProviderSpecific(8006, "(7,\"a,b\",\"(1,y)\")"));
        var mapped = Assert.IsType<Pair>(registry.MapFromProvider(catalog.ByOid[8006], composite));
        Assert.Equal(7, mapped.Id);
        Assert.Equal("a,b", mapped.Label);
        Assert.IsType<KingbaseComposite>(mapped.Nested);
        var parameter = registry.TransformParameter(new KingbaseParameter("p", mapped), catalog);
        Assert.Equal("pg_catalog.pair", parameter.DataTypeName);
        Assert.Equal(new string?[] { "7", "a,b", composite.Fields[2].Text }, Assert.IsType<string?[]>(parameter.Value));
    }

    [Fact]
    public async Task StreamingBinaryCopyFieldEncoderMatchesInMemoryEncoding()
    {
        var catalog = await RecordCodecTests.CompositeCatalog();
        var array = new int[,] { { 1, 2 }, { 3, 4 } };
        using (var temp = PgBinaryCopyTypeCodec.CreateTemporaryFile())
        {
            var length = await PgBinaryCopyTypeCodec.WriteFieldAsync(temp, catalog, 8009, array, PgBinaryCopyCodec.MaxRowBytes, default);
            temp.Position = 0;
            var streamed = new byte[length];
            var read = 0;
            while (read < streamed.Length) read += await temp.ReadAsync(streamed, read, streamed.Length - read);
            Assert.Equal(PgBinaryCopyTypeCodec.Encode(catalog, 8009, array, PgBinaryCopyCodec.MaxRowBytes), streamed);
        }
        var composite = new object?[] { 7, "a,b", null };
        using (var temp = PgBinaryCopyTypeCodec.CreateTemporaryFile())
        {
            var length = await PgBinaryCopyTypeCodec.WriteFieldAsync(temp, catalog, 8006, composite, PgBinaryCopyCodec.MaxRowBytes, default);
            temp.Position = 0;
            var streamed = new byte[length];
            var read = 0;
            while (read < streamed.Length) read += await temp.ReadAsync(streamed, read, streamed.Length - read);
            Assert.Equal(PgBinaryCopyTypeCodec.Encode(catalog, 8006, composite, PgBinaryCopyCodec.MaxRowBytes), streamed);
        }
    }
}
