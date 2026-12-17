using System.Text;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace KingbaseConnector.Protocol;

/// <summary>Framed MySQL packets: 3-byte little-endian length, sequence byte, payload.</summary>
internal sealed class PgMySqlPackets
{
    const int MaxPacketSize = 0xFFFFFF;
    readonly Stream _stream;
    int _sequence;

    internal PgMySqlPackets(Stream stream, int sequence = 0)
    { _stream = stream ?? throw new ArgumentNullException(nameof(stream)); _sequence = sequence & 0xFF; }
    internal void StartCommand() => _sequence = 0;

    internal async Task<byte[]> ReadAsync(CancellationToken token, int maximum = 64 * 1024 * 1024)
    {
        MemoryStream? combined = null;
        try
        {
            while (true)
            {
                var header = new byte[4];
                await ReadExactAsync(header, token).ConfigureAwait(false);
                var length = header[0] | (header[1] << 8) | (header[2] << 16);
                if (_sequence != header[3]) throw new IOException("Unexpected MySQL packet sequence id.");
                _sequence = (_sequence + 1) & 0xFF;
                var payload = new byte[length];
                await ReadExactAsync(payload, token).ConfigureAwait(false);
                if (combined is not null)
                {
                    if (combined.Length + length > maximum) throw new IOException("MySQL packet exceeds the configured limit.");
                    combined.Write(payload, 0, length);
                }
                else if (length == MaxPacketSize) { combined = new MemoryStream(); combined.Write(payload, 0, length); }
                else return payload;
                if (length < MaxPacketSize) return combined!.ToArray();
            }
        }
        catch { combined?.Dispose(); throw; }
    }

    internal async Task WriteAsync(byte[] payload, CancellationToken token)
    {
        if (payload is null) throw new ArgumentNullException(nameof(payload));
        var offset = 0;
        while (true)
        {
            var length = Math.Min(MaxPacketSize, payload.Length - offset);
            var header = new byte[4] { (byte)length, (byte)(length >> 8), (byte)(length >> 16), (byte)_sequence };
            await _stream.WriteAsync(header, 0, 4, token).ConfigureAwait(false);
            if (length != 0) await _stream.WriteAsync(payload, offset, length, token).ConfigureAwait(false);
            await _stream.FlushAsync(token).ConfigureAwait(false);
            _sequence = (_sequence + 1) & 0xFF;
            offset += length;
            if (length < MaxPacketSize) break;
            if (offset == payload.Length)
            {
                var empty = new byte[4] { 0, 0, 0, (byte)_sequence };
                await _stream.WriteAsync(empty, 0, 4, token).ConfigureAwait(false);
                await _stream.FlushAsync(token).ConfigureAwait(false);
                break;
            }
        }
    }

    /// <summary>Starts one logical MySQL payload whose physical packets can be consumed progressively.</summary>
    internal async Task<Payload> ReadPayloadAsync(CancellationToken token, int maximum = 64 * 1024 * 1024)
    {
        var header = new byte[4];
        await ReadExactAsync(header, token).ConfigureAwait(false);
        var length = header[0] | (header[1] << 8) | (header[2] << 16);
        if (_sequence != header[3]) throw new IOException("Unexpected MySQL packet sequence id.");
        _sequence = (_sequence + 1) & 0xFF;
        return new Payload(this, length, maximum);
    }

    internal sealed class Payload : IDisposable
    {
        readonly PgMySqlPackets _owner;
        readonly byte[] _buffer = new byte[16 * 1024];
        readonly int _maximum;
        int _bufferPosition;
        int _bufferCount;
        long _packetRemaining;
        long _total;
        bool _continuePhysical;
        bool _disposed;
        internal int FirstPacketLength { get; }
        internal bool IsSinglePacket { get; }

        internal Payload(PgMySqlPackets owner, int firstLength, int maximum)
        {
            _owner = owner;
            _maximum = maximum;
            _packetRemaining = firstLength;
            _continuePhysical = firstLength == MaxPacketSize;
            FirstPacketLength = firstLength;
            IsSinglePacket = !_continuePhysical;
        }

        async Task<bool> FillAsync(CancellationToken token)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Payload));
            if (_bufferPosition < _bufferCount) return true;
            _bufferPosition = 0;
            _bufferCount = 0;
            while (_packetRemaining == 0)
            {
                if (!_continuePhysical) return false;
                var header = new byte[4];
                await _owner.ReadExactAsync(header, token).ConfigureAwait(false);
                if (_owner._sequence != header[3]) throw new IOException("Unexpected MySQL packet sequence id.");
                _owner._sequence = (_owner._sequence + 1) & 0xFF;
                var length = header[0] | (header[1] << 8) | (header[2] << 16);
                _packetRemaining = length;
                _continuePhysical = length == MaxPacketSize;
                if (length == 0) return false;
            }
            var wanted = (int)Math.Min(_buffer.Length, _packetRemaining);
            if (_total + wanted > _maximum) throw new IOException("MySQL packet exceeds the configured limit.");
            var read = await _owner._stream.ReadAsync(_buffer, 0, wanted, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("MySQL packet stream ended unexpectedly.");
            _packetRemaining -= read;
            _total += read;
            _bufferCount = read;
            return true;
        }

        internal async Task<int> ReadByteAsync(CancellationToken token)
        {
            if (!await FillAsync(token).ConfigureAwait(false)) return -1;
            return _buffer[_bufferPosition++];
        }

        internal async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (count == 0) return 0;
            if (!await FillAsync(token).ConfigureAwait(false)) return 0;
            var copied = Math.Min(count, _bufferCount - _bufferPosition);
            Buffer.BlockCopy(_buffer, _bufferPosition, buffer, offset, copied);
            _bufferPosition += copied;
            return copied;
        }

        internal async Task SkipExactAsync(long count, CancellationToken token)
        {
            while (count > 0)
            {
                if (!await FillAsync(token).ConfigureAwait(false)) throw new IOException("Truncated MySQL payload.");
                var skipped = (int)Math.Min(count, _bufferCount - _bufferPosition);
                _bufferPosition += skipped;
                count -= skipped;
            }
        }

        internal async Task<byte[]> ReadAllAsync(CancellationToken token, int maximum = 64 * 1024)
        {
            using var output = new MemoryStream();
            while (await FillAsync(token).ConfigureAwait(false))
            {
                var count = _bufferCount - _bufferPosition;
                if (output.Length + count > maximum) throw new IOException("MySQL control packet exceeds the configured limit.");
                output.Write(_buffer, _bufferPosition, count);
                _bufferPosition = _bufferCount;
            }
            return output.ToArray();
        }

        internal async Task DrainAsync(CancellationToken token)
        {
            while (await FillAsync(token).ConfigureAwait(false)) _bufferPosition = _bufferCount;
        }

        internal async Task EnsureEndAsync(CancellationToken token)
        {
            if (!await FillAsync(token).ConfigureAwait(false)) return;
            throw new IOException("Trailing MySQL row bytes.");
        }

        public void Dispose() => _disposed = true;
    }

    async Task ReadExactAsync(byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await _stream.ReadAsync(buffer, offset, buffer.Length - offset, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("MySQL packet stream ended unexpectedly.");
            offset += read;
        }
    }
}

