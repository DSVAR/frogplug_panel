using System.Net.Sockets;
using System.Text;

internal sealed class SystemdNotifier : IDisposable
{
    readonly Socket socket = new(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
    readonly UnixDomainSocketEndPoint address;
    public SystemdNotifier(string path)
    {
        if (path.Length < 2 || path[0] is not ('/' or '@'))
            throw new ArgumentException("Expected NOTIFY_SOCKET");
        address = new UnixDomainSocketEndPoint(path[0] == '@' ? "\0" + path[1..] : path);
        socket.SendTimeout = 1000;
    }
    public void Send(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (socket.SendTo(bytes, address) != bytes.Length)
            throw new IOException("Incomplete systemd notification");
    }
    public void Dispose() => socket.Dispose();
}
