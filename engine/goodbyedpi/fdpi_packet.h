/*
 * FinalDPI packet-path decisions for GoodbyeDPI (MIT, FinalDPI contributors).
 * Pure code over raw IP packets (no WinDivert), so it is unit-tested with
 * captured packets. goodbyedpi.c reaches it through the macros in fdpi_glue.h.
 */
#ifndef FDPI_PACKET_H
#define FDPI_PACKET_H

#include <stddef.h>
#include <stdint.h>
#include "fdpi_lists.h"

#define FDPI_TCP_FIN 0x01
#define FDPI_TCP_SYN 0x02
#define FDPI_TCP_RST 0x04
#define FDPI_TCP_ACK 0x10

struct fdpi_pkt {
    int v6;
    uint32_t src[4], dst[4];      /* network byte order, as in the header */
    uint16_t sport, dport;        /* host byte order */
    uint8_t flags;
    const uint8_t *payload;
    size_t payload_len;
};

/* Parses an IPv4/IPv6 TCP packet. 0 if not TCP or malformed. */
int fdpi_parse_packet(const void *pkt, size_t len, struct fdpi_pkt *out);
/* SNI of a TLS ClientHello at the start of p. 0 if absent or not in this segment. */
int fdpi_tls_sni(const uint8_t *p, size_t n, const char **host, size_t *hlen);
/* Host header value (port removed) of an HTTP request at the start of p. */
int fdpi_http_host(const uint8_t *p, size_t n, const char **host, size_t *hlen);
/* Flow identity from the local side's point of view: remote addr+port, local port. */
uint64_t fdpi_flow_key(const struct fdpi_pkt *pk, int outbound);

/* Mode switches, set once from the command line. */
void fdpi_set_mode(int lists, int autoadd);
int fdpi_lists_mode(void);
int fdpi_autoadd_mode(void);

/*
 * Outbound request (ClientHello / HTTP): fdpi_decide on the remote address and
 * host. host may be NULL; then the SNI is parsed from the packet if possible.
 * A TOUCH verdict is remembered for the flow so inbound packets of the same flow
 * (passive-DPI RST/redirect drops) can be matched.
 */
enum fdpi_verdict fdpi_gate_outbound(const void *pkt, size_t len, const char *host, size_t hlen);
/* Inbound packet that upstream would drop or modify: 1 if allowed (the flow was
 * touched outbound, or the remote IP alone is listed per fdpi_decide). */
int fdpi_gate_inbound(const void *pkt, size_t len);
/* Forget remembered flows (tests). */
void fdpi_flows_reset(void);

/* Auto-add observation of one packet; never modifies it. */
void fdpi_observe_packet(const void *pkt, size_t len, int outbound, uint64_t now_ms);

#endif
