using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E141: framed COM_QUERY text results, auth continuation and error packets over a loopback MySQL peer.</summary>
public sealed class MySqlWireTests
{
    static readonly byte[] Seed = Encoding.ASCII.GetBytes("12345678901234567890");
    const uint Caps = PgMySqlHandshake.LongPassword | PgMySqlHandshake.ConnectWithDb |
        PgMySqlHandshake.Protocol41 | PgMySqlHandshake.Transactions |
        PgMySqlHandshake.SecureConnection | PgMySqlHandshake.PluginAuth | PgMySqlHandshake.ClientSsl;

    static byte[] Greeting(string plugin = PgMySqlHandshake.NativePassword)
    {
        var b = new List<byte> { 10 };
        b.AddRange(Encoding.ASCII.GetBytes("8.0.0-test\0"));
        b.AddRange(BitConverter.GetBytes(7u));
        b.AddRange(Seed.AsSpan(0, 8).ToArray()); b.Add(0);
        b.Add(unchecked((byte)Caps)); b.Add(unchecked((byte)(Caps >> 8)));
        b.Add(45); b.Add(2); b.Add(0);
        b.Add(unchecked((byte)(Caps >> 16))); b.Add(unchecked((byte)(Caps >> 24)));
        b.Add(21); b.AddRange(new byte[10]);
        b.AddRange(Seed.AsSpan(8).ToArray()); b.Add(0);
        b.AddRange(Encoding.ASCII.GetBytes(plugin)); b.Add(0);
        return b.ToArray();
    }

    static byte[] Len(int value) => value < 251 ? new[] { (byte)value } : new[] { (byte)0xFC, (byte)value, (byte)(value >> 8) };
    static byte[] Str(string value) { var bytes = Encoding.UTF8.GetBytes(value); return Len(bytes.Length).Concat(bytes).ToArray(); }
    static byte[] Row(params string?[] values) => values.SelectMany(value => value is null ? new byte[] { 0xFB } : Str(value)).ToArray();
    static byte[] Column(string name) => Str("def").Concat(Str("")).Concat(Str("t")).Concat(Str("t"))
        .Concat(Str(name)).Concat(Str(name)).Concat(new byte[] { 0x0c, 33, 0, 0, 0, 0, 0, 0xfd, 0, 0, 0, 0, 0 }).ToArray();
    static byte[] Ok(int affected, int insertId) => new byte[] { 0 }.Concat(Len(affected)).Concat(Len(insertId)).Concat(new byte[4]).ToArray();
    static byte[] Eof() => new byte[] { 0xFE, 0, 0, 2, 0 };

