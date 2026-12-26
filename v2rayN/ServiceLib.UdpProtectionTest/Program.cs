global using System.Runtime.InteropServices;
global using System.Runtime.Versioning;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using ServiceLib.Services.Privacy;

if (!OperatingSystem.IsWindows()) return 2;
if (args.Length > 0 && args[0] == "tcp")
{
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Parse(args[1]), int.Parse(args[2]));
    Console.WriteLine("PASS");
    return 0;
}
if (args.Length > 0 && args[0] is "udp" or "udp-held")
{
    try
    {
        var address = IPAddress.Parse(args[1]);
        using var socket = new UdpClient(address.AddressFamily);
        socket.Connect(address, int.Parse(args[2]));
        await socket.SendAsync(new byte[] { 1, 2, 3 });
        UdpReceiveResult reply;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            reply = await socket.ReceiveAsync(timeout.Token);
        if (args[0] == "udp-held")
        {
            Console.WriteLine("READY");
            await Console.In.ReadLineAsync();
            await socket.SendAsync(new byte[] { 1, 2, 3 });
            using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            reply = await socket.ReceiveAsync(retryTimeout.Token);
        }
        Console.WriteLine(reply.Buffer.SequenceEqual(new byte[] { 1, 2, 3 }) ? "PASS" : "INVALID");
        return 0;
    }
    catch (SocketException ex) { Console.WriteLine(ex.SocketErrorCode); return 1; }
    catch (OperationCanceledException) { Console.WriteLine("TIMEOUT"); return 1; }
}
if (args.Length > 0 && args[0] == "hold")
{
    using var session = new WfpUdpBlockSession();
    session.AddApplications([args[1]]);
    Console.WriteLine("READY");
    await Task.Delay(TimeSpan.FromMinutes(2));
    return 0;
}
if (args.Length != 2 || args[0] != "verify")
{
    Console.WriteLine("Administrator-only isolated WFP test. Usage: freedom-udp-protection-test verify <result.json>");
    return 2;
}

