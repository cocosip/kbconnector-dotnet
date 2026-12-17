using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace KingbaseConnector.Protocol;

internal static class PgUnixEndpoint
{
    internal static EndPoint Create(string path)
    {
        var type = Type.GetType("System.Net.Sockets.UnixDomainSocketEndPoint, System.Net.Sockets", throwOnError: false) ??
            typeof(Socket).Assembly.GetType("System.Net.Sockets.UnixDomainSocketEndPoint", throwOnError: false);
        if (type is null)
            throw new PlatformNotSupportedException("Unix domain sockets require a runtime with UnixDomainSocketEndPoint support.");
        try
        {
            return (EndPoint)Activator.CreateInstance(type, new object[] { path })!;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
