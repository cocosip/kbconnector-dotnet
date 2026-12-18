using System.Globalization;

namespace KingbaseConnector;

/// <summary>A declared composite value with named provider-decoded fields; SQL NULL fields have null Text/Value.</summary>
public sealed class KingbaseComposite : IEquatable<KingbaseComposite>
{
    readonly IReadOnlyList<KingbaseCompositeField> _fields;
    internal KingbaseComposite(IReadOnlyList<KingbaseCompositeField> fields) { _fields = fields; }
    public int FieldCount => _fields.Count;
    public IReadOnlyList<KingbaseCompositeField> Fields => _fields;
    public T GetFieldValue<T>(int ordinal) => ConvertField<T>(_fields[ordinal]);
    public T GetFieldValue<T>(string name) =>
        TryGetFieldValue<T>(name, out var value) ? value : throw new KeyNotFoundException("The composite has no field named '" + name + "'.");
    public bool TryGetFieldValue<T>(string name, out T value)
    {
        foreach (var field in _fields)
            if (string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = ConvertField<T>(field);
                return true;
            }
        value = default!;
        return false;
    }
    static T ConvertField<T>(KingbaseCompositeField field)
    {
        var value = field.Value;
        if (value is null or DBNull)
        {
            if (default(T) is null) return default!;
            throw new InvalidCastException("The composite field is SQL NULL.");
        }
        if (value is T typed) return typed;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (target.IsEnum && value is string enumText) return (T)Enum.Parse(target, enumText, ignoreCase: true);
        if (target == typeof(string)) return (T)(object)value.ToString()!;
        if (target == typeof(Guid) && value is string guidText) return (T)(object)Guid.Parse(guidText);
        return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }
    public bool Equals(KingbaseComposite? other)
    {
        if (other is null || _fields.Count != other._fields.Count) return false;
        for (var index = 0; index < _fields.Count; index++)
            if (!_fields[index].Equals(other._fields[index])) return false;
        return true;
    }
    public override bool Equals(object? obj) => obj is KingbaseComposite other && Equals(other);
    public override int GetHashCode()
    {
        var hash = 17;
        foreach (var field in _fields) hash = hash * 31 + field.GetHashCode();
        return hash;
    }
}

/// <summary>One named field of a declared composite.</summary>
public sealed class KingbaseCompositeField : IEquatable<KingbaseCompositeField>
{
    internal KingbaseCompositeField(string name, string dataTypeName, string? text, object? value, uint dataTypeOid = 0)
    {
        Name = name; DataTypeName = dataTypeName; Text = text; Value = value; DataTypeOid = dataTypeOid;
    }
    public string Name { get; }
    public string DataTypeName { get; }
    /// <summary>The catalog OID of this field, or zero when unavailable.</summary>
    public uint DataTypeOid { get; }
    /// <summary>The unescaped server field text, or null for SQL NULL.</summary>
    public string? Text { get; }
    /// <summary>The provider-specific decoded field value, or null for SQL NULL.</summary>
    public object? Value { get; }
    public bool Equals(KingbaseCompositeField? other) =>
        other is not null && Name == other.Name && DataTypeName == other.DataTypeName &&
        Text == other.Text && Equals(Value, other.Value);
    public override bool Equals(object? obj) => obj is KingbaseCompositeField other && Equals(other);
    public override int GetHashCode()
    {
        var hash = 17;
        hash = hash * 31 + (Name?.GetHashCode() ?? 0);
        hash = hash * 31 + (DataTypeName?.GetHashCode() ?? 0);
        hash = hash * 31 + (Text?.GetHashCode() ?? 0);
        hash = hash * 31 + (Value?.GetHashCode() ?? 0);
        return hash;
    }
}
