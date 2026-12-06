using System.Text;

namespace FinalDPI.Core.Dns;

/// <summary>
/// Builds DNS stamps (<c>sdns://</c>) as defined by the DNSCrypt stamp specification
/// (https://dnscrypt.info/stamps-specifications). Only the two kinds FinalDPI needs.
/// </summary>
public static class DnsStamp
{
    [Flags]
    public enum Props : ulong
    {
        None = 0,
        Dnssec = 1,
        NoLog = 2,
        NoFilter = 4,
    }

    /// <summary>DNS-over-HTTPS stamp: 0x02 ‖ props ‖ LP(addr) ‖ VLP(hashes=∅) ‖ LP(host) ‖ LP(path).</summary>
    /// <param name="address">IP literal (optionally with port) or empty to resolve <paramref name="host"/> via bootstrap.</param>
    public static string Doh(string address, string host, string path, Props props = Props.None)
    {
        var b = new List<byte> { 0x02 };
        b.AddRange(BitConverter.GetBytes((ulong)props)); // little-endian on all supported platforms
        AddLp(b, address);
        b.Add(0x00); // one empty hash: no certificate pinning
        AddLp(b, host);
        AddLp(b, path);
        return Encode(b);
    }

    /// <summary>Plain DNS stamp: 0x00 ‖ props ‖ LP(addr).</summary>
    public static string Plain(string address, Props props = Props.None)
    {
        var b = new List<byte> { 0x00 };
        b.AddRange(BitConverter.GetBytes((ulong)props));
        AddLp(b, address);
        return Encode(b);
    }

    private static void AddLp(List<byte> b, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        if (bytes.Length > 255) throw new ArgumentException("Stamp field too long.", nameof(s));
        b.Add((byte)bytes.Length);
        b.AddRange(bytes);
    }

    private static string Encode(List<byte> b) =>
        "sdns://" + Convert.ToBase64String(b.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
