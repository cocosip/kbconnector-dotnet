namespace KingbaseConnector;

/// <summary>A declared composite value with named provider-decoded fields; SQL NULL fields have null Text/Value.</summary>
public sealed class KingbaseComposite : IEquatable<KingbaseComposite>
{
    readonly IReadOnlyList<KingbaseCompositeField> _fields;
    internal KingbaseComposite(IReadOnlyList<KingbaseCompositeField> fields) { _fields = fields; }
    public int FieldCount => _fields.Count;
    public IReadOnlyList<KingbaseCompositeField> Fields => _fields;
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
    internal KingbaseCompositeField(string name, string dataTypeName, string? text, object? value)
    {
        Name = name; DataTypeName = dataTypeName; Text = text; Value = value;
    }
    public string Name { get; }
    public string DataTypeName { get; }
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
