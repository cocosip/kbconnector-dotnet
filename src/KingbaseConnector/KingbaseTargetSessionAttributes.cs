namespace KingbaseConnector;

/// <summary>Selects endpoints by confirmed primary, standby or read-only role while opening a connection.</summary>
public enum KingbaseTargetSessionAttributes
{
    /// <summary>Try every configured endpoint without a role probe.</summary>
    Any,
    /// <summary>Accept only a primary endpoint.</summary>
    Primary,
    /// <summary>Accept only a standby endpoint.</summary>
    Standby,
    /// <summary>Prefer a primary, falling back to any endpoint.</summary>
    PreferPrimary,
    /// <summary>Prefer a standby, falling back to any endpoint.</summary>
    PreferStandby,
    /// <summary>Accept only a writable endpoint.</summary>
    ReadWrite,
    /// <summary>Accept only a read-only endpoint (standby or a read-only primary).</summary>
    ReadOnly
}
