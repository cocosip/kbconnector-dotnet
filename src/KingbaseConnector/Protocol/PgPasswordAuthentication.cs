using System.Security.Cryptography;

namespace KingbaseConnector.Protocol;

/// <summary>Handles server-requested PG password/MD5/SCRAM exchanges; no I/O or fallback.</summary>
internal sealed class PgPasswordAuthentication : IDisposable
{
    enum State { Initial, AwaitingOk, ScramContinue, ScramFinal, ScramOk, Complete, Failed }
    State _state;
    readonly string? _clientNonce;
    readonly byte[]? _channelBinding;
    IPgScram? _scram;
    internal PgPasswordAuthentication(string? clientNonce = null, byte[]? channelBinding = null)
    {
        _clientNonce = clientNonce;
        _channelBinding = channelBinding;
    }

    internal bool IsComplete => _state == State.Complete;

    // The caller clears a returned secret-bearing frame after transmission, including failed writes.
    internal byte[]? Process(PgMessage message, string username, string password, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_state == State.Complete || _state == State.Failed || message.Code != (byte)'R' ||
                message.Payload is null || message.Payload.Length < 4)
                throw InvalidExchange();

            var algorithm = PgBinary.ReadInt32(message.Payload, 0);
            if (algorithm == 0)
            {
                if (message.Payload.Length != 4 || _state is not (State.Initial or State.AwaitingOk or State.ScramOk)) throw InvalidExchange();
                _state = State.Complete;
                return null;
            }
            if (_state == State.ScramContinue && algorithm == 11)
            {
                var final = _scram!.Continue(message.Payload, password, cancellationToken);
                _state = State.ScramFinal; return final;
            }
            if (_state == State.ScramFinal && algorithm == 12)
            {
                _scram!.Verify(message.Payload); _state = State.ScramOk; return null;
            }
            if (_state != State.Initial) throw InvalidExchange();
            byte[] response;
            switch (algorithm)
            {
                case 3:
                    if (message.Payload.Length != 4) throw InvalidExchange();
                    response = PgFrontendMessages.Password(password);
                    break;
                case 5:
                    if (message.Payload.Length != 8) throw InvalidExchange();
                    response = Md5Response(username, password, message.Payload);
                    break;
                case 13:
                    if (message.Payload.Length != 8) throw InvalidExchange();
                    response = Sm3Response(username, password, message.Payload);
                    break;
                case 10:
                    var mechanism = PgScramSha256.SelectMechanism(message.Payload, _channelBinding is not null);
                    _scram = mechanism == "SCRAM-SM3" ? new PgScramSm3(username, _clientNonce)
                        : new PgScramSha256(username, _clientNonce, mechanism == "SCRAM-SHA-256-PLUS", _channelBinding);
                    var initial = _scram.InitialResponse();
                    _state = State.ScramContinue; return initial;
                default:
                    throw new NotSupportedException("Unsupported PG authentication algorithm.");
            }
            _state = State.AwaitingOk;
            return response;
        }
        catch
        {
            _state = State.Failed;
            _scram?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _scram?.Dispose();
        if (_state != State.Complete) _state = State.Failed;
    }

    internal static (int Password, int User) Md5InputLengths(string username, string password)
    {
        var passwordLength = PgFrontendMessages.CStringLength(password) - 1;
        var userLength = PgFrontendMessages.CStringLength(username) - 1;
        if ((long)passwordLength + userLength > PgWire.MaxMessageLength - 4)
            throw new ArgumentException("Oversized PG authentication input.");
        return (passwordLength, userLength);
    }

    static byte[] Md5Response(string username, string password, byte[] payload)
    {
        var (passwordLength, userLength) = Md5InputLengths(username, password);
        var credentials = new byte[passwordLength + userLength];
        var saltedHash = new byte[36];
        byte[]? innerHash = null;
        byte[]? outerHash = null;
        try
        {
            PgBinary.Utf8.GetBytes(password, 0, password.Length, credentials, 0);
            PgBinary.Utf8.GetBytes(username, 0, username.Length, credentials, passwordLength);
            using var md5 = MD5.Create();
            innerHash = md5.ComputeHash(credentials);
            WriteHex(innerHash, saltedHash, 0);
            Buffer.BlockCopy(payload, 4, saltedHash, 32, 4);
            outerHash = md5.ComputeHash(saltedHash);
            var response = new byte[41];
            response[0] = (byte)'p';
            PgBinary.WriteInt32(response, 1, 40);
            response[5] = (byte)'m';
            response[6] = (byte)'d';
            response[7] = (byte)'5';
            WriteHex(outerHash, response, 8);
            return response;
        }
        finally
        {
            Array.Clear(credentials, 0, credentials.Length);
            Array.Clear(saltedHash, 0, saltedHash.Length);
            if (innerHash is not null) Array.Clear(innerHash, 0, innerHash.Length);
            if (outerHash is not null) Array.Clear(outerHash, 0, outerHash.Length);
        }
    }

    static byte[] Sm3Response(string username, string password, byte[] payload)
    {
        var (passwordLength, userLength) = Md5InputLengths(username, password);
        byte[]? passwordBytes = null;
        byte[]? usernameBytes = null;
        byte[]? salt = null;
        byte[]? innerHash = null;
        byte[]? innerHex = null;
        byte[]? outerHash = null;
        try
        {
            passwordBytes = new byte[passwordLength];
            usernameBytes = new byte[userLength];
            salt = new byte[4];
            PgBinary.Utf8.GetBytes(password, 0, password.Length, passwordBytes, 0);
            PgBinary.Utf8.GetBytes(username, 0, username.Length, usernameBytes, 0);
            Buffer.BlockCopy(payload, 4, salt, 0, 4);
            innerHash = PgSm3.Hmac(usernameBytes, passwordBytes);
            innerHex = new byte[64];
            WriteHex(innerHash, innerHex, 0);
            outerHash = PgSm3.Hmac(salt, innerHex);
            var response = new byte[73];
            response[0] = (byte)'p';
            PgBinary.WriteInt32(response, 1, 72);
            response[5] = (byte)'s';
            response[6] = (byte)'m';
            response[7] = (byte)'3';
            WriteHex(outerHash, response, 8);
            return response;
        }
        finally
        {
            if (passwordBytes is not null) Array.Clear(passwordBytes, 0, passwordBytes.Length);
            if (usernameBytes is not null) Array.Clear(usernameBytes, 0, usernameBytes.Length);
            if (salt is not null) Array.Clear(salt, 0, salt.Length);
            if (innerHash is not null) Array.Clear(innerHash, 0, innerHash.Length);
            if (innerHex is not null) Array.Clear(innerHex, 0, innerHex.Length);
            if (outerHash is not null) Array.Clear(outerHash, 0, outerHash.Length);
        }
    }

    static void WriteHex(byte[] input, byte[] output, int offset)
    {
        const string hex = "0123456789abcdef";
        foreach (var value in input)
        {
            output[offset++] = (byte)hex[value >> 4];
            output[offset++] = (byte)hex[value & 15];
        }
    }

    static IOException InvalidExchange() => new("Invalid PG authentication exchange.");
}