var results = new List<object>();
var resultPath = Path.GetFullPath(args[1]);
var workspace = Path.Combine(Path.GetTempPath(), $"freedom-wfp-test-{Guid.NewGuid():N}");
Directory.CreateDirectory(workspace);
Process? heldProcess = null;
try
{
    var identity = WindowsIdentity.GetCurrent();
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new UnauthorizedAccessException("The native WFP integration test requires administrator privileges.");
    var self = Environment.ProcessPath!;
    var appDirectory = Path.GetDirectoryName(self)!;
    foreach (var file in Directory.EnumerateFiles(appDirectory))
        File.Copy(file, Path.Combine(workspace, Path.GetFileName(file)), true);
    var target = Path.Combine(workspace, "protected-target.exe");
    File.Copy(self, target);
    using var stop = new CancellationTokenSource();
    using var ipv4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var ipv6 = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
    var received4 = 0;
    var received6 = 0;
    async Task Echo(UdpClient udp)
    {
        try
        {
            while (true)
            {
                var packet = await udp.ReceiveAsync(stop.Token);
                if (ReferenceEquals(udp, ipv4)) Interlocked.Increment(ref received4);
                else Interlocked.Increment(ref received6);
                await udp.SendAsync(packet.Buffer, packet.RemoteEndPoint, stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }
    var echo4 = Echo(ipv4);
    var echo6 = Echo(ipv6);
    async Task<string> Probe(string executable, UdpClient server, string address)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workspace
        };
        foreach (var arg in new[] { "udp", address, ((IPEndPoint)server.Client.LocalEndPoint!).Port.ToString() })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(true); throw; }
        var message = (await output).Trim();
        var errors = (await error).Trim();
        if (errors.Length > 0) throw new Exception(errors);
        return message;
    }
    async Task Expect(string stage, bool blocked)
    {
        var before4 = Volatile.Read(ref received4);
        var before6 = Volatile.Read(ref received6);
        var four = await Probe(target, ipv4, "127.0.0.1");
        var six = await Probe(target, ipv6, "::1");
        var packets4 = Volatile.Read(ref received4) - before4;
        var packets6 = Volatile.Read(ref received6) - before6;
        var passed = blocked
            ? four is "AccessDenied" or "TIMEOUT" && six is "AccessDenied" or "TIMEOUT" && packets4 == 0 && packets6 == 0
            : four == "PASS" && six == "PASS" && packets4 == 1 && packets6 == 1;
        results.Add(new { stage, ipv4 = four, ipv6 = six, packets4, packets6, passed });
        if (!passed) throw new Exception($"Native UDP test failed at {stage}: IPv4={four}, IPv6={six}.");
    }
    await Expect("baseline", false);
    var heldStart = new ProcessStartInfo(target)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        RedirectStandardInput = true, WorkingDirectory = workspace
    };
    foreach (var arg in new[] { "udp-held", "127.0.0.1", ((IPEndPoint)ipv4.Client.LocalEndPoint!).Port.ToString() })
        heldStart.ArgumentList.Add(arg);
    var held = heldProcess = Process.Start(heldStart)!;
    if (await held.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) != "READY")
        throw new Exception("Existing UDP flow did not start.");
    using (var session = new WfpUdpBlockSession())
    {
        session.AddApplications([target]);
        await Expect("blocked", true);
        var beforeExisting = Volatile.Read(ref received4);
        await held.StandardInput.WriteLineAsync("continue");
        var existing = await held.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var existingPackets = Volatile.Read(ref received4) - beforeExisting;
        var existingBlocked = existing is "AccessDenied" or "TIMEOUT" && existingPackets == 0;
        results.Add(new { stage = "existing-udp-flow", outcome = existing, existingPackets, passed = existingBlocked });
        if (!existingBlocked) throw new Exception("Existing UDP flow was not blocked.");
        await held.WaitForExitAsync();
        var unaffected = await Probe(self, ipv4, "127.0.0.1");
        results.Add(new { stage = "unselected-executable", passed = unaffected == "PASS" });
        if (unaffected != "PASS") throw new Exception("Unselected application was affected.");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var tcpStart = new ProcessStartInfo(target)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = workspace
        };
        foreach (var arg in new[] { "tcp", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port.ToString() })
            tcpStart.ArgumentList.Add(arg);
        using var tcp = Process.Start(tcpStart)!;
        var tcpOutput = await tcp.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await tcp.WaitForExitAsync();
        using var accepted = await listener.AcceptTcpClientAsync();
        results.Add(new { stage = "protected-app-tcp", passed = tcpOutput.Trim() == "PASS" });
        if (tcpOutput.Trim() != "PASS") throw new Exception("TCP was affected by the UDP block.");
    }
    await Expect("released", false);
    // Exercise OS-owned cleanup when the process holding the dynamic session is killed.
    var holderStart = new ProcessStartInfo(self)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = workspace
    };
    foreach (var arg in new[] { "hold", target }) holderStart.ArgumentList.Add(arg);
    using (var holder = Process.Start(holderStart)!)
    {
        try
        {
            var ready = await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (ready != "READY") throw new Exception("Dynamic-session owner did not start.");
            await Expect("child-session-blocked", true);
        }
        finally
        {
            if (!holder.HasExited) holder.Kill(true);
            await holder.WaitForExitAsync();
        }
    }
    await Task.Delay(200);
    await Expect("owner-crash-cleanup", false);
    await stop.CancelAsync();
    await Task.WhenAll(echo4, echo6);
    Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
    await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(new { passed = true, results },
        new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception ex)
{
    Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
    await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(new { passed = false, error = ex.ToString(), results },
        new JsonSerializerOptions { WriteIndented = true }));
    return 1;
}
finally
{
    if (heldProcess is not null)
    {
        if (!heldProcess.HasExited) heldProcess.Kill(true);
        await heldProcess.WaitForExitAsync();
        heldProcess.Dispose();
    }
    try { Directory.Delete(workspace, true); } catch { }
}
