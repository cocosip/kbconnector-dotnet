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

    /// <summary>Reads one result set's rows on demand and advances across result continuations.</summary>
    internal sealed class ResultStream : IDisposable
    {
        readonly PgMySqlSession _session;
        readonly bool _binary;
        PgMySqlStreamShape? _shape;
        PgTextResult? _current;
        bool _ended;
        bool _moreResults;
        bool _disposed;
        int _recordsAffected = -1;

        ResultStream(PgMySqlSession session, bool binary) { _session = session; _binary = binary; }

        internal PgTextResult CurrentResult => _current ?? throw new InvalidOperationException("The MySQL result stream is not positioned on a result.");
        internal int RecordsAffected => _recordsAffected;
        internal bool IsDisposed => _disposed;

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

        internal async Task<bool> TryReadRowAsync(CancellationToken token)
        {
            if (_disposed) throw new InvalidOperationException("The MySQL result stream is closed.");
            if (_ended || _shape is null) return false;
            var packet = await _session._packets.ReadAsync(token).ConfigureAwait(false);
            if (packet.Length == 0) throw new IOException("Empty MySQL row packet.");
            if (packet[0] == 0xFF) throw ParseError(packet, _session._capabilities);
            if (IsTerminator(packet))
            {
                _ended = true;
                _moreResults = ParseEof(packet).MoreResults;
                return false;
            }
            byte[]?[] raw;
            if (_binary) raw = PgMySqlBinary.DecodeRow(_shape.Definitions, packet);
            else
            {
                raw = new byte[]?[_shape.Definitions.Length];
                var position = 0;
                for (var i = 0; i < raw.Length; i++) raw[i] = ReadLenEncBytes(packet, ref position);
                if (position != packet.Length) throw new IOException("Trailing MySQL row bytes.");
            }
            _shape.Rows.Add(_shape.ConvertRow(raw));
            return true;
        }

        internal async Task<bool> NextResultAsync(CancellationToken token)
        {
            if (_disposed) throw new InvalidOperationException("The MySQL result stream is closed.");
            if (_current is null) throw new InvalidOperationException("The MySQL result stream has not started.");
            while (!_ended) _ = await TryReadRowAsync(token).ConfigureAwait(false);
            if (!_moreResults) return false;
            var first = await _session._packets.ReadAsync(token).ConfigureAwait(false);
            _moreResults = false;
            await ApplyFirstAsync(first, token).ConfigureAwait(false);
            return true;
        }

        internal async Task DrainAsync(CancellationToken token)
        {
            if (_disposed) return;
            while (true)
            {
                while (!_ended) _ = await TryReadRowAsync(token).ConfigureAwait(false);
                if (!_moreResults) return;
                var first = await _session._packets.ReadAsync(token).ConfigureAwait(false);
                _moreResults = false;
                await ApplyFirstAsync(first, token).ConfigureAwait(false);
            }
        }

        public void Dispose() => _disposed = true;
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
