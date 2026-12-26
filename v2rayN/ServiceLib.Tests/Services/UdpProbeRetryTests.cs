using AwesomeAssertions;
using ServiceLib.UdpTest;
using System.Buffers.Binary;
using Xunit;

namespace ServiceLib.Tests.Services;

public sealed class UdpProbeRetryTests
{
    [Fact]
    public async Task FirstValidResponse_ShouldCompleteWithoutSendingAnotherRequest()
    {
        await using var relay = new StunRelay("first");
        var result = await UdpTestService.Create("stun").SendUdpRequestAsync(
            "192.0.2.1:3478", relay.Port, TimeSpan.FromSeconds(2));
        result.Should().BeGreaterThan(TimeSpan.Zero);
        relay.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task DroppedFirstDatagram_ShouldRetryWithinTheOverallTimeout()
    {
        await using var relay = new StunRelay("drop-first");
        var result = await UdpTestService.Create("stun").SendUdpRequestAsync(
            "192.0.2.1:3478", relay.Port, TimeSpan.FromSeconds(2));
        result.Should().BeGreaterThan(TimeSpan.Zero);
        relay.RequestCount.Should().Be(2);
    }

    [Fact]
    public async Task UnrelatedReply_ShouldWaitForVerifiedTransaction()
    {
        await using var relay = new StunRelay("unrelated-then-valid");
        var result = await UdpTestService.Create("stun").SendUdpRequestAsync(
            "192.0.2.1:3478", relay.Port, TimeSpan.FromSeconds(2));
        result.Should().BeGreaterThan(TimeSpan.Zero);
        relay.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task OnlyInvalidReplies_ShouldNeverReportAWorkingUdpPath()
    {
        await using var relay = new StunRelay("invalid");
        var action = () => UdpTestService.Create("stun").SendUdpRequestAsync(
            "192.0.2.1:3478", relay.Port, TimeSpan.FromMilliseconds(400));
        await action.Should().ThrowAsync<OperationCanceledException>();
        relay.RequestCount.Should().Be(2);
    }

    private sealed class StunRelay : IAsyncDisposable
    {
        private readonly TcpListener _tcp = new(IPAddress.Loopback, 0);
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _control;
        private readonly Task _echo;
        private readonly string _mode;
        private int _requests;
        public int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;
        public int RequestCount => Volatile.Read(ref _requests);

        public StunRelay(string mode)
        {
            _mode = mode;
            _tcp.Start();
            _control = HandleControlAsync();
            _echo = HandleUdpAsync();
        }

        private async Task HandleControlAsync()
        {
            try
            {
                using var client = await _tcp.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                await stream.ReadExactlyAsync(new byte[3], _stop.Token);
                await stream.WriteAsync(new byte[] { 5, 0 }, _stop.Token);
                await stream.ReadExactlyAsync(new byte[10], _stop.Token);
                var reply = new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 };
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8),
                    (ushort)((IPEndPoint)_udp.Client.LocalEndPoint!).Port);
                await stream.WriteAsync(reply, _stop.Token);
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            catch (OperationCanceledException) { }
        }

        private async Task HandleUdpAsync()
        {
            try
            {
                while (true)
                {
                    var packet = await _udp.ReceiveAsync(_stop.Token);
                    var count = Interlocked.Increment(ref _requests);
                    if (_mode == "drop-first" && count == 1) continue;
                    var headerLength = 10;
                    var response = new byte[headerLength + 32];
                    packet.Buffer.AsSpan(0, headerLength + 20).CopyTo(response);
                    response[headerLength] = 1;
                    response[headerLength + 1] = 1;
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(headerLength + 2), 12);
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(headerLength + 20), 0x0020);
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(headerLength + 22), 8);
                    response[headerLength + 25] = 1;
                    if (_mode is "invalid" or "unrelated-then-valid")
                    {
                        var invalid = (byte[])response.Clone();
                        invalid[headerLength + 8] ^= 1;
                        await _udp.SendAsync(invalid, packet.RemoteEndPoint, _stop.Token);
                        if (_mode == "invalid") continue;
                        await Task.Delay(20, _stop.Token);
                    }
                    await _udp.SendAsync(response, packet.RemoteEndPoint, _stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Task.WhenAll(_control, _echo);
            _tcp.Stop();
            _udp.Dispose();
            _stop.Dispose();
        }
    }
}
