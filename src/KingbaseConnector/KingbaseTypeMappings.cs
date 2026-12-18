using System.Globalization;
using System.Reflection;
using KingbaseConnector.Protocol;

namespace KingbaseConnector;

/// <summary>Translates CLR type and member names to server names for explicit custom mappings.</summary>
public interface IKingbaseNameTranslator
{
    string TranslateTypeName(string clrName);
    string TranslateMemberName(string clrName);
}

/// <summary>An immutable per-DataSource registry of explicit server-type to CLR-type mappings.</summary>
public sealed class KingbaseTypeMappingRegistry
{
    internal sealed class Mapping
    {
        internal Mapping(string serverTypeName, Type clrType, Func<object?, object?>? toProvider, Func<object?, object?>? fromProvider)
        {
            ServerTypeName = serverTypeName; ClrType = clrType; ToProvider = toProvider; FromProvider = fromProvider;
        }
        internal string ServerTypeName { get; }
        internal Type ClrType { get; }
        internal Func<object?, object?>? ToProvider { get; }
        internal Func<object?, object?>? FromProvider { get; }
    }

    readonly Dictionary<string, Mapping> _byServerName = new(StringComparer.Ordinal);
    readonly Dictionary<Type, Mapping> _byClrType = new();
    internal IKingbaseNameTranslator? Translator { get; set; }

    public KingbaseTypeMappingRegistry() { }
    internal KingbaseTypeMappingRegistry(IKingbaseNameTranslator? translator) => Translator = translator;
    internal KingbaseTypeMappingRegistry(KingbaseTypeMappingRegistry source)
    {
        Translator = source.Translator;
        foreach (var mapping in source._byServerName.Values) Add(mapping.ServerTypeName, mapping.ClrType, mapping.ToProvider, mapping.FromProvider);
    }

    public bool IsEmpty => _byServerName.Count == 0;

    public void Add(string serverTypeName, Type clrType, Func<object?, object?>? toProvider = null, Func<object?, object?>? fromProvider = null)
    {
        if (string.IsNullOrWhiteSpace(serverTypeName)) throw new ArgumentException("A server type name is required.", nameof(serverTypeName));
        if (clrType is null) throw new ArgumentNullException(nameof(clrType));
        var key = Normalize(serverTypeName);
        if (_byServerName.ContainsKey(key)) throw new ArgumentException($"A mapping for server type '{serverTypeName}' is already registered.", nameof(serverTypeName));
        if (_byClrType.ContainsKey(clrType)) throw new ArgumentException($"A mapping for CLR type '{clrType}' is already registered.", nameof(clrType));
        var mapping = new Mapping(key, clrType, toProvider, fromProvider);
        _byServerName.Add(key, mapping); _byClrType.Add(clrType, mapping);
    }

    public void Add<T>(string? serverTypeName = null, Func<T, object?>? toProvider = null, Func<object?, T>? fromProvider = null)
    {
        if (serverTypeName is null)
        {
            if (Translator is null) throw new ArgumentException("A server type name is required when no name translator is configured.", nameof(serverTypeName));
            serverTypeName = Translator.TranslateTypeName(typeof(T).Name);
        }
        Add(serverTypeName, typeof(T),
            toProvider is null ? null : value => toProvider((T)value!),
            fromProvider is null ? null : value => fromProvider(value));
    }

    public void AddEnum<TEnum>(string serverTypeName, Func<TEnum, string>? toProvider = null, Func<string, TEnum>? fromProvider = null)
        where TEnum : struct, Enum
    {
        var to = toProvider ?? (value => value.ToString());
        var from = fromProvider ?? (text => (TEnum)Enum.Parse(typeof(TEnum), text, ignoreCase: true));
        Add(serverTypeName, typeof(TEnum), value => to((TEnum)value!), value => from((string)value!));
    }

    public void AddComposite<T>(string? serverTypeName = null, Func<T, object?>? toProvider = null, Func<KingbaseComposite, T>? fromProvider = null)
    {
        if (serverTypeName is null)
        {
            if (Translator is null) throw new ArgumentException("A server type name is required when no name translator is configured.", nameof(serverTypeName));
            serverTypeName = Translator.TranslateTypeName(typeof(T).Name);
        }
        var to = toProvider ?? (value => CompositeToTexts((T)value!));
        var from = fromProvider ?? (composite => CompositeFrom<T>(composite));
        Add(serverTypeName, typeof(T), value => to((T)value!), value => from((KingbaseComposite)value!));
    }

