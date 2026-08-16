namespace Redirepl.Protocol;

/// <summary>
/// Every RESP3 wire type. The RESP2-era types (<c>+ - : $ *</c>) are a subset of RESP3, so this
/// enum covers both; redirepl itself speaks RESP3 only (DESIGN.md D2).
/// </summary>
public enum RespType : byte
{
    /// <summary><c>+</c></summary>
    SimpleString,

    /// <summary><c>-</c></summary>
    SimpleError,

    /// <summary><c>:</c></summary>
    Integer,

    /// <summary><c>$</c></summary>
    BulkString,

    /// <summary><c>*</c></summary>
    Array,

    /// <summary><c>_</c></summary>
    Null,

    /// <summary><c>#</c></summary>
    Boolean,

    /// <summary><c>,</c></summary>
    Double,

    /// <summary><c>(</c></summary>
    BigNumber,

    /// <summary><c>!</c></summary>
    BulkError,

    /// <summary><c>=</c></summary>
    VerbatimString,

    /// <summary><c>%</c></summary>
    Map,

    /// <summary><c>|</c></summary>
    Attribute,

    /// <summary><c>~</c></summary>
    Set,

    /// <summary><c>&gt;</c></summary>
    Push,
}

public static class RespTypeExtensions
{
    /// <summary>True for the types whose header declares an element count.</summary>
    public static bool IsAggregate(this RespType type) => type
        is RespType.Array or RespType.Map or RespType.Attribute or RespType.Set or RespType.Push;

    /// <summary>
    /// True for aggregates whose declared count is a number of key/value <em>pairs</em>, so the
    /// element count on the wire is twice the declared count.
    /// </summary>
    public static bool IsPairs(this RespType type) => type is RespType.Map or RespType.Attribute;

    /// <summary>True for the types carrying a length-prefixed payload rather than a single line.</summary>
    public static bool IsLengthPrefixed(this RespType type) => type
        is RespType.BulkString or RespType.BulkError or RespType.VerbatimString;

    public static bool IsError(this RespType type) => type is RespType.SimpleError or RespType.BulkError;

    public static byte WireByte(this RespType type) => type switch
    {
        RespType.SimpleString => (byte)'+',
        RespType.SimpleError => (byte)'-',
        RespType.Integer => (byte)':',
        RespType.BulkString => (byte)'$',
        RespType.Array => (byte)'*',
        RespType.Null => (byte)'_',
        RespType.Boolean => (byte)'#',
        RespType.Double => (byte)',',
        RespType.BigNumber => (byte)'(',
        RespType.BulkError => (byte)'!',
        RespType.VerbatimString => (byte)'=',
        RespType.Map => (byte)'%',
        RespType.Attribute => (byte)'|',
        RespType.Set => (byte)'~',
        RespType.Push => (byte)'>',
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