internal sealed class PgMySqlResult
{
    internal PgMySqlResult(IReadOnlyList<string> columns, IReadOnlyList<string?[]> rows, ulong affectedRows, ulong lastInsertId,
        IReadOnlyList<PgMySqlColumn>? definitions = null, ushort warnings = 0, bool moreResults = false,
        IReadOnlyList<byte[]?[]>? rawRows = null)
    {
        Columns = columns; Rows = rows; RawRows = rawRows ?? Array.Empty<byte[]?[]>(); AffectedRows = affectedRows; LastInsertId = lastInsertId;
        ColumnDefinitions = definitions ?? Array.Empty<PgMySqlColumn>(); Warnings = warnings; MoreResults = moreResults;
    }
    internal IReadOnlyList<string> Columns { get; }
    internal IReadOnlyList<string?[]> Rows { get; }
    internal IReadOnlyList<byte[]?[]> RawRows { get; }
    internal ulong AffectedRows { get; }
    internal ulong LastInsertId { get; }
    internal IReadOnlyList<PgMySqlColumn> ColumnDefinitions { get; }
    internal ushort Warnings { get; }
    internal bool MoreResults { get; }

    internal object? GetValue(int rowIndex, int columnIndex)
    {
        if ((uint)rowIndex >= (uint)Rows.Count) throw new ArgumentOutOfRangeException(nameof(rowIndex));
        if ((uint)columnIndex >= (uint)Columns.Count) throw new ArgumentOutOfRangeException(nameof(columnIndex));
        return PgMySqlValueConverter.Convert(ColumnDefinitions[columnIndex], RawRows[rowIndex][columnIndex]);
    }
}

internal sealed class PgMySqlColumn
{
    internal PgMySqlColumn(string name, string schema, string table, string originalName, byte characterSet,
        uint length, byte typeCode, ushort flags, byte decimals)
    {
        Name = name; Schema = schema; Table = table; OriginalName = originalName; CharacterSet = characterSet;
        Length = length; TypeCode = typeCode; Flags = flags; Decimals = decimals;
    }
    internal string Name { get; }
    internal string Schema { get; }
    internal string Table { get; }
    internal string OriginalName { get; }
    internal byte CharacterSet { get; }
    internal uint Length { get; }
    internal byte TypeCode { get; }
    internal ushort Flags { get; }
    internal byte Decimals { get; }
}

internal sealed class PgMySqlException : Exception
{
    internal PgMySqlException(int number, string sqlState, string message) : base(message)
    { Number = number; SqlState = sqlState; }
    internal int Number { get; }
    internal string SqlState { get; }
    internal KingbaseException ToPublicException()
    {
        var state = SqlState.Length == 5 ? SqlState : "HY000";
        return new KingbaseException(new PgServerError(new Dictionary<byte, string>
        {
            [(byte)'C'] = state, [(byte)'M'] = Message, [(byte)'S'] = "ERROR", [(byte)'V'] = "ERROR"
        }));
    }
}

internal sealed class PgMySqlPreparedStatement
{
    internal PgMySqlPreparedStatement(uint statementId, IReadOnlyList<PgMySqlColumn> columns, int parameterCount)
    { StatementId = statementId; Columns = columns; ParameterCount = parameterCount; }
    internal uint StatementId { get; }
    internal IReadOnlyList<PgMySqlColumn> Columns { get; }
    internal int ParameterCount { get; }
}

/// <summary>Minimal native MySQL wire session: handshake/auth and COM_QUERY text results over an already opened stream.</summary>
internal interface IPgMySqlResultStream : IDisposable
{
    PgTextResult CurrentResult { get; }
    int RecordsAffected { get; }
    bool IsDisposed { get; }
    int CurrentOrdinal { get; }
    Task<bool> TryReadRowAsync(CancellationToken token);
    Task<int> SelectColumnAsync(int ordinal, CancellationToken token);
    Task<string?> GetScalarTextAsync(int ordinal, CancellationToken token);
    Task<bool> IsNullAsync(int ordinal, CancellationToken token);
    Task<byte[]?> MaterializeCurrentFieldAsync(int ordinal, CancellationToken token);
    Task EnsureFieldAsync(int ordinal, bool bytes, CancellationToken token);
    Task<long> CopyBytesAsync(int ordinal, long position, byte[]? buffer, int offset, int count, CancellationToken token);
    Task<long> CopyCharsAsync(int ordinal, long position, char[]? buffer, int offset, int count, CancellationToken token);
    Task<int> ReadCurrentFieldAsync(int ordinal, byte[] buffer, int offset, int count, CancellationToken token);
    Task<int> ReadCurrentFieldCharsAsync(int ordinal, char[] buffer, int offset, int count, CancellationToken token);
    Task<bool> NextResultAsync(CancellationToken token);
    Task DrainAsync(CancellationToken token);
}

internal sealed class PgMySqlSession : IDisposable
{
    readonly Stream _stream;
    readonly PgMySqlPackets _packets;
    readonly bool _ownsStream;
    readonly uint _capabilities;
    readonly PgCertificateTrust? _trust;
    readonly bool _tls;
    readonly string _serverVersion;
    readonly bool _isKeepAliveEnabled;
    bool _disposed;

    PgMySqlSession(Stream stream, PgMySqlPackets packets, bool ownsStream, uint capabilities, bool tls, PgCertificateTrust? trust,
        string serverVersion, bool isKeepAliveEnabled = false)
    { _stream = stream; _packets = packets; _ownsStream = ownsStream; _capabilities = capabilities; _tls = tls; _trust = trust; _serverVersion = serverVersion; _isKeepAliveEnabled = isKeepAliveEnabled; }

    internal string ServerVersion => _serverVersion;
    /// <summary>True when SO_KEEPALIVE is enabled on the socket this session opened.</summary>
    internal bool IsKeepAliveEnabled => _isKeepAliveEnabled;
    internal bool IsUsable => !_disposed;

