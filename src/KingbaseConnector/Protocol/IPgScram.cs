namespace KingbaseConnector.Protocol;

internal interface IPgScram : IDisposable
{
    byte[] InitialResponse();
    byte[] Continue(byte[] payload, string password, CancellationToken token);
    void Verify(byte[] payload);
}
