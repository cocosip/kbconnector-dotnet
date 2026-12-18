using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>C13: TLS client certificates loaded from PKCS#12 and sent during the handshake.</summary>
public sealed class ClientCertificateTests
{
    [Fact]
    public void BuilderAcceptsAliasesValidatesTlsAndRedactsPassword()
    {
        var builder = new KingbaseConnectionStringBuilder(
            "Host=localhost;Database=app;Username=user;SSL Mode=Require;Certificate=client.pfx;Certificate Password=client-secret");
        Assert.Equal("client.pfx", builder.ClientCertificate);
        Assert.Equal("client-secret", builder.ClientCertificatePassword);
        Assert.DoesNotContain("client-secret", builder.ToString());
        Assert.DoesNotContain("client-secret", builder.GetRedactedConnectionString());
        var aliases = new KingbaseConnectionStringBuilder(
            "Host=localhost;Database=app;Username=user;SSL Mode=VerifyFull;SSLCertificate=client.pfx;SSL Key Pass=secret");
        Assert.Equal("client.pfx", aliases.ClientCertificate);
        Assert.Equal("secret", aliases.ClientCertificatePassword);
        var pem = new KingbaseConnectionStringBuilder(
            "Host=localhost;Database=app;Username=user;SSL Mode=Require;Certificate=client.pem;SSL Key=client.key");
        Assert.Equal("client.pem", pem.ClientCertificate);
        Assert.Equal("client.key", pem.ClientKey);
        Assert.Throws<ArgumentException>(() =>
            new KingbaseConnectionStringBuilder("Host=localhost;Database=app;Username=user;SSL Mode=Require;SSL Key=client.key").Validate());
        Assert.Throws<ArgumentException>(() =>
            new KingbaseConnectionStringBuilder("Host=localhost;Database=app;Username=user;SSL Mode=Disable;Certificate=client.pfx").Validate());
        Assert.Throws<ArgumentException>(() =>
            new KingbaseConnectionStringBuilder("Host=localhost;Database=app;Username=user;SSL Mode=Require;Certificate Password=secret").Validate());
        Assert.Throws<ArgumentException>(() =>
            PgTransport.ConnectAsync("localhost", 1, KingbaseSslMode.Disable, clientCertificate: "client.pfx").GetAwaiter().GetResult());
    }