    internal static async Task<PgMySqlSession> OpenAsync(Stream stream, string username, string database, string password,
        bool ownsStream = false, CancellationToken token = default, KingbaseSslMode sslMode = KingbaseSslMode.Disable,
        string host = "localhost", string rootCertificate = "", bool isKeepAliveEnabled = false)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        var packets = new PgMySqlPackets(stream);
        var greeting = PgMySqlHandshake.ParseGreeting(await packets.ReadAsync(token).ConfigureAwait(false));
        var tls = sslMode != KingbaseSslMode.Disable;
        var current = stream;
        PgCertificateTrust? trust = null;
        if (tls)
        {
            if (rootCertificate.Length != 0 && sslMode != KingbaseSslMode.VerifyFull)
                throw new ArgumentException("Root Certificate requires SSL Mode=VerifyFull.");
            await packets.WriteAsync(PgMySqlHandshake.BuildSslRequest(greeting), token).ConfigureAwait(false);
            if (rootCertificate.Length != 0) trust = await PgCertificateTrust.LoadAsync(rootCertificate, token).ConfigureAwait(false);
            var ssl = sslMode == KingbaseSslMode.Require
                ? new SslStream(current, leaveInnerStreamOpen: !ownsStream, (_, _, _, _) => true)
                : trust is not null ? new SslStream(current, leaveInnerStreamOpen: !ownsStream, trust.Validate)
                : new SslStream(current, leaveInnerStreamOpen: !ownsStream);
            try
            {
#if NET8_0_OR_GREATER
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host, EnabledSslProtocols = SslProtocols.None,
                    CertificateChainPolicy = trust?.CreatePolicy(), CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, token).ConfigureAwait(false);
#else
                await ssl.AuthenticateAsClientAsync(host, null, SslProtocols.None, false).ConfigureAwait(false);
#endif
                if (!ssl.IsEncrypted || !ssl.IsSigned) throw new IOException("The MySQL TLS stream is not protected.");
            }
            catch { ssl.Dispose(); trust?.Dispose(); throw; }
            current = ssl;
            packets = new PgMySqlPackets(ssl, 2);
        }
        var plugin = greeting.AuthPlugin == "" ? PgMySqlHandshake.NativePassword : greeting.AuthPlugin;
        if (plugin is not (PgMySqlHandshake.NativePassword or PgMySqlHandshake.CachingSha2Password))
            throw new NotSupportedException("Unsupported MySQL authentication plugin.");
        await packets.WriteAsync(PgMySqlHandshake.BuildHandshakeResponse(greeting, username, database, password, plugin, tls), token).ConfigureAwait(false);
        while (true)
        {
            var reply = await packets.ReadAsync(token).ConfigureAwait(false);
            if (reply.Length == 0) throw new IOException("Empty MySQL authentication packet.");
            if (reply[0] == 0x00) return new PgMySqlSession(current, packets, ownsStream, greeting.Capabilities | (tls ? PgMySqlHandshake.ClientSsl : 0), tls, trust, greeting.ServerVersion, isKeepAliveEnabled);
            if (reply[0] == 0xFF) throw ParseError(reply, greeting.Capabilities);
            if (reply[0] == 0xFE)
            {
                var end = Array.IndexOf(reply, (byte)0, 1);
                if (end < 0) throw new IOException("Invalid MySQL auth switch packet.");
                plugin = Encoding.ASCII.GetString(reply, 1, end - 1);
                var seedLength = reply.Length - end - 1;
                var seed = new byte[seedLength];
                Buffer.BlockCopy(reply, end + 1, seed, 0, seedLength);
                if (seed.Length > 0 && seed[seed.Length - 1] == 0) Array.Resize(ref seed, seed.Length - 1);
                await packets.WriteAsync(PgMySqlHandshake.Scramble(plugin, password, seed), token).ConfigureAwait(false);
                continue;
            }
            if (reply[0] == 0x01)
            {
                if (reply.Length < 2) throw new IOException("Truncated MySQL auth continuation packet.");
                if (reply[1] == 0x03) continue;
                if (reply[1] == 0x04)
                {
                    if (!tls) throw new NotSupportedException("MySQL caching_sha2_password full authentication requires a TLS transport.");
                    var clear = Encoding.UTF8.GetBytes(password + "\0");
                    await packets.WriteAsync(clear, token).ConfigureAwait(false);
                    continue;
                }
                throw new NotSupportedException("Unsupported MySQL authentication continuation.");
            }
            throw new IOException("Unexpected MySQL authentication packet.");
        }
    }

    internal async Task<PgMySqlResult> QueryAsync(string sql, CancellationToken token = default) =>
        (await QueryManyAsync(sql, token).ConfigureAwait(false))[0];

    /// <summary>Sends COM_RESET_CONNECTION so a pooled session cannot leak server-side state to its next borrower.</summary>
    internal async Task ResetSessionAsync(CancellationToken token = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlSession));
        _packets.StartCommand();
        await _packets.WriteAsync(new byte[] { 0x1F }, token).ConfigureAwait(false);
        var reply = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (reply.Length == 0) throw new IOException("Empty MySQL reset response.");
        if (reply[0] == 0xFF) throw ParseError(reply, _capabilities);
        if (reply[0] != 0x00) throw new IOException("Invalid MySQL reset response.");
    }

    internal async Task<PgMySqlPreparedStatement> PrepareStatementAsync(string sql, CancellationToken token = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlSession));
        if (sql is null) throw new ArgumentNullException(nameof(sql));
        var encoded = Encoding.UTF8.GetBytes(sql);
        var command = new byte[encoded.Length + 1];
        command[0] = 0x16;
        Buffer.BlockCopy(encoded, 0, command, 1, encoded.Length);
        _packets.StartCommand();
        await _packets.WriteAsync(command, token).ConfigureAwait(false);
        var reply = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (reply.Length == 0) throw new IOException("Empty MySQL COM_STMT_PREPARE response.");
        if (reply[0] == 0xFF) throw ParseError(reply, _capabilities);
        if (reply[0] != 0 || reply.Length < 12) throw new IOException("Invalid MySQL COM_STMT_PREPARE response.");
        var statementId = (uint)(reply[1] | (reply[2] << 8) | (reply[3] << 16) | (reply[4] << 24));
        var columns = reply[5] | (reply[6] << 8);
        var parameters = reply[7] | (reply[8] << 8);
        for (var i = 0; i < parameters; i++) _ = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (parameters > 0) _ = await ExpectSetTerminatorAsync(token).ConfigureAwait(false);
        var definitions = new PgMySqlColumn[columns];
        for (var i = 0; i < columns; i++)
            definitions[i] = ParseColumnDefinition(await _packets.ReadAsync(token).ConfigureAwait(false));
        if (columns > 0) _ = await ExpectSetTerminatorAsync(token).ConfigureAwait(false);
        return new PgMySqlPreparedStatement(statementId, definitions, parameters);
    }

    internal async Task CloseStatementAsync(uint statementId, CancellationToken token = default)
    {
        if (_disposed) return;
        _packets.StartCommand();
        var payload = new byte[] { 0x19, (byte)statementId, (byte)(statementId >> 8), (byte)(statementId >> 16), (byte)(statementId >> 24) };
        await _packets.WriteAsync(payload, token).ConfigureAwait(false);
    }

    /// <summary>Executes COM_QUERY and consumes every result set, including multi-result status continuations.</summary>
    internal async Task<IReadOnlyList<PgMySqlResult>> QueryManyAsync(string sql, CancellationToken token = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlSession));
        if (sql is null) throw new ArgumentNullException(nameof(sql));
        var encoded = Encoding.UTF8.GetBytes(sql);
        var command = new byte[encoded.Length + 1];
        command[0] = 0x03;
        Buffer.BlockCopy(encoded, 0, command, 1, encoded.Length);
        _packets.StartCommand();
        await _packets.WriteAsync(command, token).ConfigureAwait(false);
        var first = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (first.Length == 0) throw new IOException("Empty MySQL query response.");
        return await ReadResultsAsync(first, binary: false, token).ConfigureAwait(false);
    }

    /// <summary>Executes a server prepared statement with binary parameters and decodes binary result rows.</summary>
    internal async Task<IReadOnlyList<PgMySqlResult>> ExecutePreparedAsync(uint statementId,
        IReadOnlyList<KingbaseParameter> parameters, CancellationToken token = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlSession));
        if (statementId == 0) throw new ArgumentOutOfRangeException(nameof(statementId));
        var command = PgMySqlBinary.BuildExecute(statementId, parameters);
        _packets.StartCommand();
        await _packets.WriteAsync(command, token).ConfigureAwait(false);
        var first = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (first.Length == 0) throw new IOException("Empty MySQL prepared execution response.");
        return await ReadResultsAsync(first, binary: true, token).ConfigureAwait(false);
    }

    internal async Task<ResultStream> OpenTextStreamAsync(string sql, CancellationToken token = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlSession));
        if (sql is null) throw new ArgumentNullException(nameof(sql));
        var encoded = Encoding.UTF8.GetBytes(sql);
        var command = new byte[encoded.Length + 1];
        command[0] = 0x03;
        Buffer.BlockCopy(encoded, 0, command, 1, encoded.Length);
        _packets.StartCommand();
        await _packets.WriteAsync(command, token).ConfigureAwait(false);
        var first = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (first.Length == 0) throw new IOException("Empty MySQL streaming query response.");
        return await ResultStream.StartAsync(this, first, binary: false, token).ConfigureAwait(false);
    }

    internal async Task<ResultStream> OpenPreparedStreamAsync(uint statementId,
        IReadOnlyList<KingbaseParameter> parameters, CancellationToken token = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PgMySqlSession));
        if (statementId == 0) throw new ArgumentOutOfRangeException(nameof(statementId));
        var command = PgMySqlBinary.BuildExecute(statementId, parameters);
        _packets.StartCommand();
        await _packets.WriteAsync(command, token).ConfigureAwait(false);
        var first = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (first.Length == 0) throw new IOException("Empty MySQL prepared streaming response.");
        return await ResultStream.StartAsync(this, first, binary: true, token).ConfigureAwait(false);
    }

    async Task<IReadOnlyList<PgMySqlResult>> ReadResultsAsync(byte[] first, bool binary, CancellationToken token)
    {
        var results = new List<PgMySqlResult>();
        while (true)
        {
            if (first[0] == 0xFF) throw ParseError(first, _capabilities);
            if (first[0] == 0x00)
            {
                var ok = ParseOk(first, Array.Empty<string>(), Array.Empty<string?[]>());
                results.Add(ok);
                if (!ok.MoreResults) break;
            }
            else
            {
                var result = await ReadResultSetAsync(first, binary, token).ConfigureAwait(false);
                results.Add(result);
                if (!result.MoreResults) break;
            }
            first = await _packets.ReadAsync(token).ConfigureAwait(false);
            if (first.Length == 0) throw new IOException("Empty MySQL query response.");
        }
        return results;
    }

    async Task<PgMySqlResult> ReadResultSetAsync(byte[] first, bool binary, CancellationToken token)
    {
        var offset = 0;
        var columnCount = ReadLenEncInt(first, ref offset);
        if (columnCount <= 0 || columnCount > 4096 || offset != first.Length) throw new IOException("Invalid MySQL result column count.");
        var columns = new string[columnCount];
        var definitions = new PgMySqlColumn[columnCount];
        for (var i = 0; i < columnCount; i++)
        {
            definitions[i] = ParseColumnDefinition(await _packets.ReadAsync(token).ConfigureAwait(false));
            columns[i] = definitions[i].Name;
        }
        _ = await ExpectSetTerminatorAsync(token).ConfigureAwait(false);
        var rows = new List<string?[]>();
        var rawRows = new List<byte[]?[]>();
        ushort warnings = 0;
        var more = false;
        while (true)
        {
            var packet = await _packets.ReadAsync(token).ConfigureAwait(false);
            if (packet.Length == 0) throw new IOException("Empty MySQL row packet.");
            if (packet[0] == 0xFF) throw ParseError(packet, _capabilities);
            if (IsTerminator(packet)) { (warnings, more) = ParseEof(packet); break; }
            byte[]?[] rawRow;
            if (binary)
            {
                rawRow = PgMySqlBinary.DecodeRow(definitions, packet);
            }
            else
            {
                rawRow = new byte[]?[columnCount];
                var position = 0;
                for (var i = 0; i < columnCount; i++) rawRow[i] = ReadLenEncBytes(packet, ref position);
                if (position != packet.Length) throw new IOException("Trailing MySQL row bytes.");
            }
            var row = new string?[columnCount];
            for (var i = 0; i < columnCount; i++)
                row[i] = rawRow[i] is null ? null : Encoding.UTF8.GetString(rawRow[i]!);
            rows.Add(row);
            rawRows.Add(rawRow);
        }
        return new PgMySqlResult(columns, rows, 0, 0, definitions, warnings, more, rawRows);
    }

    static PgMySqlColumn ParseColumnDefinition(byte[] definition)
    {
        var position = 0;
        _ = ReadLenEncString(definition, ref position) ?? throw new IOException("MySQL column catalog cannot be NULL.");
        var schema = ReadLenEncString(definition, ref position) ?? "";
        var table = ReadLenEncString(definition, ref position) ?? "";
        _ = ReadLenEncString(definition, ref position); // org_table
        var name = ReadLenEncString(definition, ref position) ?? throw new IOException("MySQL column name cannot be NULL.");
        var orgName = ReadLenEncString(definition, ref position) ?? name;
        var fixedLength = ReadLenEncInt(definition, ref position);
        if (fixedLength < 12 || definition.Length - position < 12) throw new IOException("Truncated MySQL column definition.");
        var charset = definition[position];
        var length = (uint)(definition[position + 2] | (definition[position + 3] << 8) |
            (definition[position + 4] << 16) | (definition[position + 5] << 24));
        var typeCode = definition[position + 6];
        var flags = (ushort)(definition[position + 7] | (definition[position + 8] << 8));
        var decimals = definition[position + 9];
        position += 12;
        if (position != definition.Length) throw new IOException("Trailing MySQL column definition bytes.");
        return new PgMySqlColumn(name, schema, table, orgName, charset, length, typeCode, flags, decimals);
    }

    internal Task QuitAsync(CancellationToken token = default)
    {
        if (_disposed) return Task.CompletedTask;
        _packets.StartCommand();
        return _packets.WriteAsync(new byte[] { 0x01 }, token);
    }

    async Task<byte[]> ExpectSetTerminatorAsync(CancellationToken token)
    {
        var packet = await _packets.ReadAsync(token).ConfigureAwait(false);
        if (packet.Length == 0 || !IsTerminator(packet)) throw new IOException("Missing MySQL result-set terminator.");
        return packet;
    }

    static bool IsTerminator(byte[] packet) => packet[0] == 0xFE && packet.Length < 9;

    PgMySqlResult ParseOk(byte[] packet, IReadOnlyList<string> columns, IReadOnlyList<string?[]> rows)
    {
        var position = 1;
        var affected = ReadLenEncIntOrZero(packet, ref position);
        var insertId = ReadLenEncIntOrZero(packet, ref position);
        ushort warnings = 0;
        var more = false;
        if (packet.Length - position >= 2)
        {
            var status = (ushort)(packet[position] | (packet[position + 1] << 8));
            more = (status & 0x0008) != 0;
            if (packet.Length - position >= 4) warnings = (ushort)(packet[position + 2] | (packet[position + 3] << 8));
        }
        return new PgMySqlResult(columns, rows, affected, insertId, null, warnings, more);
    }

    static (ushort Warnings, bool MoreResults) ParseEof(byte[] packet)
    {
        if (packet.Length < 5) return (0, false);
        var warnings = (ushort)(packet[1] | (packet[2] << 8));
        var status = (ushort)(packet[3] | (packet[4] << 8));
        return (warnings, (status & 0x0008) != 0);
    }

    static PgMySqlException ParseError(byte[] packet, uint capabilities)
    {
        if (packet.Length < 3) throw new IOException("Truncated MySQL error packet.");
        var number = packet[1] | (packet[2] << 8);
        var offset = 3;
        var state = "";
        if ((capabilities & PgMySqlHandshake.Protocol41) != 0 && packet.Length >= 9 && packet[offset] == (byte)'#')
        {
            state = Encoding.ASCII.GetString(packet, offset + 1, 5);
            offset += 6;
        }
        var message = Encoding.UTF8.GetString(packet, offset, packet.Length - offset);
        return new PgMySqlException(number, state, message);
    }

    static ulong ReadLenEncIntOrZero(byte[] packet, ref int offset)
    {
        if (offset >= packet.Length) return 0;
        if (packet[offset] == 0xFB) { offset++; return 0; }
        return (ulong)ReadLenEncInt(packet, ref offset);
    }

    static int ReadLenEncInt(byte[] packet, ref int offset)
    {
        if (offset >= packet.Length) throw new IOException("Truncated MySQL length-encoded integer.");
        var first = packet[offset++];
        if (first < 0xFB) return first;
        if (first == 0xFC)
        {
            if (packet.Length - offset < 2) throw new IOException("Truncated MySQL length-encoded integer.");
            var value = packet[offset] | (packet[offset + 1] << 8); offset += 2; return value;
        }
        if (first == 0xFD)
        {
            if (packet.Length - offset < 3) throw new IOException("Truncated MySQL length-encoded integer.");
            var value = packet[offset] | (packet[offset + 1] << 8) | (packet[offset + 2] << 16); offset += 3; return value;
        }
        if (first == 0xFE)
        {
            if (packet.Length - offset < 8) throw new IOException("Truncated MySQL length-encoded integer.");
            ulong value = 0;
            for (var i = 0; i < 8; i++) value |= (ulong)packet[offset + i] << (i * 8);
            offset += 8;
            if (value > int.MaxValue) throw new IOException("MySQL length-encoded integer is too large.");
            return (int)value;
        }
        throw new IOException("Invalid MySQL length-encoded integer.");
    }

    static string? ReadLenEncString(byte[] packet, ref int offset)
    {
        var bytes = ReadLenEncBytes(packet, ref offset);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    static byte[]? ReadLenEncBytes(byte[] packet, ref int offset)
    {
        if (offset >= packet.Length) throw new IOException("Truncated MySQL length-encoded string.");
        if (packet[offset] == 0xFB) { offset++; return null; }
        var length = ReadLenEncInt(packet, ref offset);
        if (length < 0 || length > packet.Length - offset) throw new IOException("Truncated MySQL length-encoded string.");
        var value = new byte[length];
        Buffer.BlockCopy(packet, offset, value, 0, length);
        offset += length;
        return value;
    }

    /// <summary>Streams result rows field-by-field so large BLOB/string values are not materialized as a whole row.</summary>
    internal sealed class ResultStream : IPgMySqlResultStream
    {
        readonly PgMySqlSession _session;
        readonly bool _binary;
        readonly byte[] _discard = new byte[8192];
        readonly byte[] _decodeInput = new byte[4096];
        readonly char[] _decodeChars = new char[4096];
        PgMySqlStreamShape? _shape;
        PgTextResult? _current;
        byte[]? _nullBitmap;
        PgMySqlPackets.Payload? _row;
        bool _rowActive;
        bool _ended;
        bool _moreResults;
        bool _disposed;
        int _recordsAffected = -1;
        int _pendingFirst = -1;
        int _ordinal = -1;
        bool _fieldSelected;
        long _fieldLength;
        long _fieldPosition;
        long _fieldRemaining;
        byte[]? _fieldContent;
        bool _scalarCached;
        string? _scalarText;
        Decoder? _fieldDecoder;
        bool _fieldDecoderFlushed;
        int _charPosition;
        int _charCount;
        long _charRead;

        ResultStream(PgMySqlSession session, bool binary) { _session = session; _binary = binary; }

        public PgTextResult CurrentResult => _current ?? throw new InvalidOperationException("The MySQL result stream is not positioned on a result.");
        public int RecordsAffected => _recordsAffected;
        public bool IsDisposed => _disposed;
        public int CurrentOrdinal => _rowActive && _fieldSelected ? _ordinal : -1;

        internal static async Task<ResultStream> StartAsync(PgMySqlSession session, byte[] first, bool binary, CancellationToken token)
        {
            var stream = new ResultStream(session, binary);
            await stream.ApplyFirstAsync(first, token).ConfigureAwait(false);
            return stream;
        }

        async Task ApplyFirstAsync(byte[] first, CancellationToken token)
        {
            if (first.Length == 0) throw new IOException("Empty MySQL query response.");
            if (first[0] == 0xFF) throw ParseError(first, _session._capabilities);
            ResetRowState();
            if (first[0] == 0x00)
            {
                var ok = _session.ParseOk(first, Array.Empty<string>(), Array.Empty<string?[]>());
                _recordsAffected = AddAffected(_recordsAffected, ok.AffectedRows);
                _current = new PgTextResult(Array.Empty<PgColumnDescription>(), Array.Empty<IReadOnlyList<string?>>(),
                    "UPDATE " + ok.AffectedRows.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _ended = true;
                _moreResults = ok.MoreResults;
                _shape = null;
                return;
            }
            var offset = 0;
            var columnCount = ReadLenEncInt(first, ref offset);
            if (columnCount <= 0 || columnCount > 4096 || offset != first.Length) throw new IOException("Invalid MySQL result column count.");
            var definitions = new PgMySqlColumn[columnCount];
            for (var i = 0; i < columnCount; i++)
                definitions[i] = ParseColumnDefinition(await _session._packets.ReadAsync(token).ConfigureAwait(false));
            var terminator = await _session._packets.ReadAsync(token).ConfigureAwait(false);
            if (terminator.Length == 0 || !IsTerminator(terminator)) throw new IOException("Missing MySQL result-set terminator.");
            _shape = PgMySqlResultAdapter.CreateStreamShape(definitions);
            _current = _shape.Header;
            _ended = false;
            _moreResults = false;
        }

        static int AddAffected(int current, ulong affected)
        {
            var total = (current < 0 ? 0L : current) + checked((long)affected);
            if (total > int.MaxValue) throw new OverflowException("MySQL affected row count exceeds Int32.");
            return (int)total;
        }

        void ResetRowState()
        {
            _row?.Dispose();
            _row = null;
            _rowActive = false;
            _nullBitmap = null;
            _pendingFirst = -1;
            _ordinal = -1;
            ClearFieldState();
        }

        void ClearFieldState()
        {
            _fieldSelected = false;
            _fieldLength = 0;
            _fieldPosition = 0;
            _fieldRemaining = 0;
            _fieldContent = null;
            _scalarCached = false;
            _scalarText = null;
            _fieldDecoder = null;
            _fieldDecoderFlushed = false;
            _charPosition = 0;
            _charCount = 0;
            _charRead = 0;
        }

        public async Task<bool> TryReadRowAsync(CancellationToken token)
        {
            if (_disposed) throw new InvalidOperationException("The MySQL result stream is closed.");
            if (_ended || _shape is null) return false;
            if (_rowActive) await DrainCurrentRowAsync(token).ConfigureAwait(false);
            var payload = await _session._packets.ReadPayloadAsync(token).ConfigureAwait(false);
            try
            {
                var first = await payload.ReadByteAsync(token).ConfigureAwait(false);
                if (first < 0) throw new IOException("Empty MySQL row packet.");
                if (first == 0xFF)
                {
                    var rest = await payload.ReadAllAsync(token).ConfigureAwait(false);
                    var error = new byte[rest.Length + 1];
                    error[0] = 0xFF;
                    Buffer.BlockCopy(rest, 0, error, 1, rest.Length);
                    throw ParseError(error, _session._capabilities);
                }
                if (first == 0xFE && payload.IsSinglePacket && payload.FirstPacketLength < 9)
                {
                    var rest = await payload.ReadAllAsync(token).ConfigureAwait(false);
                    var eof = new byte[rest.Length + 1];
                    eof[0] = 0xFE;
                    Buffer.BlockCopy(rest, 0, eof, 1, rest.Length);
                    _ended = true;
                    _moreResults = ParseEof(eof).MoreResults;
                    payload.Dispose();
                    return false;
                }
                if (_binary)
                {
                    if (first != 0x00) throw new IOException("Invalid MySQL binary row header.");
                    var bitmapLength = (_shape.Definitions.Length + 7 + 2) / 8;
                    var bitmap = new byte[bitmapLength];
                    var got = 0;
                    while (got < bitmap.Length)
                    {
                        var count = await payload.ReadAsync(bitmap, got, bitmap.Length - got, token).ConfigureAwait(false);
                        if (count == 0) throw new IOException("Truncated MySQL binary row null bitmap.");
                        got += count;
                    }
                    _nullBitmap = bitmap;
                }
                else _pendingFirst = first;
                _row = payload;
                _rowActive = true;
                _ordinal = -1;
                ClearFieldState();
                return true;
            }
            catch
            {
                payload.Dispose();
                throw;
            }
        }

        async Task DrainCurrentRowAsync(CancellationToken token)
        {
            if (!_rowActive) return;
            var count = _shape!.Definitions.Length;
            while (_ordinal + 1 < count)
            {
                await SelectColumnAsync(_ordinal + 1, token).ConfigureAwait(false);
                await SkipCurrentFieldAsync(token).ConfigureAwait(false);
            }
            await SkipCurrentFieldAsync(token).ConfigureAwait(false);
            await _row!.EnsureEndAsync(token).ConfigureAwait(false);
            ResetRowState();
        }

        public async Task<int> SelectColumnAsync(int ordinal, CancellationToken token)
        {
            if (_disposed) throw new InvalidOperationException("The MySQL result stream is closed.");
            if (!_rowActive) throw new InvalidOperationException("The MySQL reader is not positioned on a row.");
            var count = _shape!.Definitions.Length;
            if (ordinal < 0 || ordinal >= count) throw new IndexOutOfRangeException("Invalid MySQL result column ordinal.");
            if (ordinal < _ordinal) throw new InvalidOperationException("Sequential columns cannot move backwards.");
            if (ordinal == _ordinal && _fieldSelected) return (int)_fieldLength;
            if (_fieldSelected) await SkipCurrentFieldAsync(token).ConfigureAwait(false);
            while (_ordinal + 1 < ordinal)
            {
                _ordinal++;
                ClearFieldState();
                await SelectCurrentFieldAsync(_ordinal, token).ConfigureAwait(false);
                await SkipCurrentFieldAsync(token).ConfigureAwait(false);
            }
            _ordinal = ordinal;
            ClearFieldState();
            await SelectCurrentFieldAsync(ordinal, token).ConfigureAwait(false);
            return (int)_fieldLength;
        }

        async Task SelectCurrentFieldAsync(int ordinal, CancellationToken token)
        {
            var definition = _shape!.Definitions[ordinal];
            _fieldSelected = true;
            if (_binary)
            {
                var bit = (ordinal + 2) >> 3;
                if ((_nullBitmap![bit] & (1 << ((ordinal + 2) & 7))) != 0)
                {
                    _fieldLength = -1;
                    _fieldRemaining = 0;
                    _fieldPosition = 0;
                    _fieldContent = null;
                    return;
                }
                var type = definition.TypeCode;
                int width;
                switch (type)
                {
                    case 0x01: width = 1; break;
                    case 0x02:
                    case 0x0D: width = 2; break;
                    case 0x03:
                    case 0x09:
                    case 0x04: width = 4; break;
                    case 0x08:
                    case 0x05: width = 8; break;
                    case 0x07:
                    case 0x0A:
                    case 0x0C:
                    case 0x11:
                    case 0x12:
                    case 0x0B:
                    case 0x13:
                        {
                            var lengthByte = await _row!.ReadByteAsync(token).ConfigureAwait(false);
                            if (lengthByte is < 0 or > 12) throw new IOException("Invalid MySQL binary temporal length.");
                            var encoded = new byte[lengthByte + 1];
                            encoded[0] = (byte)lengthByte;
                            if (lengthByte > 0) await ReadRowExactAsync(encoded, 1, lengthByte, token).ConfigureAwait(false);
                            var text = PgMySqlBinary.DecodeTemporalText(type, encoded);
                            var bytes = Encoding.ASCII.GetBytes(text);
                            _fieldContent = bytes;
                            _fieldLength = bytes.Length;
                            _fieldPosition = 0;
                            _fieldRemaining = bytes.Length;
                            return;
                        }
                    case 0x00:
                    case 0xF6:
                    case 0x0F:
                    case 0x10:
                    case 0xF5:
                    case 0xF7:
                    case 0xF8:
                    case 0xF9:
                    case 0xFA:
                    case 0xFB:
                    case 0xFC:
                    case 0xFD:
                    case 0xFE:
                    case 0xFF:
                        _fieldLength = await ReadLengthEncodedLengthAsync(token).ConfigureAwait(false);
                        if (_fieldLength < 0) _fieldLength = 0;
                        _fieldPosition = 0;
                        _fieldRemaining = _fieldLength;
                        _fieldContent = null;
                        return;
                    case 0x06:
                        _fieldLength = -1;
                        _fieldRemaining = 0;
                        _fieldPosition = 0;
                        _fieldContent = null;
                        return;
                    default:
                        throw new IOException("Unsupported MySQL binary column type " + type.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                }
                var raw = new byte[width];
                await ReadRowExactAsync(raw, 0, width, token).ConfigureAwait(false);
                var numeric = Encoding.ASCII.GetBytes(PgMySqlBinary.DecodeNumericText(definition, raw));
                _fieldContent = numeric;
                _fieldLength = numeric.Length;
                _fieldPosition = 0;
                _fieldRemaining = numeric.Length;
                return;
            }
            else
            {
                var length = await ReadLengthEncodedLengthAsync(token).ConfigureAwait(false);
                _fieldLength = length;
                _fieldPosition = 0;
                _fieldRemaining = length < 0 ? 0 : length;
                _fieldContent = null;
            }
        }

        async Task ReadRowExactAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            while (count > 0)
            {
                var read = await _row!.ReadAsync(buffer, offset, count, token).ConfigureAwait(false);
                if (read == 0) throw new IOException("Truncated MySQL field value.");
                offset += read;
                count -= read;
            }
        }

        async Task<int> ReadLengthEncodedLengthAsync(CancellationToken token)
        {
            int first;
            if (_pendingFirst >= 0) { first = _pendingFirst; _pendingFirst = -1; }
            else first = await _row!.ReadByteAsync(token).ConfigureAwait(false);
            if (first < 0) throw new IOException("Truncated MySQL length-encoded value.");
            if (first < 0xFB) return first;
            if (first == 0xFB) return -1;
            var count = first == 0xFC ? 2 : first == 0xFD ? 3 : first == 0xFE ? 8 : -1;
            if (count < 0) throw new IOException("Invalid MySQL length-encoded value.");
            var bytes = new byte[count];
            await ReadRowExactAsync(bytes, 0, count, token).ConfigureAwait(false);
            if (count == 2) return bytes[0] | (bytes[1] << 8);
            if (count == 3) return bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
            ulong wide = 0;
            for (var i = 0; i < 8; i++) wide |= (ulong)bytes[i] << (i * 8);
            if (wide > int.MaxValue) throw new IOException("MySQL length-encoded value exceeds the supported size.");
            return (int)wide;
        }

        public async Task<string?> GetScalarTextAsync(int ordinal, CancellationToken token)
        {
            await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            if (_scalarCached) return _scalarText;
            if (_fieldLength < 0)
            {
                _scalarCached = true;
                _scalarText = null;
                return null;
            }
            var raw = await MaterializeCurrentFieldAsync(ordinal, token).ConfigureAwait(false);
            _scalarText = _shape!.ConvertScalar(ordinal, raw);
            _scalarCached = true;
            return _scalarText;
        }

        public async Task<bool> IsNullAsync(int ordinal, CancellationToken token) =>
            await SelectColumnAsync(ordinal, token).ConfigureAwait(false) < 0;

        public async Task<byte[]?> MaterializeCurrentFieldAsync(int ordinal, CancellationToken token)
        {
            await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            if (_fieldLength < 0) return null;
            if (_fieldPosition > 0) throw new InvalidOperationException("A partially consumed sequential field cannot be materialized.");
            if (_fieldContent is not null) return _fieldContent;
            var bytes = new byte[checked((int)_fieldLength)];
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = await _row!.ReadAsync(bytes, offset, bytes.Length - offset, token).ConfigureAwait(false);
                if (read == 0) throw new IOException("Truncated MySQL field value.");
                offset += read;
            }
            _fieldContent = bytes;
            _fieldPosition = 0;
            _fieldRemaining = _fieldLength;
            return bytes;
        }

        async Task SkipCurrentFieldAsync(CancellationToken token)
        {
            if (!_fieldSelected || _fieldLength < 0) return;
            if (_fieldContent is not null)
            {
                _fieldPosition = _fieldLength;
                _fieldRemaining = 0;
                return;
            }
            while (_fieldRemaining > 0)
            {
                var read = await _row!.ReadAsync(_discard, 0, (int)Math.Min(_discard.Length, _fieldRemaining), token).ConfigureAwait(false);
                if (read == 0) throw new IOException("Truncated MySQL field value.");
                _fieldPosition += read;
                _fieldRemaining -= read;
            }
        }

        public async Task EnsureFieldAsync(int ordinal, bool bytes, CancellationToken token)
        {
            var length = await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            var clr = PgMySqlTypeMap.GetClrType(_shape!.Definitions[ordinal]);
            if (clr != (bytes ? typeof(byte[]) : typeof(string)))
                throw new InvalidCastException("This column does not support the requested field reader.");
            if (length < 0) throw new InvalidCastException("A NULL column has no field reader.");
        }

        public async Task<long> CopyBytesAsync(int ordinal, long position, byte[]? buffer, int offset, int count, CancellationToken token)
        {
            var length = await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            if (PgMySqlTypeMap.GetClrType(_shape!.Definitions[ordinal]) != typeof(byte[]))
                throw new InvalidCastException("This column does not support the requested field reader.");
            if (length < 0) throw new InvalidCastException("A NULL column has no field reader.");
            if (buffer is null)
            {
                var raw = await MaterializeCurrentFieldAsync(ordinal, token).ConfigureAwait(false);
                return raw!.Length;
            }
            if (position < _fieldPosition) throw new InvalidOperationException("Sequential field offsets cannot move backwards.");
            var skip = position - _fieldPosition;
            while (skip > 0)
            {
                var read = await ReadCurrentFieldAsync(ordinal, _discard, 0, (int)Math.Min(skip, _discard.Length), token).ConfigureAwait(false);
                if (read == 0) return 0;
                skip -= read;
            }
            return await ReadCurrentFieldAsync(ordinal, buffer, offset, count, token).ConfigureAwait(false);
        }

        public async Task<long> CopyCharsAsync(int ordinal, long position, char[]? buffer, int offset, int count, CancellationToken token)
        {
            var length = await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            if (PgMySqlTypeMap.GetClrType(_shape!.Definitions[ordinal]) != typeof(string))
                throw new InvalidCastException("This column does not support the requested field reader.");
            if (length < 0) throw new InvalidCastException("A NULL column has no field reader.");
            if (buffer is null)
            {
                if (_charRead == 0 && _fieldPosition == 0 && _charPosition == _charCount)
                {
                    var raw = await MaterializeCurrentFieldAsync(ordinal, token).ConfigureAwait(false);
                    return Encoding.UTF8.GetString(raw!).Length;
                }
                var scratch = new char[4096];
                while (await ReadCurrentFieldCharsAsync(ordinal, scratch, 0, scratch.Length, token).ConfigureAwait(false) != 0) { }
                return _charRead;
            }
            if (position < _charRead) throw new InvalidOperationException("Sequential field offsets cannot move backwards.");
            var skip = position - _charRead;
            while (skip > 0)
            {
                var read = await ReadCurrentFieldCharsAsync(ordinal, _decodeChars, 0, (int)Math.Min(skip, _decodeChars.Length), token).ConfigureAwait(false);
                if (read == 0) return 0;
                skip -= read;
            }
            return await ReadCurrentFieldCharsAsync(ordinal, buffer, offset, count, token).ConfigureAwait(false);
        }

        public async Task<int> ReadCurrentFieldAsync(int ordinal, byte[] buffer, int offset, int count, CancellationToken token)
        {
            await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            if (count == 0 || _fieldLength < 0 || _fieldRemaining == 0) return 0;
            var take = (int)Math.Min(count, _fieldRemaining);
            if (_fieldContent is not null)
            {
                Buffer.BlockCopy(_fieldContent, (int)_fieldPosition, buffer, offset, take);
                _fieldPosition += take;
                _fieldRemaining -= take;
                return take;
            }
            var read = await _row!.ReadAsync(buffer, offset, take, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("Truncated MySQL field value.");
            _fieldPosition += read;
            _fieldRemaining -= read;
            return read;
        }

        public async Task<int> ReadCurrentFieldCharsAsync(int ordinal, char[] buffer, int offset, int count, CancellationToken token)
        {
            await SelectColumnAsync(ordinal, token).ConfigureAwait(false);
            if (PgMySqlTypeMap.GetClrType(_shape!.Definitions[ordinal]) != typeof(string))
                throw new InvalidCastException("This column does not support the requested field reader.");
            if (_fieldLength < 0) throw new InvalidCastException("A NULL column has no field reader.");
            if (count == 0) return 0;
            if (_charPosition < _charCount)
            {
                var copied = Math.Min(count, _charCount - _charPosition);
                Array.Copy(_decodeChars, _charPosition, buffer, offset, copied);
                _charPosition += copied;
                _charRead += copied;
                return copied;
            }
            if (_fieldDecoderFlushed) return 0;
            _fieldDecoder ??= Encoding.UTF8.GetDecoder();
            while (_charPosition == _charCount)
            {
                var raw = await ReadCurrentFieldAsync(ordinal, _decodeInput, 0, _decodeInput.Length, token).ConfigureAwait(false);
                if (raw == 0)
                {
                    _fieldDecoder.Convert(_decodeInput, 0, 0, _decodeChars, 0, _decodeChars.Length, true, out _, out var tail, out _);
                    _charPosition = 0;
                    _charCount = tail;
                    _fieldDecoderFlushed = true;
                    if (tail == 0) return 0;
                }
                else
                {
                    _fieldDecoder.Convert(_decodeInput, 0, raw, _decodeChars, 0, _decodeChars.Length, false, out _, out var chars, out _);
                    _charPosition = 0;
                    _charCount = chars;
                }
            }
            var took = Math.Min(count, _charCount - _charPosition);
            Array.Copy(_decodeChars, _charPosition, buffer, offset, took);
            _charPosition += took;
            _charRead += took;
            return took;
        }

        public async Task<bool> NextResultAsync(CancellationToken token)
        {
            if (_disposed) throw new InvalidOperationException("The MySQL result stream is closed.");
            if (_current is null) throw new InvalidOperationException("The MySQL result stream has not started.");
            while (!_ended)
            {
                if (await TryReadRowAsync(token).ConfigureAwait(false)) continue;
            }
            if (!_moreResults) return false;
            var first = await _session._packets.ReadAsync(token).ConfigureAwait(false);
            _moreResults = false;
            await ApplyFirstAsync(first, token).ConfigureAwait(false);
            return true;
        }

        public async Task DrainAsync(CancellationToken token)
        {
            if (_disposed) return;
            while (true)
            {
                while (!_ended)
                {
                    if (await TryReadRowAsync(token).ConfigureAwait(false)) continue;
                }
                if (!_moreResults) return;
                var first = await _session._packets.ReadAsync(token).ConfigureAwait(false);
                _moreResults = false;
                await ApplyFirstAsync(first, token).ConfigureAwait(false);
            }
        }

        public void Dispose() { _row?.Dispose(); _row = null; _disposed = true; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _trust?.Dispose();
        if (_tls && _stream is SslStream tlsStream) tlsStream.Dispose();
        else if (_ownsStream) _stream.Dispose();
    }
}
