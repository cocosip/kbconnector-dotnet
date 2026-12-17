using KingbaseConnector.Protocol;

namespace KingbaseConnector.ProtocolTests;

/// <summary>E183: malformed physical continuation packets are rejected while draining a logical MySQL payload.</summary>
public sealed class MySqlPayloadFaultTests
{
    const int MaxPacket = 0xFFFFFF;
    static readonly byte[] FirstHeader = { 0xFF, 0xFF, 0xFF, 4 };

    static async Task<IOException> DrainUntilErrorAsync(Stream input)
    {
        var packets = new PgMySqlPackets(input, sequence: 4);
        using var payload = await packets.ReadPayloadAsync(CancellationToken.None);
        var buffer = new byte[8192];
        return await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (await payload.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None) != 0) { }
        });
    }

    [Fact]
    public async Task ContinuationPacketWithWrongSequenceThrowsAndRevealsNoBytes()
    {
        using var input = new MemoryStream();
        input.Write(FirstHeader);
        input.SetLength(4 + MaxPacket);
        input.Position = 4 + MaxPacket;
        input.Write(new byte[] { 1, 0, 0, 6, 0x41 });
        input.Position = 0;
        var error = await DrainUntilErrorAsync(input);
        Assert.Contains("sequence", error.Message);
        Assert.Equal(MaxPacket + 8, input.Position);
    }

    [Fact]
    public async Task MissingContinuationHeaderThrowsEndOfStream()
    {
        using var input = new MemoryStream();
        input.Write(FirstHeader);
        input.SetLength(4 + MaxPacket);
        input.Position = 0;
        var error = await DrainUntilErrorAsync(input);
        Assert.Contains("ended unexpectedly", error.Message);
        Assert.Equal(MaxPacket + 4, input.Position);
    }
}
