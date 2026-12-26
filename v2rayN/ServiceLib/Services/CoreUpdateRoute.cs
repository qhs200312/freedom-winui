namespace ServiceLib.Services;

public sealed record CoreUpdateRoute(WebProxy Proxy, int Port, CancellationToken Stopping)
{
    public async Task<bool> WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Stopping, cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        byte method = Proxy.Credentials is null ? (byte)0 : (byte)2;
        try
        {
            while (true)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(500));
                using var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(Global.Loopback, Port, attempt.Token);
                    var stream = client.GetStream();
                    await stream.WriteAsync(new byte[] { 5, 1, method }, attempt.Token);
                    var reply = new byte[2];
                    await stream.ReadExactlyAsync(reply, attempt.Token);
                    if (reply[0] == 5 && reply[1] == method)
                        return !token.IsCancellationRequested;
                }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { }

                await Task.Delay(150, token);
            }
        }
        catch (OperationCanceledException) { return false; }
    }

    public static bool Supports(ECoreType coreType) => coreType is ECoreType.sing_box or ECoreType.Xray;
}
