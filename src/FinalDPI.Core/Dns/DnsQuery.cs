using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FinalDPI.Core.Dns;

/// <summary>Minimal UDP DNS client used to check that a specific resolver answers.</summary>
public static class DnsQuery
{
    /// <summary>Sends one A query for <paramref name="name"/> to <paramref name="server"/>:53.</summary>
    /// <returns>True when a well-formed NOERROR response with at least one answer arrives in time.</returns>
    public static async Task<bool> AnswersAsync(IPAddress server, string name, TimeSpan timeout, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(ushort.MaxValue);
        var query = Build(id, name);
        using var udp = new UdpClient(server.AddressFamily);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await udp.SendAsync(query, new IPEndPoint(server, 53), cts.Token);
            while (true)
            {
                var r = await udp.ReceiveAsync(cts.Token);
                if (IsAnswerFor(r.Buffer, id)) return true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }

    internal static byte[] Build(ushort id, string name)
    {
        var msg = new List<byte>(32 + name.Length);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        header[2] = 0x01; // RD
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1); // QDCOUNT
        msg.AddRange(header.ToArray());
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new ArgumentException("Invalid DNS name.", nameof(name));
            msg.Add((byte)bytes.Length);
            msg.AddRange(bytes);
        }
        msg.Add(0);
        msg.AddRange(new byte[] { 0, 1, 0, 1 }); // QTYPE A, QCLASS IN
        return msg.ToArray();
    }

    internal static bool IsAnswerFor(ReadOnlySpan<byte> response, ushort id)
    {
        if (response.Length < 12) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(response) != id) return false;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(response[2..]);
        var isResponse = (flags & 0x8000) != 0;
        var rcode = flags & 0x000F;
        var answers = BinaryPrimitives.ReadUInt16BigEndian(response[6..]);
        return isResponse && rcode == 0 && answers > 0;
    }
}