    static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer, offset, buffer.Length - offset, token);
            if (read == 0) throw new IOException("peer ended");
            offset += read;
        }
    }
    static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await ReadExactAsync(stream, header, token);
        var length = header[0] | (header[1] << 8) | (header[2] << 16);
        var payload = new byte[length];
        await ReadExactAsync(stream, payload, token);
        return payload;
    }
    static async Task WritePacketAsync(Stream stream, int sequence, byte[] payload, CancellationToken token)
    {
        var header = new byte[] { (byte)payload.Length, (byte)(payload.Length >> 8), (byte)(payload.Length >> 16), (byte)sequence };
        await stream.WriteAsync(header, token); await stream.WriteAsync(payload, token); await stream.FlushAsync(token);
    }

    static async Task Handshake(Stream stream, CancellationToken token)
    {
        await WritePacketAsync(stream, 0, Greeting(), token);
        _ = await ReadPacketAsync(stream, token);
        await WritePacketAsync(stream, 2, Ok(0, 0), token);
    }

    static async Task WithSession(Func<Stream, CancellationToken, Task> server, Func<PgMySqlSession, CancellationToken, Task> client)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await server(stream, guard.Token);
        }, guard.Token);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, guard.Token);
        using var clientStream = tcp.GetStream();
        using var session = await PgMySqlSession.OpenAsync(clientStream, "user", "appdb", "secret", ownsStream: false, guard.Token);
        await client(session, guard.Token);
        await peer;
    }

    [Fact]
    public Task QueryReturnsColumnsRowsAndEmptyStrings() => WithSession(async (stream, token) =>
    {
        await Handshake(stream, token);
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal(0x03, query[0]);
        Assert.Equal("SELECT id, name FROM t", Encoding.UTF8.GetString(query, 1, query.Length - 1));
        await WritePacketAsync(stream, 1, new byte[] { 2 }, token);
        await WritePacketAsync(stream, 2, Column("id"), token);
        await WritePacketAsync(stream, 3, Column("name"), token);
        await WritePacketAsync(stream, 4, Eof(), token);
        await WritePacketAsync(stream, 5, Row("1", "a"), token);
        await WritePacketAsync(stream, 6, Row("2", null), token);
        await WritePacketAsync(stream, 7, Row("", ""), token);
        await WritePacketAsync(stream, 8, Eof(), token);
    }, async (session, token) =>
    {
        var result = await session.QueryAsync("SELECT id, name FROM t", token);
        Assert.Equal(new[] { "id", "name" }, result.Columns);
        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(new[] { "1", "a" }, result.Rows[0]);
        Assert.Equal(new[] { "2", null }, result.Rows[1]);
        Assert.Equal(new[] { "", "" }, result.Rows[2]);
        Assert.Equal("id", result.ColumnDefinitions[0].Name);
        Assert.Equal("t", result.ColumnDefinitions[0].Table);
        Assert.Equal(0xFD, result.ColumnDefinitions[0].TypeCode);
        Assert.Equal("1", result.GetValue(0, 0));
        Assert.Null(result.GetValue(1, 1));
        Assert.Equal(new byte[] { (byte)'1' }, result.RawRows[0][0]);
    });

    [Fact]
    public Task OkResponseReportsAffectedRowsAndInsertId() => WithSession(async (stream, token) =>
    {
        await Handshake(stream, token);
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal("UPDATE t SET x=1", Encoding.UTF8.GetString(query, 1, query.Length - 1));
        await WritePacketAsync(stream, 1, Ok(5, 7), token);
    }, async (session, token) =>
    {
        var result = await session.QueryAsync("UPDATE t SET x=1", token);
        Assert.Empty(result.Columns);
        Assert.Empty(result.Rows);
        Assert.Equal(5UL, result.AffectedRows);
        Assert.Equal(7UL, result.LastInsertId);
    });

    [Fact]
    public Task AuthSwitchToCachingSha2AndFastAuthSucceed() => WithSession(async (stream, token) =>
    {
        await WritePacketAsync(stream, 0, Greeting(), token);
        _ = await ReadPacketAsync(stream, token);
        var newSeed = Encoding.ASCII.GetBytes("abcdefghijklmnopqrst");
        var switchPayload = new byte[] { 0xFE }.Concat(Encoding.ASCII.GetBytes(PgMySqlHandshake.CachingSha2Password + "\0")).Concat(newSeed).ToArray();
        await WritePacketAsync(stream, 2, switchPayload, token);
        var scramble = await ReadPacketAsync(stream, token);
        Assert.Equal(PgMySqlHandshake.Scramble(PgMySqlHandshake.CachingSha2Password, "secret", newSeed), scramble);
        await WritePacketAsync(stream, 4, new byte[] { 0x01, 0x03 }, token);
        await WritePacketAsync(stream, 5, Ok(0, 0), token);
    }, async (session, token) =>
    {
        Assert.NotNull(session);
        await Task.CompletedTask;
    });

    [Fact]
    public Task ErrorPacketBecomesTypedException() => WithSession(async (stream, token) =>
    {
        await Handshake(stream, token);
        _ = await ReadPacketAsync(stream, token);
        var error = new byte[] { 0xFF, 0x26, 0x04, (byte)'#' }.Concat(Encoding.ASCII.GetBytes("23000Duplicate entry")).ToArray();
        await WritePacketAsync(stream, 1, error, token);
    }, async (session, token) =>
    {
        var error = await Assert.ThrowsAsync<PgMySqlException>(() => session.QueryAsync("INSERT x", token));
        Assert.Equal(1062, error.Number);
        Assert.Equal("23000", error.SqlState);
        Assert.Equal("Duplicate entry", error.Message);
    });

    [Fact]
    public Task MultiResultContinuationIsConsumedAndColumnMetadataIsParsed() => WithSession(async (stream, token) =>
    {
        await Handshake(stream, token);
        var query = await ReadPacketAsync(stream, token);
        Assert.Equal("CALL multi()", Encoding.UTF8.GetString(query, 1, query.Length - 1));
        await WritePacketAsync(stream, 1, new byte[] { 0x00, 1, 0, 0x08, 0, 0, 0 }, token);
        await WritePacketAsync(stream, 2, new byte[] { 1 }, token);
        await WritePacketAsync(stream, 3, Column("answer"), token);
        await WritePacketAsync(stream, 4, Eof(), token);
        await WritePacketAsync(stream, 5, Row("42"), token);
        await WritePacketAsync(stream, 6, new byte[] { 0xFE, 0, 0, 0, 0 }, token);
        var next = await ReadPacketAsync(stream, token);
        Assert.Equal("SELECT 2", Encoding.UTF8.GetString(next, 1, next.Length - 1));
        await WritePacketAsync(stream, 1, Ok(0, 0), token);
    }, async (session, token) =>
    {
        var results = await session.QueryManyAsync("CALL multi()", token);
        Assert.Equal(2, results.Count);
        Assert.Equal(1UL, results[0].AffectedRows);
        Assert.True(results[0].MoreResults);
        Assert.Empty(results[0].ColumnDefinitions);
        Assert.Equal(new[] { "42" }, results[1].Rows[0]);
        Assert.False(results[1].MoreResults);
        Assert.Equal("answer", results[1].ColumnDefinitions[0].Name);
        Assert.Equal("t", results[1].ColumnDefinitions[0].Table);
        Assert.Equal(0xFD, results[1].ColumnDefinitions[0].TypeCode);
        var followUp = await session.QueryAsync("SELECT 2", token);
        Assert.Equal(0UL, followUp.AffectedRows);
    });

    [Fact]
    public async Task TlsUpgradeAndFullCachingSha2AuthSucceed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var certificate = Certificate();
        var peer = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(guard.Token);
            using var stream = socket.GetStream();
            await WritePacketAsync(stream, 0, Greeting(PgMySqlHandshake.CachingSha2Password), guard.Token);
            var request = await ReadPacketAsync(stream, guard.Token);
            Assert.Equal(32, request.Length);
            Assert.NotEqual(0U, BitConverter.ToUInt32(request, 0) & PgMySqlHandshake.ClientSsl);
            using var ssl = new SslStream(stream, false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.None }, guard.Token);
            var response = await ReadPacketAsync(ssl, guard.Token);
            Assert.EndsWith(PgMySqlHandshake.CachingSha2Password + "\0", Encoding.UTF8.GetString(response));
            await WritePacketAsync(ssl, 3, new byte[] { 0x01, 0x04 }, guard.Token);
            var clear = await ReadPacketAsync(ssl, guard.Token);
            Assert.Equal("secret\0", Encoding.UTF8.GetString(clear));
            await WritePacketAsync(ssl, 5, Ok(0, 0), guard.Token);
        }, guard.Token);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, guard.Token);
        using var clientStream = tcp.GetStream();
        using var session = await PgMySqlSession.OpenAsync(clientStream, "user", "appdb", "secret",
            ownsStream: false, guard.Token, KingbaseSslMode.Require, "localhost");
        await peer;
        Assert.NotNull(session);
    }

    static X509Certificate2 Certificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var pkcs12 = generated.Export(X509ContentType.Pfx);
        try
        {
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.UserKeySet);
#else
            return new X509Certificate2(pkcs12, (string?)null, X509KeyStorageFlags.UserKeySet);
#endif
        }
        finally { Array.Clear(pkcs12, 0, pkcs12.Length); }
    }
}
