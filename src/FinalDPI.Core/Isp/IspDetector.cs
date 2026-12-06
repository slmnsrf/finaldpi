using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FinalDPI.Core.Isp;

/// <summary>
/// Detects the ISP from the public IP's ASN/organisation with one HTTPS request to <see cref="Endpoint"/>
/// (spec §10.1; the service is named in Details). Any failure, malformed answer or timeout yields
/// <see cref="IspId.Unknown"/>; only the caller's own cancellation is propagated.
/// </summary>
public sealed partial class IspDetector
{
    public static readonly Uri Endpoint = new("https://ipinfo.io/json");
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly AsnMapper _mapper;
    private readonly TimeSpan _timeout;

    public IspDetector(HttpClient http, AsnMapper mapper, TimeSpan? timeout = null)
    {
        _http = http;
        _mapper = mapper;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<(IspId Isp, int? Asn, string? Org)> DetectAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        try
        {
            using var response = await _http.GetAsync(Endpoint, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (IspId.Unknown, null, null);

            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!TryParseOrg(body, out var asn, out var org))
                return (IspId.Unknown, null, null);

            return (_mapper.Map(asn, org), asn, org);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return (IspId.Unknown, null, null);
        }
    }

    /// <summary>Parses ipinfo's <c>"org": "AS9121 Turk Telekom"</c>.</summary>
    internal static bool TryParseOrg(string json, out int? asn, out string? org)
    {
        asn = null;
        org = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("org", out var orgElement)
                || orgElement.ValueKind != JsonValueKind.String)
                return false;

            var raw = orgElement.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw))
                return false;

            var m = OrgPattern().Match(raw);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                asn = n;
                org = m.Groups[2].Value.Trim();
            }
            else
            {
                org = raw;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^AS(\d{1,10})(?:\s+(.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex OrgPattern();
}
