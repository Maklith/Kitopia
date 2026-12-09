using System.Net.Sockets;

namespace Kitopia.Feature.DeviceCommunication.Transport;

/// <summary>The TCP connection failed before TLS authentication or payload delivery.</summary>
public sealed class TcpConnectException(SocketException innerException)
    : IOException("Could not establish a TCP connection.", innerException);