    string?[] CompositeToTexts<T>(T value)
    {
        var members = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
            .OrderBy(property => property.MetadataToken).ToArray();
        return members.Select(property => ToText(property.GetValue(value))).ToArray();
    }

    T CompositeFrom<T>(KingbaseComposite composite)
    {
        var fields = composite.Fields;
        var constructor = typeof(T).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(candidate => candidate.GetParameters().Length == fields.Count);
        if (constructor is not null)
        {
            var arguments = constructor.GetParameters().Select((parameter, index) =>
                ConvertValue(fields[index].Value ?? fields[index].Text, parameter.ParameterType)).ToArray();
            return (T)constructor.Invoke(arguments);
        }
        var instance = Activator.CreateInstance<T>();
        var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanWrite && property.GetIndexParameters().Length == 0).ToArray();
        for (var i = 0; i < fields.Count && i < properties.Length; i++)
        {
            var property = properties.FirstOrDefault(candidate => string.Equals(candidate.Name, fields[i].Name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Translator?.TranslateMemberName(candidate.Name), fields[i].Name, StringComparison.OrdinalIgnoreCase)) ?? properties[i];
            property.SetValue(instance, ConvertValue(fields[i].Value ?? fields[i].Text, property.PropertyType));
        }
        return instance;
    }

    static string? ToText(object? value) => value switch
    {
        null or DBNull => null,
        string text => text,
        KingbaseComposite composite => "(" + string.Join(",", composite.Fields.Select(field => CompositeFieldText(field.Text))) + ")",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    static string CompositeFieldText(string? text)
    {
        if (text is null) return "";
        if (text.Length == 0 || text.IndexOfAny([',', '(', ')', '"', '\\']) >= 0)
            return "\"" + text.Replace("\\", "\\\\").Replace("\"", "\"\"") + "\"";
        return text;
    }

    static object? ConvertValue(object? value, Type targetType)
    {
        if (value is null or DBNull) return targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null ? Activator.CreateInstance(targetType) : null;
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (underlying.IsInstanceOfType(value)) return value;
        if (underlying.IsEnum) return value is string text ? Enum.Parse(underlying, text, ignoreCase: true) : Enum.ToObject(underlying, value);
        if (underlying == typeof(string)) return value.ToString();
        if (underlying == typeof(Guid) && value is string guidText) return Guid.Parse(guidText);
        return Convert.ChangeType(value, underlying, CultureInfo.InvariantCulture);
    }

    static string Normalize(string name) => name.Trim();

    internal bool TryGetByServerType(PgTypeDescription type, out Mapping mapping)
    {
        var full = Normalize(type.Namespace + "." + type.Name);
        if (_byServerName.TryGetValue(full, out mapping!)) return true;
        if (_byServerName.TryGetValue(Normalize(type.Name), out mapping!)) return true;
        mapping = null!; return false;
    }

    internal bool TryGetByClrType(Type type, out Mapping mapping) => _byClrType.TryGetValue(type, out mapping!);

    internal KingbaseParameter TransformParameter(KingbaseParameter parameter, PgTypeCatalog catalog)
    {
        Mapping? mapping = null;
        if (parameter.DataTypeName is { } explicitName && _byServerName.TryGetValue(Normalize(explicitName), out var named)) mapping = named;
        if (mapping is null && parameter.Value is not null && parameter.Value is not DBNull) TryGetByClrType(parameter.Value.GetType(), out mapping);
        if (mapping is null) return parameter;
        var copy = parameter.Snapshot();
        copy.DataTypeName ??= mapping.ServerTypeName;
        if (copy.Value is null or DBNull) return copy;
        if (mapping.ToProvider is not null) copy.Value = mapping.ToProvider(copy.Value);
        else if (copy.Value is Enum) copy.Value = copy.Value.ToString();
        return copy;
    }

    internal object? MapFromProvider(PgTypeDescription type, object? value)
    {
        if (!TryGetByServerType(type, out var mapping) || value is null or DBNull) return value;
        if (mapping.FromProvider is not null) return mapping.FromProvider(value);
        if (mapping.ClrType.IsInstanceOfType(value)) return value;
        if (mapping.ClrType.IsEnum && value is string text) return Enum.Parse(mapping.ClrType, text, ignoreCase: true);
        return ConvertValue(value, mapping.ClrType);
    }
}
