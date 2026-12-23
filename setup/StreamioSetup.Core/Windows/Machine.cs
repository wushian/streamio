using System.Net;
using System.Net.Sockets;
using System.Security.Principal;

namespace StreamioSetup.Core.Windows;

internal sealed class Network : INetwork
{
    public bool CanConnect(string host, int port)
    {
        IPAddress[] addresses;
        try { addresses = Dns.GetHostAddresses(host); }
        catch (Exception error) when (error is SocketException or ArgumentException) { return false; }
        foreach (var address in addresses)
        {
            using var client = new TcpClient(address.AddressFamily);
            try { if (client.ConnectAsync(address, port).Wait(TimeSpan.FromSeconds(3))) return true; }
            catch (AggregateException) { }
        }
        return false;
    }

    public int? GetHttpStatus(string url)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            return (int)response.StatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { return null; }
    }

    public byte[] Download(string url, TimeSpan timeout)
    {
        using var client = new HttpClient { Timeout = timeout };
        return client.GetByteArrayAsync(url).GetAwaiter().GetResult();
    }
}

internal sealed class CurrentUser : ICurrentUser
{
    public CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        IsAdministrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        Name = identity.Name;
        Sid = identity.User!.Value;
    }

    public bool IsAdministrator { get; }
    public string Name { get; }
    public string Sid { get; }
}

internal sealed class SystemClock : IClock
{
    public void Sleep(TimeSpan duration) => Thread.Sleep(duration);
}
