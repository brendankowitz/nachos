using System.Data;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;

namespace Nachos.DataLayer.SqlServer.Storage;

/// <summary>
/// Typed parameter factories. Text parameters are never sized to a column: a value longer than its column must fail or
/// not match, never be silently truncated into a different value.
/// </summary>
internal static class SqlParameters
{
    /// <summary>The longest <c>nvarchar(n)</c>; longer text is sent as <c>nvarchar(max)</c>.</summary>
    private const int MaxSizedText = 4000;

    public static SqlParameter Text(string name, string value) =>
        new(name, SqlDbType.NVarChar, value.Length <= MaxSizedText ? MaxSizedText : -1) { Value = value };

    /// <summary>Unbounded text, such as stored JSON or an <c>OPENJSON</c> list.</summary>
    public static SqlParameter LongText(string name, string value) => new(name, SqlDbType.NVarChar, -1) { Value = value };

    public static SqlParameter Ascii(string name, string value) =>
        new(name, SqlDbType.VarChar, value.Length <= 8000 ? 8000 : -1) { Value = value };

    public static SqlParameter Time(string name, DateTimeOffset value) =>
        new(name, SqlDbType.DateTimeOffset) { Scale = 7, Value = value };

    public static SqlParameter Long(string name, long value) => new(name, SqlDbType.BigInt) { Value = value };

    public static SqlParameter Int(string name, int value) => new(name, SqlDbType.Int) { Value = value };

    public static SqlParameter Bit(string name, bool value) => new(name, SqlDbType.Bit) { Value = value };

    public static SqlParameter Decimal(string name, decimal value) =>
        new(name, SqlDbType.Decimal) { Precision = 38, Scale = 0, Value = value };

    public static SqlParameter Binary(string name, byte[] value) => new(name, SqlDbType.Binary, value.Length) { Value = value };

    public static SqlParameter Byte(string name, byte value) => new(name, SqlDbType.TinyInt) { Value = value };

    /// <summary>A <c>bigint</c> that may be <c>NULL</c>.</summary>
    public static SqlParameter OptionalLong(string name, long? value) =>
        new(name, SqlDbType.BigInt) { Value = value is { } set ? set : DBNull.Value };

    /// <summary>A <c>datetimeoffset(7)</c> that may be <c>NULL</c>.</summary>
    public static SqlParameter OptionalTime(string name, DateTimeOffset? value) =>
        new(name, SqlDbType.DateTimeOffset) { Scale = 7, Value = value is { } set ? set : DBNull.Value };

    /// <summary>Unbounded text that may be <c>NULL</c>.</summary>
    public static SqlParameter OptionalLongText(string name, string? value) =>
        new(name, SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };

    /// <summary>A <c>vector</c>; the caller has checked its length (<see cref="Vectors.Require"/>).</summary>
    public static SqlParameter Vector(string name, ReadOnlyMemory<float> value) =>
        new(name, SqlDbTypeExtensions.Vector) { Value = new SqlVector<float>(value) };
}
