using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinalDPI.Core.Ipc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinalDPI.Service.Ipc;

/// <summary>
/// Turns one request line into one response line: parse → method lookup → per-request authorization (A17) →
/// typed parameters + shape validation → <see cref="IPipeHandler"/> call. Transport-free so it is unit-testable.
/// </summary>
public sealed class PipeDispatcher
{
    private delegate Task<object> Invoke(IPipeHandler h, object? p, PipeCaller caller, CancellationToken ct);

    private static readonly Dictionary<string, Invoke> Table = new(StringComparer.Ordinal)
    {
        [IpcMethods.GetStatus] = async (h, _, _, ct) => await h.GetStatusAsync(ct),
        [IpcMethods.ClaimOwner] = async (h, _, c, ct) => { await h.ClaimOwnerAsync(c.Sid, ct); return Ack.Instance; },
        [IpcMethods.GetLists] = async (h, _, _, ct) => await h.GetListsAsync(ct),
        [IpcMethods.SetGroup] = async (h, p, _, ct) => await h.SetGroupAsync((SetGroupParams)p!, ct),
        [IpcMethods.AddEntries] = async (h, p, _, ct) => await h.AddEntriesAsync((AddEntriesParams)p!, ct),
        [IpcMethods.RemoveEntry] = async (h, p, _, ct) => await h.RemoveEntryAsync((RemoveEntryParams)p!, ct),
        [IpcMethods.AddWhitelist] = async (h, p, _, ct) => await h.AddWhitelistAsync((AddWhitelistParams)p!, ct),
        [IpcMethods.RemoveWhitelist] = async (h, p, _, ct) => await h.RemoveWhitelistAsync((RemoveWhitelistParams)p!, ct),
        [IpcMethods.MoveToWhitelist] = async (h, p, _, ct) => await h.MoveToWhitelistAsync((MoveToWhitelistParams)p!, ct),
        [IpcMethods.SetAutoAdd] = async (h, p, _, ct) => { await h.SetAutoAddAsync((SetAutoAddParams)p!, ct); return Ack.Instance; },
        [IpcMethods.SetDns] = async (h, p, _, ct) => { await h.SetDnsAsync((SetDnsParams)p!, ct); return Ack.Instance; },
        [IpcMethods.StartTest] = async (h, p, _, ct) => { await h.StartTestAsync((StartTestParams)p!, ct); return Ack.Instance; },
        [IpcMethods.CancelTest] = async (h, _, _, ct) => { await h.CancelTestAsync(ct); return Ack.Instance; },
        [IpcMethods.TryAnother] = async (h, _, _, ct) => { await h.TryAnotherAsync(ct); return Ack.Instance; },
        [IpcMethods.VoiceAnswer] = async (h, p, _, ct) => { await h.VoiceAnswerAsync((VoiceAnswerParams)p!, ct); return Ack.Instance; },
        [IpcMethods.Pause] = async (h, p, _, ct) => { await h.PauseAsync((PauseParams)p!, ct); return Ack.Instance; },
        [IpcMethods.Resume] = async (h, _, _, ct) => { await h.ResumeAsync(ct); return Ack.Instance; },
        [IpcMethods.ResetMarks] = async (h, p, _, ct) => { await h.ResetMarksAsync((ResetMarksParams)p!, ct); return Ack.Instance; },
        [IpcMethods.SetIsp] = async (h, p, _, ct) => { await h.SetIspAsync((SetIspParams)p!, ct); return Ack.Instance; },
        [IpcMethods.StopOtherTools] = async (h, p, _, ct) => await h.StopOtherToolsAsync((OtherToolsParams)p!, ct),
        [IpcMethods.RestoreOtherTools] = async (h, _, _, ct) => await h.RestoreOtherToolsAsync(ct),
        [IpcMethods.RemoveOtherTools] = async (h, p, _, ct) => await h.RemoveOtherToolsAsync((OtherToolsParams)p!, ct),
        [IpcMethods.ExportDiagnostics] = async (h, _, _, ct) => await h.ExportDiagnosticsAsync(ct),
        [IpcMethods.SetLanguage] = async (h, p, _, ct) => { await h.SetLanguageAsync((SetLanguageParams)p!, ct); return Ack.Instance; },
        [IpcMethods.SetTrayIcon] = async (h, p, _, ct) => { await h.SetTrayIconAsync((SetTrayIconParams)p!, ct); return Ack.Instance; },
        [IpcMethods.SetMethod] = async (h, p, _, ct) => { await h.SetMethodAsync((SetMethodParams)p!, ct); return Ack.Instance; },
        [IpcMethods.SetEnabled] = async (h, p, _, ct) => { await h.SetEnabledAsync((SetEnabledParams)p!, ct); return Ack.Instance; },
    };

