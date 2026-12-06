namespace FinalDPI.Core.Lists;

/// <summary>Why an input line was not accepted as a list entry.</summary>
public enum ParseError
{
    /// <summary>Nothing but whitespace.</summary>
    Empty,

    /// <summary>Neither a valid host name nor an IP address / network.</summary>
    NotADomainOrIp,

    /// <summary>A single label such as <c>com</c>: would cover a whole top-level domain.</summary>
    BareTopLevelDomain,

    /// <summary>A network wider than /8 (IPv4) or /16 (IPv6), e.g. <c>0.0.0.0/0</c>.</summary>
    TooBroad,

    /// <summary><c>localhost</c> or one of its subdomains.</summary>
    Localhost,

    /// <summary>Host name over 253 characters, or a label over 63.</summary>
    TooLong,
}

/// <summary>Outcome of parsing one input line: exactly one of <see cref="Entry"/> and <see cref="Error"/> is set.</summary>
/// <param name="Entry">The canonical entry, or null when rejected.</param>
/// <param name="Input">The original text as given (not trimmed), for showing back to the user.</param>
/// <param name="Error">The rejection reason, or null when accepted.</param>
public sealed record ParseResult(Entry? Entry, string Input, ParseError? Error)
{
    /// <summary>True when the input was accepted.</summary>
    public bool IsOk => Entry is not null;
}
