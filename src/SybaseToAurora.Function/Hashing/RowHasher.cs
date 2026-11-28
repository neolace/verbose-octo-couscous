using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SybaseToAurora.Function.Hashing;

/// <summary>
/// Produces a deterministic SHA-256 fingerprint of a row's business columns.
/// </summary>
/// <remarks>
/// The canonical form is designed so that the same logical row always yields the same hash,
/// independent of process culture, time zone, column order in the query, or decimal scale:
/// <list type="bullet">
/// <item>columns are sorted by lower-cased name (ordinal), so re-ordering SELECT columns is harmless;</item>
/// <item>each field is <c>name</c>, a one-byte type tag and the value text, each length-prefixed
///       (big-endian int32) so no two different rows can serialise to the same byte stream;</item>
/// <item>NULL has its own tag and is distinct from the empty string;</item>
/// <item>numbers and dates are formatted with the invariant culture; decimals drop trailing zeros
///       (<c>1.50</c> == <c>1.5000</c>); DateTimeOffset/UTC values are normalised to UTC.</item>
/// </list>
/// Changing this algorithm changes every hash and therefore breaks dedup against existing rows:
/// bump <see cref="AlgorithmVersion"/> and follow docs/adr/0001-row-hash-dedup.md.
/// </remarks>
/// Not thread-safe: use one instance per run.
public sealed class RowHasher : IDisposable
{
    public const int AlgorithmVersion = 1;

    private readonly string[] _names;
    private readonly int[] _order;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public RowHasher(IReadOnlyList<string> columnNames)
    {
        ArgumentNullException.ThrowIfNull(columnNames);
        if (columnNames.Count == 0)
        {
            throw new ArgumentException("At least one column is required.", nameof(columnNames));
        }

        _names = columnNames.Select(n => n.ToLowerInvariant()).ToArray();
        if (_names.Distinct(StringComparer.Ordinal).Count() != _names.Length)
        {
            throw new ArgumentException("Column names must be unique (case-insensitive).", nameof(columnNames));
        }

        _order = Enumerable.Range(0, _names.Length)
            .OrderBy(i => _names[i], StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Hashes one row. <paramref name="values"/> must be in the constructor's column order.</summary>
    public byte[] Hash(ReadOnlySpan<object?> values)
    {
        if (values.Length != _names.Length)
        {
            throw new ArgumentException(
                $"Expected {_names.Length} values but got {values.Length}.", nameof(values));
        }

        var hash = _hash;
        Span<byte> prefix = stackalloc byte[4];

        BinaryPrimitives.WriteInt32BigEndian(prefix, AlgorithmVersion);
        hash.AppendData(prefix);

        foreach (var i in _order)
        {
            AppendString(hash, _names[i], prefix);
            var (tag, text) = Canonicalise(values[i]);
            hash.AppendData([tag]);
            if (text is not null)
            {
                AppendString(hash, text, prefix);
            }
        }

        return hash.GetHashAndReset();
    }

    public void Dispose() => _hash.Dispose();

    internal static (byte Tag, string? Text) Canonicalise(object? value) => value switch
    {
        null or DBNull => ((byte)'N', null),
        string s => ((byte)'S', s),
        char c => ((byte)'S', c.ToString()),
        bool b => ((byte)'B', b ? "1" : "0"),
        byte or sbyte or short or ushort or int or uint or long or ulong =>
            ((byte)'I', Convert.ToString(value, CultureInfo.InvariantCulture)),
        decimal d => ((byte)'D', NormaliseDecimal(d)),
        double d => ((byte)'F', d.ToString("R", CultureInfo.InvariantCulture)),
        float f => ((byte)'F', ((double)f).ToString("R", CultureInfo.InvariantCulture)),
        DateTime dt => ((byte)'T', FormatDateTime(dt)),
        DateTimeOffset dto => ((byte)'T', dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture)),
        DateOnly d => ((byte)'T', d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly t => ((byte)'P', t.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture)),
        TimeSpan ts => ((byte)'P', ts.ToString("c", CultureInfo.InvariantCulture)),
        Guid g => ((byte)'G', g.ToString("D")),
        byte[] bytes => ((byte)'X', Convert.ToHexString(bytes)),
        _ => ((byte)'O', Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    internal static string NormaliseDecimal(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (text.Contains('.', StringComparison.Ordinal))
        {
            text = text.TrimEnd('0').TrimEnd('.');
        }

        return text == "-0" ? "0" : text;
    }

    private static string FormatDateTime(DateTime value)
    {
        // Sybase datetime arrives as Kind=Unspecified (wall-clock); it is hashed as-is.
        // Local is converted to UTC so the host's time zone can never influence the hash.
        var normalised = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        var suffix = normalised.Kind == DateTimeKind.Utc ? "Z" : string.Empty;
        return normalised.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture) + suffix;
    }

    private static void AppendString(IncrementalHash hash, string text, Span<byte> prefix)
    {
        var byteCount = Encoding.UTF8.GetByteCount(text);
        BinaryPrimitives.WriteInt32BigEndian(prefix, byteCount);
        hash.AppendData(prefix);

        if (byteCount <= 512)
        {
            Span<byte> buffer = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text, buffer);
            hash.AppendData(buffer);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(text, rented);
            hash.AppendData(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