    private readonly IPipeHandler _handler;
    private readonly ILogger _log;

    public PipeDispatcher(IPipeHandler handler, ILogger? logger = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _log = logger ?? NullLogger.Instance;
    }

    /// <summary>Methods the dispatcher can route, besides <see cref="IpcMethods.Subscribe"/> (handled by the connection).</summary>
    internal static IEnumerable<string> Routed => Table.Keys;

    /// <summary>
    /// Handles one request line and returns the response line (never throws, except for cancellation of
    /// <paramref name="ct"/>). <paramref name="onSubscribe"/> is invoked for an authorised <c>Subscribe</c> before the
    /// status snapshot is taken.
    /// </summary>
    public async Task<string> HandleAsync(string line, PipeCaller caller, Action onSubscribe, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(onSubscribe);

        RequestEnvelope? req;
        try
        {
            req = PipeProtocol.Deserialize<RequestEnvelope>(line);
        }
        catch (JsonException)
        {
            req = null;
        }

        if (req is null) return Error(TryReadId(line), IpcErrors.BadRequest);

        var method = IpcMethods.Find(req.Method);
        if (method is null) return Error(req.Id, IpcErrors.UnknownMethod);

        var ownerSid = _handler.OwnerSid;
        if (!IpcMethods.IsAllowed(method.Access, caller.Sid, caller.IsAdmin, ownerSid))
        {
            _log.LogInformation("Pipe: {Method} refused for {Sid}", method.Name, caller.Sid);
            return Error(req.Id, IpcErrors.Forbidden);
        }

        object? p = null;
        if (method.Params is not null)
        {
            try
            {
                p = PipeProtocol.FromNode(req.Params, method.Params);
            }
            catch (JsonException)
            {
                p = null;
            }

            if (p is not IIpcParams typed || !typed.IsValid()) return Error(req.Id, IpcErrors.BadRequest);
        }

        if (method.Access == MethodAccess.Claim)
        {
            var token = ((ClaimOwnerParams)p!).Token;
            bool canClaim;
            try
            {
                canClaim = caller.Sid.Length > 0 && PipeAuthorization.CanClaim(ownerSid, _handler.ClaimTokenHash, token);
            }
            catch (FormatException)
            {
                canClaim = false; // malformed stored hash: fail closed
            }

            if (!canClaim)
            {
                _log.LogWarning("Pipe: owner claim refused for {Sid}", caller.Sid);
                return Error(req.Id, IpcErrors.Forbidden);
            }
        }

        try
        {
            object result;
            if (method.Name == IpcMethods.Subscribe)
            {
                onSubscribe();
                var status = await _handler.GetStatusAsync(ct);
                result = new SubscribeResult(IpcMethods.RoleOf(caller.Sid, caller.IsAdmin, _handler.OwnerSid), status);
            }
            else
            {
                result = await Table[method.Name](_handler, p, caller, ct);
            }

            var json = PipeProtocol.Serialize(new ResponseEnvelope(req.Id, true, PipeProtocol.ToNode(result, method.Result)));
            return Encoding.UTF8.GetByteCount(json) + 1 > PipeProtocol.MaxResponseBytes ? Error(req.Id, IpcErrors.TooLarge) : json;
        }
        catch (IpcException ex)
        {
            return Error(req.Id, ex.Code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Pipe: {Method} failed", method.Name);
            return Error(req.Id, IpcErrors.Internal);
        }
    }

    public static string Error(long id, string code) => PipeProtocol.Serialize(new ResponseEnvelope(id, false, Error: code));

    private static long TryReadId(string line)
    {
        try
        {
            return JsonNode.Parse(line) is JsonObject o && o["id"] is JsonValue v && v.TryGetValue(out long id) ? id : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