    [Fact]
    public async Task MutualTlsHandshakePresentsTheConfiguredPkcs12Certificate()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var serverCertificate = ServerCertificate();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pfx = ClientPfx("client-secret");
        var path = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".pfx");
        await File.WriteAllBytesAsync(path, pfx, guard.Token);
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var peer = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(guard.Token);
                using var network = accepted.GetStream();
                var request = new byte[8];
                await network.ReadExactlyAsync(request, guard.Token);
                Assert.Equal(new byte[] { 0, 0, 0, 8, 4, 210, 22, 47 }, request);
                await network.WriteAsync(new byte[] { (byte)'S' }, guard.Token);
                using var ssl = new SslStream(network, leaveInnerStreamOpen: true);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null
                }, guard.Token);
                Assert.NotNull(ssl.RemoteCertificate);
                var bytes = new byte[3];
                await ssl.ReadExactlyAsync(bytes, guard.Token);
                Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
                await ssl.WriteAsync(new byte[] { 4, 5 }, guard.Token);
            }, guard.Token);
            PgTransport transport;
            try
            {
                transport = await PgTransport.ConnectAsync("localhost", port, KingbaseSslMode.Require, guard.Token,
                    clientCertificate: path, clientCertificatePassword: "client-secret");
            }
            catch
            {
                await Task.WhenAny(peer, Task.Delay(2000));
                if (peer.IsFaulted) throw new Exception("Peer: " + peer.Exception, peer.Exception);
                throw;
            }
            using var ownedTransport = transport;
            Assert.True(Assert.IsType<SslStream>(transport.Stream).IsEncrypted);
            await transport.Stream.WriteAsync(new byte[] { 1, 2, 3 }, guard.Token);
            var reply = new byte[2];
            await transport.Stream.ReadExactlyAsync(reply, guard.Token);
            Assert.Equal(new byte[] { 4, 5 }, reply);
            await peer.WaitAsync(guard.Token);
            await Assert.ThrowsAsync<AuthenticationException>(() => PgTransport.ConnectAsync("localhost", port,
                KingbaseSslMode.Require, guard.Token, clientCertificate: path, clientCertificatePassword: "wrong-secret"));
            await Assert.ThrowsAsync<AuthenticationException>(() => PgTransport.ConnectAsync("localhost", port,
                KingbaseSslMode.Require, guard.Token, clientCertificate: path + ".missing"));
        }
        finally
        {
            Array.Clear(pfx, 0, pfx.Length);
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public async Task MutualTlsHandshakePresentsSeparatePemCertificateAndKey()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var serverCertificate = ServerCertificate();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (certPem, keyPem) = ClientPem();
        var certPath = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".pem");
        var keyPath = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".key");
        await File.WriteAllTextAsync(certPath, certPem, guard.Token);
        await File.WriteAllTextAsync(keyPath, keyPem, guard.Token);
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var peer = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(guard.Token);
                using var network = accepted.GetStream();
                var request = new byte[8];
                await network.ReadExactlyAsync(request, guard.Token);
                await network.WriteAsync(new byte[] { (byte)'S' }, guard.Token);
                using var ssl = new SslStream(network, leaveInnerStreamOpen: true);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null
                }, guard.Token);
                Assert.NotNull(ssl.RemoteCertificate);
                var bytes = new byte[3];
                await ssl.ReadExactlyAsync(bytes, guard.Token);
                Assert.Equal(new byte[] { 6, 7, 8 }, bytes);
            }, guard.Token);
            using var transport = await PgTransport.ConnectAsync("localhost", port, KingbaseSslMode.Require, guard.Token,
                clientCertificate: certPath, clientKey: keyPath);
            await transport.Stream.WriteAsync(new byte[] { 6, 7, 8 }, guard.Token);
            await peer.WaitAsync(guard.Token);
        }
        finally
        {
            try { File.Delete(certPath); } catch { }
            try { File.Delete(keyPath); } catch { }
        }
    }

    [Fact]
    public async Task MutualTlsHandshakePresentsCombinedPemCertificateAndKey()
    {
        var (certPem, keyPem) = ClientPem();
        var path = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".pem");
        await File.WriteAllTextAsync(path, certPem + "\n" + keyPem);
        try { await MutualTlsAsync(path, null, "", new byte[] { 9, 10, 11 }); }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public async Task MutualTlsHandshakePresentsEncryptedPemKeyAndRejectsWrongPassword()
    {
        var (certPem, keyPem) = EncryptedClientPem("client-secret");
        var certPath = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".pem");
        var keyPath = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".key");
        var combinedPath = Path.Combine(Path.GetTempPath(), "kbconnector-client-" + Guid.NewGuid().ToString("N") + ".combined.pem");
        await File.WriteAllTextAsync(certPath, certPem);
        await File.WriteAllTextAsync(keyPath, keyPem);
        await File.WriteAllTextAsync(combinedPath, certPem + "\n" + keyPem);
        try
        {
            await MutualTlsAsync(certPath, keyPath, "client-secret", new byte[] { 12, 13, 14 });
            await MutualTlsAsync(combinedPath, null, "client-secret", new byte[] { 15, 16, 17 });
            await Assert.ThrowsAsync<AuthenticationException>(() => PgTransport.ConnectAsync("localhost", 1,
                KingbaseSslMode.Require, CancellationToken.None, clientCertificate: certPath,
                clientCertificatePassword: "wrong-secret", clientKey: keyPath));
            await Assert.ThrowsAsync<AuthenticationException>(() => PgTransport.ConnectAsync("localhost", 1,
                KingbaseSslMode.Require, CancellationToken.None, clientCertificate: combinedPath,
                clientCertificatePassword: "wrong-secret"));
        }
        finally
        {
            try { File.Delete(certPath); } catch { }
            try { File.Delete(keyPath); } catch { }
            try { File.Delete(combinedPath); } catch { }
        }
    }

    static async Task MutualTlsAsync(string certPath, string? keyPath, string password, byte[] payload)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var serverCertificate = ServerCertificate();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync(guard.Token);
            using var network = accepted.GetStream();
            var request = new byte[8];
            await network.ReadExactlyAsync(request, guard.Token);
            await network.WriteAsync(new byte[] { (byte)'S' }, guard.Token);
            using var ssl = new SslStream(network, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = serverCertificate,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null
            }, guard.Token);
            Assert.NotNull(ssl.RemoteCertificate);
            var received = new byte[payload.Length];
            await ssl.ReadExactlyAsync(received, guard.Token);
            Assert.Equal(payload, received);
            await ssl.WriteAsync(new byte[] { 4, 5 }, guard.Token);
        }, guard.Token);
        using var transport = await PgTransport.ConnectAsync("localhost", port, KingbaseSslMode.Require, guard.Token,
            clientCertificate: certPath, clientCertificatePassword: password, clientKey: keyPath ?? "");
        Assert.True(Assert.IsType<SslStream>(transport.Stream).IsEncrypted);
        await transport.Stream.WriteAsync(payload, guard.Token);
        var reply = new byte[2];
        await transport.Stream.ReadExactlyAsync(reply, guard.Token);
        Assert.Equal(new byte[] { 4, 5 }, reply);
        await peer.WaitAsync(guard.Token);
    }

    static byte[] ClientPfx(string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=kbconnector-client", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return generated.Export(X509ContentType.Pfx, password);
    }

    static (string Cert, string Key) ClientPem()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=kbconnector-pem-client", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return (generated.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    static (string Cert, string Key) EncryptedClientPem(string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=kbconnector-encrypted-pem-client", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000);
        return (generated.ExportCertificatePem(), rsa.ExportEncryptedPkcs8PrivateKeyPem(password, pbe));
    }

    static X509Certificate2 ServerCertificate()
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
